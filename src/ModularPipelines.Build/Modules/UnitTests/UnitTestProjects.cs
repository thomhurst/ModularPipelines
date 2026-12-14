using ModularPipelines.Build.Settings;

namespace ModularPipelines.Build.Modules.UnitTests;

/// <summary>
/// Unit test modules registered by the build pipeline, excluding the options generator
/// tests that can be completed by the fast-fail job.
/// </summary>
public static class UnitTestProjects
{
    internal static Type[] SelectModules(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection) || selection == "*")
        {
            return ModuleTypes;
        }

        var projects = selection.Split(',').ToHashSet(StringComparer.Ordinal);
        var settings = Microsoft.Extensions.Options.Options.Create(new PipelineSettings());
        // Register the same graph on every worker. Skipping registered modules would
        // cascade to RunAllUnitTestsModule. Generated suites depend on core locally.
        return
        [
            .. ModuleTypes.Where(type =>
            {
                var module = (RunUnitTestModule) Activator.CreateInstance(type, settings)!;
                return module is RunCoreUnitTestsModule || projects.Contains(module.ProjectFileName);
            }),
        ];
    }

    public static Type[] ModuleTypes { get; } =
    [
        typeof(RunCoreUnitTestsModule),
        typeof(RunConsumerUnitTestsModule),
        typeof(RunSourceGeneratorUnitTestsModule),
        typeof(RunAnsibleUnitTestsModule),
        typeof(RunArgoCdUnitTestsModule),
        typeof(RunCosignUnitTestsModule),
        typeof(RunDockerUnitTestsModule),
        typeof(RunEksctlUnitTestsModule),
        typeof(RunEmailUnitTestsModule),
        typeof(RunFtpUnitTestsModule),
        typeof(RunGitHubUnitTestsModule),
        typeof(RunHadolintUnitTestsModule),
        typeof(RunJavaUnitTestsModule),
        typeof(RunJqUnitTestsModule),
        typeof(RunLiquibaseUnitTestsModule),
        typeof(RunMicrosoftTeamsUnitTestsModule),
        typeof(RunSlackUnitTestsModule),
        typeof(RunNerdbankGitVersioningUnitTestsModule),
        typeof(RunNodeUnitTestsModule),
        typeof(RunOpenTelemetryUnitTestsModule),
        typeof(RunShellcheckUnitTestsModule),
        typeof(RunSnykUnitTestsModule),
        typeof(RunSonarScannerUnitTestsModule),
        typeof(RunTrivyUnitTestsModule),
        typeof(RunAzureUnitTestsModule),
        typeof(RunAzurePipelinesUnitTestsModule),
        typeof(RunTeamCityUnitTestsModule),
        typeof(RunTestingUnitTestsModule),
        typeof(RunAnalyzersUnitTestsModule),
        typeof(RunConsumerAnalyzersUnitTestsModule),
        typeof(RunDistributedUnitTestsModule),
        typeof(RunDistributedRedisUnitTestsModule),
        typeof(RunDistributedArtifactsS3UnitTestsModule),
        typeof(RunDistributedSignalRUnitTestsModule),
        typeof(RunDistributedDiscoveryRedisUnitTestsModule),
        .. GeneratedOptionsUnitTestProjects.ModuleTypes,
    ];
}
