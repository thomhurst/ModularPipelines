using System.Xml.Linq;
using ModularPipelines.DotNet.Options;

namespace ModularPipelines.Build.Helpers;

/// <summary>
/// Creates the Release builds whose outputs the pipeline tests and packs.
/// </summary>
internal static class ReleaseBuild
{
    /// <summary>
    /// Gets the MSBuild property that applies a package version to a build.
    /// </summary>
    /// <remarks>
    /// A prerelease version replaces the whole version. A stable version sets only the
    /// prefix, so the SDK keeps each project's own suffix.
    /// </remarks>
    public static KeyValue VersionProperty(string packageVersion) =>
        (packageVersion.Contains('-') ? "Version" : "VersionPrefix", packageVersion);

    /// <summary>
    /// Creates the options for building one restored project or solution.
    /// </summary>
    public static DotNetBuildOptions CreateOptions(string projectOrSolution, string packageVersion) => new()
    {
        ProjectSolution = projectOrSolution,
        Configuration = "Release",
        NoRestore = true,
        Properties = [VersionProperty(packageVersion)],
    };

    /// <summary>
    /// Creates the options for the distributed coordinator's build of the packed projects.
    /// </summary>
    /// <remarks>
    /// The coordinator also hosts the pipeline beside Redis, and losing its memory loses the
    /// whole run (#7949). Persistent build servers keep every compiled project's metadata
    /// cached until the build ends; disabling them lets each compiler process exit after its
    /// project. Leaving one core free also bounds the concurrent MSBuild nodes and compilers.
    /// </remarks>
    public static DotNetBuildOptions CreateCoordinatorOptions(string traversalProject, string packageVersion, int processorCount) =>
        CreateOptions(traversalProject, packageVersion) with
        {
            DisableBuildServers = true,
            Arguments = [$"-maxcpucount:{Math.Max(1, processorCount - 1)}"],
        };

    /// <summary>
    /// Creates an MSBuild project that builds the given projects in parallel.
    /// </summary>
    /// <remarks>
    /// The packed projects span several solutions, and one MSBuild invocation can build
    /// them together. The caller writes this file outside the repository so the
    /// repository's Directory.Build files do not apply to it. Global properties such as
    /// Configuration and the version flow from the command line to every project.
    /// </remarks>
    public static XDocument CreateTraversalProject(IEnumerable<string> projectPaths) => new(
        new XElement(
            "Project",
            new XElement(
                "ItemGroup",
                projectPaths.Select(path => new XElement("BuildProject", new XAttribute("Include", path)))),
            new XElement(
                "Target",
                new XAttribute("Name", "Build"),
                new XElement(
                    "MSBuild",
                    new XAttribute("Projects", "@(BuildProject)"),
                    new XAttribute("Targets", "Build"),
                    new XAttribute("BuildInParallel", "true")))));
}
