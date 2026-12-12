using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModularPipelines.Build.Helpers;

namespace ModularPipelines.Distributed.Redis.UnitTests;

public class DistributedBuildConfigurationTests
{
    [Test]
    [Arguments(null, null)]
    [Arguments("0", "1")]
    public async Task Local_And_Single_Instance_Builds_Do_Not_Register_Redis(string? index, string? count)
    {
        var builder = Pipeline.CreateBuilder([]);
        var environment = CreateEnvironment(index, count);

        await Assert.That(DistributedBuildConfiguration.IsDistributed(environment.GetValueOrDefault)).IsFalse();
        await Assert.That(DistributedBuildConfiguration.Configure(builder, environment.GetValueOrDefault)).IsTrue();
        await Assert.That(builder.Services.Any(service => service.ServiceType == typeof(RedisConnectionProvider))).IsFalse();
        var capabilities = await GetProvidedCapabilitiesAsync(builder);
        await Assert.That(capabilities).Contains(new Capability("ci-master"));
        await Assert.That(capabilities).Contains(new Capability("ci-test-runner"));
    }

    [Test]
    [Arguments("0", true)]
    [Arguments("1", false)]
    [Arguments("3", false)]
    public async Task Missing_Secrets_Run_Only_The_Standalone_Primary(string index, bool shouldRun)
    {
        foreach (var missing in new[] { "REDIS_ENDPOINT", "REDIS_KEY" })
        {
            var builder = Pipeline.CreateBuilder([]);
            var environment = CreateEnvironment(index, "4");
            environment[missing] = null;

            await Assert.That(DistributedBuildConfiguration.IsDistributed(environment.GetValueOrDefault)).IsFalse();
            await Assert.That(DistributedBuildConfiguration.Configure(builder, environment.GetValueOrDefault)).IsEqualTo(shouldRun);
            await Assert.That(builder.Services.Any(service => service.ServiceType == typeof(RedisConnectionProvider))).IsFalse();
            await Assert.That((await GetProvidedCapabilitiesAsync(builder)).Contains(new Capability("ci-master")))
                .IsEqualTo(shouldRun);
        }
    }

    [Test]
    [Arguments("0")]
    [Arguments("1")]
    public async Task Configures_One_Attempt_Scoped_Run_With_Separate_Coordinator_And_Test_Runners(string index)
    {
        var builder = Pipeline.CreateBuilder([]);
        var environment = CreateEnvironment(index, "4");
        await Assert.That(DistributedBuildConfiguration.IsDistributed(environment.GetValueOrDefault)).IsTrue();
        await Assert.That(DistributedBuildConfiguration.Configure(builder, environment.GetValueOrDefault)).IsTrue();
        await using var services = builder.Services.BuildServiceProvider();
        var distributed = services.GetRequiredService<IOptions<DistributedOptions>>().Value;
        var redis = services.GetRequiredService<IOptions<RedisOptions>>().Value;
        var connection = RedisConnectionProvider.CreateConfiguration(redis);

        await Assert.That(distributed.RunId).IsEqualTo("123-2");
        await Assert.That(distributed.TotalInstances).IsEqualTo(4);
        await Assert.That(distributed.InstanceIndex).IsEqualTo(int.Parse(index));
        await Assert.That(distributed.MinimumWorkerCount).IsEqualTo(3);
        await Assert.That(distributed.Capabilities.Contains(new Capability("ci-master"))).IsEqualTo(index == "0");
        // The coordinator builds the packed projects; only workers build and run tests.
        await Assert.That(distributed.Capabilities.Contains(new Capability("ci-test-runner"))).IsEqualTo(index != "0");
        await Assert.That(distributed.ModuleResultTimeout < TimeSpan.FromMinutes(90)).IsTrue();
        await Assert.That(redis.TimeToLive > distributed.ModuleResultTimeout).IsTrue();
        // Independently scheduled runners may spend more than five minutes waiting for the master.
        // Bound startup while leaving execution time inside the workflow's 90-minute job budget.
        await Assert.That(redis.MasterStartTimeout).IsEqualTo(TimeSpan.FromMinutes(30));
        await Assert.That(redis.MasterStartTimeout < TimeSpan.FromMinutes(90)).IsTrue();
        await Assert.That(connection.Endpoints.Count).IsEqualTo(1);
        await Assert.That(connection.UseTls).IsTrue();
        await Assert.That(connection.Password).IsEqualTo("key,with=special;characters");
        // A stalled heartbeat must fail before the worker's lease expires.
        await Assert.That(connection.CommandTimeout < distributed.WorkerTimeout).IsTrue();
    }

    [Test]
    public async Task Explicit_Run_Id_Is_Preserved_Without_GitHub_Environment()
    {
        var builder = Pipeline.CreateBuilder([]);
        var environment = CreateEnvironment("0", "2");
        environment["MODULARPIPELINES_RUN_ID"] = "explicit-attempt";
        environment.Remove("GITHUB_RUN_ID");
        environment.Remove("GITHUB_RUN_ATTEMPT");
        DistributedBuildConfiguration.Configure(builder, environment.GetValueOrDefault);
        await using var services = builder.Services.BuildServiceProvider();

        await Assert.That(services.GetRequiredService<IOptions<DistributedOptions>>().Value.RunId).IsEqualTo("explicit-attempt");
    }

    [Test]
    [Arguments(null, "4")]
    [Arguments("0", null)]
    [Arguments("-1", "4")]
    [Arguments("4", "4")]
    [Arguments("0", "0")]
    public async Task Invalid_Matrix_Identity_Is_Rejected(string? index, string? count)
    {
        var builder = Pipeline.CreateBuilder([]);
        var environment = CreateEnvironment(index, count);

        await Assert.That(() => DistributedBuildConfiguration.Configure(builder, environment.GetValueOrDefault))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Distributed_Build_Without_An_Attempt_Identity_Is_Rejected()
    {
        var builder = Pipeline.CreateBuilder([]);
        var environment = CreateEnvironment("0", "4");
        environment.Remove("GITHUB_RUN_ATTEMPT");

        await Assert.That(() => DistributedBuildConfiguration.Configure(builder, environment.GetValueOrDefault))
            .Throws<InvalidOperationException>();
    }

    private static async Task<IReadOnlyList<Capability>> GetProvidedCapabilitiesAsync(PipelineBuilder builder)
    {
        await using var services = builder.Services.BuildServiceProvider();
        var capabilities = new List<Capability>();
        foreach (var provider in services.GetServices<ICapabilityProvider>())
        {
            capabilities.AddRange(await provider.GetCapabilitiesAsync(CancellationToken.None));
        }

        return capabilities;
    }

    private static Dictionary<string, string?> CreateEnvironment(string? index, string? count) => new()
    {
        ["MODULARPIPELINES_INSTANCE_INDEX"] = index,
        ["MODULARPIPELINES_TOTAL_INSTANCES"] = count,
        ["REDIS_ENDPOINT"] = "redis.example.test:6380",
        ["REDIS_KEY"] = "key,with=special;characters",
        ["GITHUB_RUN_ID"] = "123",
        ["GITHUB_RUN_ATTEMPT"] = "2",
    };
}
