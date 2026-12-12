using ModularPipelines.Attributes;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Context;
using ModularPipelines.Models;
using ModularPipelines.Modules;

namespace ModularPipelines.Build.Modules;

/// <summary>
/// Compiles the examples and documentation snippets on a distributed worker.
/// </summary>
/// <remarks>
/// No test runs these projects; building them proves the published samples compile. A
/// standalone run builds them with every other solution in <see cref="BuildSolutionsModule"/>,
/// so the pipeline registers this module only for distributed runs.
/// </remarks>
[DependsOn<NugetVersionGeneratorModule>]
[RunIf<ModularPipelines.OnLinux>]
[RequiresCapability("linux")]
[RequiresCapability(DistributedBuildConfiguration.TestRunnerCapability)]
public class BuildExamplesModule : Module<CommandResult>
{
    private const string ExamplesSolution = "ModularPipelines.Examples.slnx";

    protected override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var packageVersion = await context.GetModule<NugetVersionGeneratorModule>();
        var repositoryInfo = await context.Tools.Git.Information.GetInfoAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Git repository information is unavailable.");

        return await context.Services.GetRequiredService<ModuleBuildLock>().RunAsync(
            () => context.Tools.DotNet.BuildAsync(
                ReleaseBuild.CreateOptions(Path.Combine(repositoryInfo.Root.Path, ExamplesSolution), packageVersion.Value),
                cancellationToken: cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }
}
