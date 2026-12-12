using Microsoft.Extensions.Options;
using ModularPipelines.Build.Settings;
using ModularPipelines.Configuration;

namespace ModularPipelines.Build.Modules.UnitTests;

public abstract class RunGeneratedOptionsUnitTestsModule(
    IOptions<PipelineSettings> pipelineSettings)
    : RunUnitTestModule(pipelineSettings)
{
    private const string TypeNamePrefix = "Run";
    private const string TypeNameSuffix = "UnitTestsModule";

    // On a single runner, waiting for the core suite keeps these CPU-heavy smoke tests from
    // competing with it. Distributed workers already bound how many modules each runs, so
    // waiting there would only queue every generated suite behind the core suite.
    protected override void Configure(ModuleConfigurationBuilder module)
    {
        base.Configure(module);
        module.DependsOnIf<RunCoreUnitTestsModule>(!Settings.ModulesBuildTheirProjects);
    }

    protected override string TestProjectFileName =>
        $"ModularPipelines.{GetIntegrationName(GetType())}.UnitTests.csproj";

    private static string GetIntegrationName(Type moduleType)
    {
        var name = moduleType.Name;
        if (!name.StartsWith(TypeNamePrefix, StringComparison.Ordinal)
            || !name.EndsWith(TypeNameSuffix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Generated options test module '{name}' must be named '{TypeNamePrefix}<Integration>{TypeNameSuffix}'.");
        }

        return name[TypeNamePrefix.Length..^TypeNameSuffix.Length];
    }
}

public static class GeneratedOptionsUnitTestProjects
{
    public static Type[] ModuleTypes { get; } =
    [
        .. typeof(RunGeneratedOptionsUnitTestsModule).Assembly
            .GetTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true }
                && type.IsAssignableTo(typeof(RunGeneratedOptionsUnitTestsModule)))
            .OrderBy(type => type.Name, StringComparer.Ordinal),
    ];
}

public sealed class RunAmazonWebServicesUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunBuildahUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunChocolateyUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunDotNetUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings)
{
    // The .NET tests launch this fixture separately with --no-build.
    internal override IReadOnlyList<string> BuildProjectFileNames =>
        [ProjectFileName, "ModularPipelines.TestsForTests.csproj"];
}

public sealed class RunFluxUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunFlywayUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunGitUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunGoUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunGoogleUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunGrypeUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunHelmUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunHomebrewUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunKindUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunKubernetesUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunMinikubeUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunNewmanUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunPackerUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunPodmanUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunPulumiUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunPythonUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunRustUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunSkopeoUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunSyftUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunTerraformUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunVaultUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunWinGetUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunYarnUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);

public sealed class RunYqUnitTestsModule(IOptions<PipelineSettings> pipelineSettings)
    : RunGeneratedOptionsUnitTestsModule(pipelineSettings);
