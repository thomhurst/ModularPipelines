using EnumerableAsyncProcessor.Extensions;
using Microsoft.Extensions.Options;
using ModularPipelines.Attributes;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Build.Settings;
using ModularPipelines.Context;
using ModularPipelines.Models;
using ModularPipelines.Modules;

namespace ModularPipelines.Build.Modules;

/// <summary>
/// Builds the projects the coordinator needs before packing.
/// </summary>
/// <remarks>
/// A standalone run builds every solution in BuildSolutions.txt, unless the CI build step
/// already did. In a distributed run, workers build the test and example projects their
/// modules need, so this builds only the packed projects.
/// </remarks>
[RequiresCapability("ci-master")]
[DependsOn<NugetVersionGeneratorModule>]
[DependsOn<FindProjectsModule>]
[RunIf<ModularPipelines.OnLinux>]
public class BuildSolutionsModule(IOptions<PipelineSettings> pipelineSettings) : Module<CommandResult[]>
{
    protected override async Task<CommandResult[]> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        if (pipelineSettings.Value.BuildAlreadyCompleted)
        {
            return [];
        }

        var packageVersion = await context.GetModule<NugetVersionGeneratorModule>();
        var repositoryInfo = await context.Tools.Git.Information.GetInfoAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Git repository information is unavailable.");
        var gitRoot = repositoryInfo.Root.Path;

        if (pipelineSettings.Value.ModulesBuildTheirProjects)
        {
            var packedProjects = await context.GetModule<FindProjectsModule>();
            return [await BuildPackedProjectsAsync(context, packedProjects.Value.Select(project => project.Path), packageVersion.Value, cancellationToken).ConfigureAwait(false)];
        }

        var solutions = File.ReadLines(Path.Combine(gitRoot, "BuildSolutions.txt"))
            .Select(line => line.Trim())
            .Where(line => !string.IsNullOrEmpty(line) && !line.StartsWith('#'))
            .ToArray();

        return await solutions
            .ToAsyncProcessorBuilder()
            .SelectAsync(async solution => await context.Tools.DotNet.BuildAsync(
                ReleaseBuild.CreateOptions(Path.Combine(gitRoot, solution), packageVersion.Value),
                cancellationToken: cancellationToken))
            .ProcessOneAtATime();
    }

    private static async Task<CommandResult> BuildPackedProjectsAsync(
        IModuleContext context,
        IEnumerable<string> projectPaths,
        string packageVersion,
        CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("modularpipelines-packed-projects-");
        try
        {
            var traversalProject = Path.Combine(directory.FullName, "PackedProjects.proj");
            await using (var stream = File.Create(traversalProject))
            {
                await ReleaseBuild.CreateTraversalProject(projectPaths)
                    .SaveAsync(stream, System.Xml.Linq.SaveOptions.None, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await context.Tools.DotNet.BuildAsync(
                ReleaseBuild.CreateCoordinatorOptions(traversalProject, packageVersion, Environment.ProcessorCount),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
