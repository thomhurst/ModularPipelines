using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Attributes;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Build.Modules;
using ModularPipelines.Build.Modules.LocalMachine;
using ModularPipelines.Build.Modules.UnitTests;
using ModularPipelines.Build.Settings;
using ModularPipelines.Extensions;

namespace ModularPipelines.Build.UnitTests;

public class ModuleBuildPlacementTests
{
    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task Test_Modules_Wait_For_The_Solution_Build_Only_When_It_Builds_Their_Projects(
        bool modulesBuildTheirProjects,
        bool expectedToWait)
    {
        var waves = await PlanWavesAsync(modulesBuildTheirProjects);

        await Assert.That(waves[typeof(RunCoreUnitTestsModule)] > waves[typeof(BuildSolutionsModule)]).IsEqualTo(expectedToWait);
        await Assert.That(waves[typeof(RunSlackUnitTestsModule)] > waves[typeof(BuildSolutionsModule)]).IsEqualTo(expectedToWait);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task Generated_Option_Tests_Wait_For_The_Core_Suite_Only_On_A_Single_Runner(
        bool modulesBuildTheirProjects,
        bool expectedToWait)
    {
        var waves = await PlanWavesAsync(modulesBuildTheirProjects);

        await Assert.That(waves[typeof(RunGitUnitTestsModule)] > waves[typeof(RunCoreUnitTestsModule)]).IsEqualTo(expectedToWait);
    }

    [Test]
    public async Task Packing_Does_Not_Wait_For_Tests()
    {
        var dependencies = DependenciesOf(typeof(PackProjectsModule));

        await Assert.That(dependencies).Contains(typeof(BuildSolutionsModule));
        await Assert.That(dependencies).DoesNotContain(typeof(RunAllUnitTestsModule));
    }

    [Test]
    public async Task Local_Feed_Upload_Waits_For_Tests()
    {
        await Assert.That(DependenciesOf(typeof(UploadPackagesToLocalNuGetModule))).Contains(typeof(RunAllUnitTestsModule));
    }

    [Test]
    public async Task Test_Modules_And_Examples_Run_Only_On_Test_Runners()
    {
        foreach (var moduleType in new[] { typeof(RunUnitTestModule), typeof(BuildExamplesModule) })
        {
            var capabilities = moduleType.GetCustomAttributes<RequiresCapabilityAttribute>(inherit: true)
                .SelectMany(attribute => attribute.Capabilities)
                .ToArray();

            await Assert.That(capabilities).Contains(DistributedBuildConfiguration.TestRunnerCapability);
            await Assert.That(capabilities).DoesNotContain(DistributedBuildConfiguration.MasterCapability);
        }
    }

    [Test]
    public async Task DotNet_Test_Module_Builds_The_Fixture_It_Launches()
    {
        var module = new RunDotNetUnitTestsModule(Microsoft.Extensions.Options.Options.Create(new PipelineSettings()));

        await Assert.That(module.BuildProjectFileNames).IsEquivalentTo(new[]
        {
            "ModularPipelines.DotNet.UnitTests.csproj",
            "ModularPipelines.TestsForTests.csproj",
        });
    }

    private static Type[] DependenciesOf(Type moduleType) => moduleType.GetCustomAttributes()
        .Select(attribute => attribute.GetType())
        .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(DependsOnAttribute<>))
        .Select(type => type.GetGenericArguments()[0])
        .ToArray();

    private static async Task<Dictionary<Type, int>> PlanWavesAsync(bool modulesBuildTheirProjects)
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new PipelineSettings { ModulesBuildTheirProjects = modulesBuildTheirProjects }));
        builder.AddCapabilities(
            new Capability(DistributedBuildConfiguration.MasterCapability),
            new Capability(DistributedBuildConfiguration.TestRunnerCapability));
        builder
            .AddModule<BuildSolutionsModule>()
            .AddModule<RunCoreUnitTestsModule>()
            .AddModule<RunSlackUnitTestsModule>()
            .AddModule<RunGitUnitTestsModule>();

        await using var pipeline = await builder.BuildAsync();
        var plan = await pipeline.PlanAsync();

        return plan.Waves
            .SelectMany(wave => wave.Modules.Select(module => (module.Module.GetType(), wave.Number)))
            .ToDictionary();
    }
}
