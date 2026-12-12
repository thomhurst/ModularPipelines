using EnumerableAsyncProcessor.Extensions;
using Microsoft.Extensions.Options;
using ModularPipelines.Attributes;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Build.Modules.UnitTests;
using ModularPipelines.Build.Settings;
using ModularPipelines.Context;
using ModularPipelines.DotNet.Options;
using ModularPipelines.Models;
using ModularPipelines.Modules;

namespace ModularPipelines.Build.Modules;

[RequiresCapability("ci-master")]
[DependsOn<NugetVersionGeneratorModule>]
[RunIf<ModularPipelines.OnLinux>]
public class BuildSolutionsModule(IOptions<PipelineSettings> pipelineSettings) : Module<CommandResult[]>
{
    protected override async Task<CommandResult[]> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var packageVersion = await context.GetModule<NugetVersionGeneratorModule>();
        var repositoryInfo = await context.Tools.Git.Information.GetInfoAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Git repository information is unavailable.");
        var gitRoot = repositoryInfo.Root.Path;
        // Standalone CI prebuilds solutions before starting the host. Distributed CI
        // builds here so dependent workers can consume the published outputs.
        CommandResult[] results = [];
        if (!pipelineSettings.Value.BuildAlreadyCompleted)
        {
            var solutions = File.ReadLines(Path.Combine(gitRoot, "BuildSolutions.txt"))
                .Select(line => line.Trim())
                .Where(line => !string.IsNullOrEmpty(line) && !line.StartsWith('#'))
                .ToArray();

            results = await solutions
                .ToAsyncProcessorBuilder()
                .SelectAsync(async solution => await context.Tools.DotNet.BuildAsync(
                    CreateBuildOptions(Path.Combine(gitRoot, solution), packageVersion.Value, Environment.ProcessorCount),
                    cancellationToken: cancellationToken))
                .ProcessOneAtATime();
        }

        var sharing = context.Services.GetRequiredService<BuildOutputSharing>();
        if (!sharing.IsEnabled)
        {
            return results;
        }

        var testProjects = context.Services.GetRequiredService<IEnumerable<IModule>>()
            .OfType<RunUnitTestModule>()
            .SelectMany(module => module.BuildOutputProjectFileNames);
        await BuildOutputArchive.CreateAsync(gitRoot, testProjects, cancellationToken).ConfigureAwait(false);
        await sharing.PublishAsync(gitRoot, cancellationToken).ConfigureAwait(false);
        return results;
    }

    // This build runs on the distributed coordinator beside Redis and other coordinator
    // modules, so it must leave memory headroom (#7949). Persistent build servers (MSBuild
    // node reuse and the shared compiler server) keep earlier solutions' metadata caches
    // alive across the whole sequence; disabling them lets each compiler process exit after
    // its project. Leaving one core free bounds concurrent MSBuild nodes and compilers.
    internal static DotNetBuildOptions CreateBuildOptions(string solutionPath, string packageVersion, int processorCount) => new()
    {
        ProjectSolution = solutionPath,
        Configuration = "Release",
        NoRestore = true,
        DisableBuildServers = true,
        Arguments = [$"-maxcpucount:{Math.Max(1, processorCount - 1)}"],
        // Let the SDK retain project-specific suffixes for stable releases.
        Properties = [(packageVersion.Contains('-') ? "Version" : "VersionPrefix", packageVersion)],
    };
}
