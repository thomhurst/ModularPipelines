using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines;
using ModularPipelines.Build;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Build.Modules;
using ModularPipelines.Build.Modules.LocalMachine;
using ModularPipelines.Build.Modules.UnitTests;
using ModularPipelines.Build.Settings;
using ModularPipelines.Extensions;

if (args is ["--redis-info"])
{
    using var loggerFactory = LoggerFactory.Create(logging => logging.AddSimpleConsole());
    await DistributedBuildConfiguration.PrintRedisDiagnosticsAsync(Environment.GetEnvironmentVariable, loggerFactory.CreateLogger("RedisDiagnostics")).ConfigureAwait(false);
    return;
}

var versionOutput = new PackageVersionOutput(args);

var builder = Pipeline.CreateBuilder(new PipelineBuilderSettings
{
    Args = versionOutput.PipelineArguments,
    LoadModularPipelinesAssemblies = true,
});

var distributed = DistributedBuildConfiguration.IsDistributed(Environment.GetEnvironmentVariable);

builder.Configuration
    .AddJsonFile("appsettings.json")
    .AddUserSecrets<Program>()
    .AddEnvironmentVariables();

if (distributed)
{
    // Workers build what their modules run, so the coordinator builds only packed projects.
    builder.Configuration.AddInMemoryCollection(
        [new KeyValuePair<string, string?>($"Pipeline:{nameof(PipelineSettings.ModulesBuildTheirProjects)}", bool.TrueString)]);
}

builder.Services.Configure<PipelineSettings>(builder.Configuration.GetSection("Pipeline"));
builder.Services.AddSingleton<ModuleBuildLock>();
builder.Services.Configure<LocalNuGetSettings>(builder.Configuration.GetSection("LocalNuGet"));
builder.Services.Configure<PublishSettings>(builder.Configuration.GetSection("Publish"));
builder.Services.Configure<CodacySettings>(builder.Configuration.GetSection("Codacy"));
builder.Services.Configure<CodeCovSettings>(builder.Configuration.GetSection("CodeCov"));

// Resolve exactly the same version before the native CI build without running release modules.
if (await versionOutput.TryWriteAsync(builder).ConfigureAwait(false))
{
    return;
}

builder
    .AddModule<BuildSolutionsModule>()
    .AddModules(UnitTestProjects.SelectModules(Environment.GetEnvironmentVariable("MODULARPIPELINES_IMPACT_TESTS")))
    .AddModule<RunAllUnitTestsModule>()
    .AddModule<NugetVersionGeneratorModule>()
    .AddModule<FindProjectsModule>()
    .AddModule<FindProjectDependenciesModule>()
    .AddModule<PackProjectsModule>()
    .AddModule<PackageFilesRemovalModule>()
    .AddModule<PackagePathsParserModule>()
    .AddModule<RehearsePublishModule>()
    .AddModule<GenerateReadMeModule>()
    .AddModule<PrintGitInformationModule>();

if (distributed)
{
    builder.AddModule<BuildExamplesModule>();
}
else
{
    // Distributed CI has no Windows or macOS instance: the workflow's cross-platform job builds
    // and tests the core on those systems instead.
    builder
        .AddModule<BuildAndTestCoreOnWindowsModule>()
        .AddModule<BuildAndTestCoreOnMacOSModule>();
}

// A separate CI job runs the OptionsGenerator tests. Registering the module would
// either rerun them or report a pass it never produced; skipping it would cascade through
// RunAllUnitTestsModule, which requires every unit test module.
if (!FastFailValidation.IsComplete(Environment.GetEnvironmentVariable))
{
    builder.AddModule<RunOptionsGeneratorUnitTestsModule>();
}

if (!DistributedBuildConfiguration.Configure(builder, Environment.GetEnvironmentVariable))
{
    return;
}

if (Environment.GetEnvironmentVariable("MODULARPIPELINES_COORDINATOR_PROGRESS") is { Length: > 0 } progressPath)
{
    builder.Services.AddSingleton(new CoordinatorProgress(progressPath));
    builder.AddModuleEventHandler<CoordinatorProgress>();
}

BuildPipelineConfiguration.ConfigureEnvironmentSpecificModules(builder);

var pipelineSettings = builder.Configuration.GetSection("Pipeline").Get<PipelineSettings>() ?? new PipelineSettings();
builder.ConfigureOptions(options => options with
{
    DefaultRetryCount = pipelineSettings.DefaultRetryCount,
});

// Support running only specific categories via environment variable
var runOnlyCategories = Environment.GetEnvironmentVariable("Pipeline__RunOnlyCategories");
if (!string.IsNullOrEmpty(runOnlyCategories))
{
    builder.ConfigureOptions(options => options with
    {
        RunOnlyCategories = runOnlyCategories.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    });
}

await using var pipeline = await builder.BuildAsync();
await pipeline.RunAsync();

file static class BuildPipelineConfiguration
{
    public static void ConfigureEnvironmentSpecificModules(PipelineBuilder builder)
    {
        // IsDevelopment() returns true for both local development and pull request builds.
        var isRunningInCI = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_BUILD"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITLAB_CI"));

        // Nothing here publishes to NuGet: a published GitHub release runs dotnet.yml, whose publish
        // job pushes the rehearsed packages after every validation lane passes.
        if (builder.Environment.IsDevelopment() && !isRunningInCI)
        {
            builder.AddModule<CreateLocalNugetFolderModule>()
                .AddModule<AddLocalNugetSourceModule>()
                .AddModule<UploadPackagesToLocalNuGetModule>();
        }
    }
}
