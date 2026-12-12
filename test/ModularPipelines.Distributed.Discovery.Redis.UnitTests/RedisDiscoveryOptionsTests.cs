using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModularPipelines.Context;
using ModularPipelines.Distributed;
using ModularPipelines.Distributed.Discovery.Redis;
using ModularPipelines.Extensions;
using ModularPipelines.Modules;
using Respire;

namespace ModularPipelines.Distributed.Discovery.Redis.UnitTests;

[TUnit.Core.NotInParallel("ProcessEnvironment")]
public class RedisDiscoveryOptionsTests
{
    [Test]
    public async Task Default_Options_Have_Expected_Values()
    {
        var options = new RedisDiscoveryOptions();

        await Assert.That(options.ConnectionString).IsEqualTo(string.Empty);
        await Assert.That(options.KeyPrefix).IsEqualTo("modpipe");
        await Assert.That(options.ConfigureConnection).IsNull();
        await Assert.That(options.TimeToLive).IsEqualTo(TimeSpan.FromHours(1));
        await Assert.That(options.DiscoveryTimeout).IsEqualTo(TimeSpan.FromMinutes(2));
        await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromMilliseconds(500));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HostBuildRejectsMissingConnection(bool useConfigurationSection)
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        if (useConfigurationSection)
        {
            builder.AddRedisMasterDiscovery(new ConfigurationBuilder().Build().GetSection("Discovery"));
        }
        else
        {
            builder.AddRedisMasterDiscovery(_ => _);
        }
        builder.AddDistributedMode(options => options with { RunId = "test-run" });

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => builder.BuildAsync());

        await Assert.That(exception!.Failures.Any(failure => failure.Contains(nameof(RedisDiscoveryOptions.ConnectionString))))
            .IsTrue();
    }

    [Test]
    [Arguments("", false)]
    [Arguments("", true)]
    [Arguments("localhost:6379", true)]
    public async Task HostBuildRejectsCallbackWithoutEndpoints(string connectionString, bool customizeTls)
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with
        {
            ConnectionString = connectionString,
            ConfigureConnection = configuration => customizeTls
                ? configuration with { UseTls = true, Endpoints = [] }
                : configuration,
        });
        builder.AddDistributedMode(options => options with { RunId = "test-run" });

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => builder.BuildAsync());

        await Assert.That(exception!.Failures).Contains("Redis discovery requires at least one TCP endpoint.");
    }

    [Test]
    [Arguments("localhost:6379,connectTimeout=-1")]
    [Arguments("localhost:6379,connectTimeout=soon")]
    public async Task HostBuildRejectsInvalidConnectionString(string connectionString)
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with { ConnectionString = connectionString });
        builder.AddDistributedMode(options => options with { RunId = "test-run" });

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => builder.BuildAsync());

        await Assert.That(exception!.Failures.Any(failure =>
                failure.StartsWith($"{nameof(RedisDiscoveryOptions.ConnectionString)} is invalid", StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    [Arguments("localhost:6379")]
    [Arguments("redis.internal:6380")]
    [Arguments("localhost:6379,abortConnect=false")]
    public async Task HostBuildAcceptsExplicitConnectionWithoutConnecting(string connectionString)
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with { ConnectionString = connectionString });
        builder.AddDistributedMode(options => options with { RunId = "test-run" });

        await using var pipeline = await builder.BuildAsync();

        await Assert.That(pipeline.Services.GetRequiredService<IRedisDiscoveryStore>())
            .IsTypeOf<RespireDiscoveryStore>();
    }

    [Test]
    public async Task HostBuildAcceptsRestWithoutTcpConnection()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with
        {
            RestUrl = new Uri("https://redis.example"),
            RestToken = "test-token",
            ConfigureConnection = _ => throw new InvalidOperationException("REST must not configure TCP"),
        });
        builder.AddDistributedMode(options => options with { RunId = "test-run" });

        await using var pipeline = await builder.BuildAsync();

        await Assert.That(pipeline.Services.GetRequiredService<IRedisDiscoveryStore>())
            .IsTypeOf<RestRedisDiscoveryStore>();
        await Assert.That(pipeline.Services.GetRequiredService<IOptions<RedisDiscoveryOptions>>().Value.ConnectionString)
            .IsEqualTo(string.Empty);
    }

    [Test]
    [Arguments("")]
    [Arguments("redis.internal:6380")]
    public async Task ConnectionCustomizationRunsDuringValidation(string connectionString)
    {
        RespireOptions? capturedConfiguration = null;
        var stopBeforeConnecting = new InvalidOperationException("Stop before network access");
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with
        {
            ConnectionString = connectionString,
            ConfigureConnection = configuration =>
            {
                capturedConfiguration = configuration.Endpoints.Count == 0
                    ? configuration with { Endpoints = [new RespireEndpoint("redis.internal", 6380)], UseTls = true }
                    : configuration with { UseTls = true };
                throw stopBeforeConnecting;
            },
        });
        builder.AddDistributedMode(options => options with { RunId = "test-run" });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());

        await Assert.That(exception).IsSameReferenceAs(stopBeforeConnecting);
        await Assert.That(capturedConfiguration).IsNotNull();
        await Assert.That(capturedConfiguration!.Endpoints.Single())
            .IsEqualTo(new RespireEndpoint("redis.internal", 6380));
        await Assert.That(capturedConfiguration.UseTls).IsTrue();
    }

    [Test]
    public async Task ValidationReusesCallbackConfiguration()
    {
        var calls = 0;
        var options = new RedisDiscoveryOptions
        {
            ConfigureConnection = configuration =>
            {
                calls++;
                return configuration with { Endpoints = [new RespireEndpoint("redis.internal", 6380)], UseTls = true };
            },
        };
        var validator = new RedisDiscoveryOptionsValidator();

        await Assert.That(validator.Validate(null, options).Succeeded).IsTrue();
        await Assert.That(validator.Validate(null, options).Succeeded).IsTrue();
        await Assert.That(options.GetConnectionConfiguration().UseTls).IsTrue();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task ValidatedConfigurationIsIsolatedFromCallbackAndConnectionCopies()
    {
        RespireOptions? retained = null;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with
        {
            ConfigureConnection = configuration => retained = configuration with
            {
                Endpoints = [new RespireEndpoint("redis.internal", 6380)],
                Password = "key,with=special;characters",
                UseTls = true,
            },
        });
        builder.AddDistributedMode(options => options with { RunId = "test-run" });
        await using var pipeline = await builder.BuildAsync();
        var options = pipeline.Services.GetRequiredService<IOptions<RedisDiscoveryOptions>>().Value;

        retained!.Endpoints.Clear();
        var first = options.GetConnectionConfiguration();
        await Assert.That(first.Endpoints.Single()).IsEqualTo(new RespireEndpoint("redis.internal", 6380));
        await Assert.That(first.Password).IsEqualTo("key,with=special;characters");
        await Assert.That(first.UseTls).IsTrue();

        first.Endpoints.Clear();
        first.ReplicaEndpoints.Add(new RespireEndpoint("replica.internal", 6380));
        var second = options.GetConnectionConfiguration();
        await Assert.That(second.Endpoints.Single()).IsEqualTo(new RespireEndpoint("redis.internal", 6380));
        await Assert.That(second.ReplicaEndpoints).IsEmpty();
    }

    [Test]
    public async Task ConnectionDefaultsToRetryingUnsentCommandsUnlessConfigured()
    {
        var defaults = new RedisDiscoveryOptions { ConnectionString = "localhost:6379" };
        var disabled = defaults with { ConfigureConnection = configuration => configuration with { RetryPolicy = null } };

        await Assert.That(defaults.GetConnectionConfiguration().RetryPolicy).IsEqualTo(new RespireRetryPolicy());
        await Assert.That(disabled.GetConnectionConfiguration().RetryPolicy).IsNull();
    }

    [Test]
    public async Task Options_Can_Be_Configured()
    {
        var options = new RedisDiscoveryOptions
        {
            ConnectionString = "redis.internal:6380",
            KeyPrefix = "my-pipeline",
            TimeToLive = TimeSpan.FromHours(2),
            DiscoveryTimeout = TimeSpan.FromMinutes(1),
            PollInterval = TimeSpan.FromMilliseconds(250),
        };

        await Assert.That(options.ConnectionString).IsEqualTo("redis.internal:6380");
        await Assert.That(options.KeyPrefix).IsEqualTo("my-pipeline");
        await Assert.That(options.TimeToLive).IsEqualTo(TimeSpan.FromHours(2));
        await Assert.That(options.DiscoveryTimeout).IsEqualTo(TimeSpan.FromMinutes(1));
        await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromMilliseconds(250));
    }

    [Test]
    public async Task ConfigurationSectionBindsOptions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Discovery:ConnectionString"] = "redis.example:6380",
                ["Discovery:KeyPrefix"] = "configured",
                ["Discovery:TimeToLive"] = "00:30:00",
                ["Discovery:DiscoveryTimeout"] = "00:00:07.500",
                ["Discovery:PollInterval"] = "00:00:00.125",
            })
            .Build();
        var builder = Pipeline.CreateBuilder();

        builder.AddRedisMasterDiscovery(configuration.GetSection("Discovery"));
        using var services = builder.Services.BuildServiceProvider();
        var options = services.GetRequiredService<IOptions<RedisDiscoveryOptions>>().Value;

        using (Assert.Multiple())
        {
            await Assert.That(options.ConnectionString).IsEqualTo("redis.example:6380");
            await Assert.That(options.KeyPrefix).IsEqualTo("configured");
            await Assert.That(options.TimeToLive).IsEqualTo(TimeSpan.FromMinutes(30));
            await Assert.That(options.DiscoveryTimeout).IsEqualTo(TimeSpan.FromMilliseconds(7500));
            await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromMilliseconds(125));
        }
    }

    [Test]
    public async Task HostBuildRejectsIncompleteRestConfiguration()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddRedisMasterDiscovery(options => options with { RestUrl = new Uri("https://redis.example") });
        builder.ConfigureDistributedOptions(options => options with { RunId = "test-run" });

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => builder.BuildAsync());

        await Assert.That(exception!.Failures)
            .Contains("RestUrl and RestToken must be configured together.");
    }

    [Test]
    public async Task HostBuildRejectsUnconfiguredRunId()
    {
        var original = Environment.GetEnvironmentVariable("MODULARPIPELINES_RUN_ID");
        try
        {
            Environment.SetEnvironmentVariable("MODULARPIPELINES_RUN_ID", null);
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<NoOpModule>();
            builder.AddRedisMasterDiscovery(options => options with { ConnectionString = "localhost:6379" });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => builder.BuildAsync());

            await Assert.That(exception!.Message).Contains(nameof(DistributedOptions.RunId));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MODULARPIPELINES_RUN_ID", original);
        }
    }

    [Test]
    public async Task RunIdCanBeConfiguredAfterDiscoveryRegistration()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<NoOpModule>();
        builder.AddRedisMasterDiscovery(options => options with { ConnectionString = "localhost:6379" });
        builder.AddDistributedMode(options => options with { RunId = "configured-after-discovery" });

        await using var pipeline = await builder.BuildAsync();
        var options = pipeline.Services.GetRequiredService<IOptions<DistributedOptions>>().Value;

        await Assert.That(options.RunId).IsEqualTo("configured-after-discovery");
    }

    [Test]
    public async Task ValidationAcceptsMaximumTimerDurations()
    {
        var maximumDuration = TimeSpan.FromMilliseconds(4_294_967_294);
        var options = new RedisDiscoveryOptions
        {
            ConnectionString = "localhost:6379",
            DiscoveryTimeout = maximumDuration,
            PollInterval = maximumDuration,
        };

        var result = new RedisDiscoveryOptionsValidator().Validate(null, options);

        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    [Arguments(nameof(RedisDiscoveryOptions.DiscoveryTimeout), 4_294_967_295L)]
    [Arguments(nameof(RedisDiscoveryOptions.PollInterval), 4_294_967_295L)]
    [Arguments(nameof(RedisDiscoveryOptions.DiscoveryTimeout), 0L)]
    [Arguments(nameof(RedisDiscoveryOptions.PollInterval), 0L)]
    [Arguments(nameof(RedisDiscoveryOptions.DiscoveryTimeout), -1L)]
    [Arguments(nameof(RedisDiscoveryOptions.PollInterval), -1L)]
    public async Task ValidationRejectsInvalidTimerDuration(string optionName, long milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var options = new RedisDiscoveryOptions { ConnectionString = "localhost:6379" };
        options = optionName == nameof(RedisDiscoveryOptions.DiscoveryTimeout)
            ? options with { DiscoveryTimeout = duration }
            : options with { PollInterval = duration };

        var result = new RedisDiscoveryOptionsValidator().Validate(null, options);

        await Assert.That(result.Failed).IsTrue();
        var failure = await Assert.That(result.Failures).HasSingleItem();
        await Assert.That(failure).StartsWith(optionName + " must ");
    }

    [Test]
    public async Task HostBuildRejectsInvalidTimings()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddRedisMasterDiscovery(options => options with
        {
            ConnectionString = "localhost:6379",
            TimeToLive = TimeSpan.Zero,
            PollInterval = TimeSpan.Zero,
        });
        builder.ConfigureDistributedOptions(options => options with { RunId = "test-run" });

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => builder.BuildAsync());

        await Assert.That(exception!.Failures.Count()).IsEqualTo(2);
    }

    [Test]
    public async Task Discovery_Does_Not_Register_An_Application_Connection()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddRedisMasterDiscovery(options => options with { ConfigureConnection = configuration => configuration with { UseTls = true } });

        await Assert.That(builder.Services.Any(descriptor =>
                descriptor.ServiceType == typeof(IRespireClient) || descriptor.ServiceType == typeof(RespireClient)))
            .IsFalse();
    }

    private sealed class NoOpModule : Module<int>
    {
        protected override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }
}
