using ModularPipelines.Build.Modules;

namespace ModularPipelines.Build.UnitTests;

public class BuildSolutionsModuleTests
{
    [Test]
    public async Task Coordinator_Build_Disables_Persistent_Build_Servers()
    {
        var options = BuildSolutionsModule.CreateBuildOptions("/repo/ModularPipelines.All.slnx", "1.2.3", 4);

        await Assert.That(options.DisableBuildServers).IsTrue();
        await Assert.That(options.NoRestore).IsTrue();
        await Assert.That(options.Configuration).IsEqualTo("Release");
        await Assert.That(options.ProjectSolution).IsEqualTo("/repo/ModularPipelines.All.slnx");
    }

    [Test]
    [Arguments(4, 3)]
    [Arguments(2, 1)]
    [Arguments(1, 1)]
    public async Task Coordinator_Build_Leaves_One_Core_Free(int processorCount, int expectedNodes)
    {
        var options = BuildSolutionsModule.CreateBuildOptions("Solution.slnx", "1.2.3", processorCount);

        await Assert.That(options.Arguments).IsEquivalentTo(new[] { $"-maxcpucount:{expectedNodes}" });
    }

    [Test]
    [Arguments("1.2.3", "VersionPrefix")]
    [Arguments("1.2.3-alpha.4", "Version")]
    public async Task Coordinator_Build_Preserves_The_Version_Property(string version, string expectedProperty)
    {
        var options = BuildSolutionsModule.CreateBuildOptions("Solution.slnx", version, 4);

        var property = options.Properties!.Single();
        await Assert.That(property.Key).IsEqualTo(expectedProperty);
        await Assert.That(property.Value).IsEqualTo(version);
    }
}
