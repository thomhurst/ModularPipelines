using ModularPipelines.Build.Helpers;

namespace ModularPipelines.Build.UnitTests;

public class ReleaseBuildTests
{
    [Test]
    [Arguments("1.2.3", "VersionPrefix")]
    [Arguments("1.2.3-alpha.4", "Version")]
    public async Task Version_Property_Preserves_Stable_Project_Suffixes(string version, string expectedProperty)
    {
        var property = ReleaseBuild.VersionProperty(version);

        await Assert.That(property.Key).IsEqualTo(expectedProperty);
        await Assert.That(property.Value).IsEqualTo(version);
    }

    [Test]
    public async Task Build_Uses_The_Restored_Release_Configuration()
    {
        var options = ReleaseBuild.CreateOptions("/repo/test/Tests.csproj", "1.2.3-alpha.4");

        await Assert.That(options.ProjectSolution).IsEqualTo("/repo/test/Tests.csproj");
        await Assert.That(options.Configuration).IsEqualTo("Release");
        await Assert.That(options.NoRestore).IsTrue();
        await Assert.That(options.Properties!.Single().Key).IsEqualTo("Version");
        await Assert.That(options.DisableBuildServers).IsNull();
        await Assert.That(options.Arguments).IsNull();
    }

    [Test]
    [Arguments(4, 3)]
    [Arguments(2, 1)]
    [Arguments(1, 1)]
    public async Task Coordinator_Build_Releases_Memory_And_Leaves_One_Core_Free(int processorCount, int expectedNodes)
    {
        var options = ReleaseBuild.CreateCoordinatorOptions("/tmp/PackedProjects.proj", "1.2.3", processorCount);

        await Assert.That(options.ProjectSolution).IsEqualTo("/tmp/PackedProjects.proj");
        await Assert.That(options.NoRestore).IsTrue();
        await Assert.That(options.DisableBuildServers).IsTrue();
        await Assert.That(options.Arguments).IsEquivalentTo(new[] { $"-maxcpucount:{expectedNodes}" });
        await Assert.That(options.Properties!.Single().Key).IsEqualTo("VersionPrefix");
    }

    [Test]
    public async Task Traversal_Project_Builds_Every_Project_In_Parallel()
    {
        var project = ReleaseBuild.CreateTraversalProject(["/repo/src/A/A.csproj", "/repo/src/B & C/B.csproj"]);

        await Assert.That(project.Root!.Name.LocalName).IsEqualTo("Project");
        await Assert.That(project.Root.Attribute("Sdk")).IsNull();
        await Assert.That(project.Descendants("BuildProject").Select(item => item.Attribute("Include")!.Value))
            .IsEquivalentTo(new[] { "/repo/src/A/A.csproj", "/repo/src/B & C/B.csproj" });

        var target = project.Root.Element("Target")!;
        await Assert.That(target.Attribute("Name")!.Value).IsEqualTo("Build");
        var build = target.Element("MSBuild")!;
        await Assert.That(build.Attribute("Projects")!.Value).IsEqualTo("@(BuildProject)");
        await Assert.That(build.Attribute("Targets")!.Value).IsEqualTo("Build");
        await Assert.That(build.Attribute("BuildInParallel")!.Value).IsEqualTo("true");
    }
}
