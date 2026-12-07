using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModularPipelines.Context;
using ModularPipelines.Distributed.Configuration;
using ModularPipelines.Distributed;
using ModularPipelines.Distributed.Master;
using ModularPipelines.Distributed.Worker;
using ModularPipelines.Engine;
using ModularPipelines.Extensions;
using ModularPipelines.Modules;
using ModularPipelines.TestHelpers;
using ModularPipelines.Validation;

namespace ModularPipelines.Distributed.UnitTests.Configuration;

[TUnit.Core.NotInParallel("ProcessEnvironment")]
public class DistributedOptionsTests
{
    [Test]
    [Arguments(-1, true)]
    [Arguments(0, true)]
    [Arguments(1, false)]
    public async Task WorkerHeartbeatInterval_Validates_Timer_Bound(int offsetInMilliseconds, bool valid)
    {
        var maximumMilliseconds = uint.MaxValue - 1L;
        var options = new DistributedOptions
        {
            WorkerHeartbeatInterval = TimeSpan.FromMilliseconds(maximumMilliseconds + offsetInMilliseconds),
            // Keep both liveness timeouts greater than the interval to isolate the timer-bound check.
            WorkerTimeout = TimeSpan.FromMilliseconds(maximumMilliseconds + 2),
            MasterTimeout = TimeSpan.FromMilliseconds(maximumMilliseconds + 2),
        }.EnableForTest();

        var failures = DistributedOptionsValidator.Validate(options);

        await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.WorkerHeartbeatInterval", StringComparison.Ordinal)))
            .IsEqualTo(!valid);
    }

    [Test]
    [Arguments(4294967294L, true)]
    [Arguments(4294967295L, false)]
    public async Task Liveness_Timeouts_Validate_Timer_Bound(long milliseconds, bool valid)
    {
        var timeout = TimeSpan.FromMilliseconds(milliseconds);
        var options = new DistributedOptions { WorkerTimeout = timeout, MasterTimeout = timeout }.EnableForTest();

        var failures = DistributedOptionsValidator.Validate(options);

        using (Assert.Multiple())
        {
            await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.WorkerTimeout", StringComparison.Ordinal)))
                .IsEqualTo(!valid);
            await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.MasterTimeout", StringComparison.Ordinal)))
                .IsEqualTo(!valid);
        }
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, false)]
    [Arguments(1, true)]
    [Arguments(3, true)]
    public async Task Lease_Expiration_Budget_Must_Be_Positive(int budget, bool valid)
    {
        var options = new DistributedOptions { MaxModuleLeaseExpirations = budget }.EnableForTest();
        var failures = DistributedOptionsValidator.Validate(options);
        await Assert.That(failures.Any(failure => failure.Contains(nameof(DistributedOptions.MaxModuleLeaseExpirations))))
            .IsEqualTo(!valid);
        await Assert.That(new DistributedOptions().MaxModuleLeaseExpirations).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Invalid_Artifact_Compression_Is_Rejected_In_Local_And_Distributed_Mode(bool distributed)
    {
        var options = new DistributedOptions
        {
            ArtifactCompressionLevel = (System.IO.Compression.CompressionLevel) 99,
        };
        if (distributed)
        {
            options = options.EnableForTest();
        }

        var failures = DistributedOptionsValidator.Validate(options);

        await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.ArtifactCompressionLevel", StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    public async Task Run_Cleanup_Defaults_To_Always_With_A_Two_Minute_Timeout()
    {
        var options = new DistributedOptions();

        using (Assert.Multiple())
        {
            await Assert.That(options.RunCleanup).IsEqualTo(DistributedRunCleanupPolicy.Always);
            await Assert.That(options.RunCleanupTimeout).IsEqualTo(TimeSpan.FromMinutes(2));
        }
    }

    [Test]
    public async Task Invalid_Run_Cleanup_Options_Are_Rejected_In_Distributed_Mode()
    {
        var options = new DistributedOptions
        {
            RunCleanup = (DistributedRunCleanupPolicy) 99,
            RunCleanupTimeout = TimeSpan.Zero,
        }.EnableForTest();

        var failures = DistributedOptionsValidator.Validate(options);

        using (Assert.Multiple())
        {
            await Assert.That(failures).Contains("Distributed.RunCleanup must be a defined DistributedRunCleanupPolicy value.");
            await Assert.That(failures).Contains(
                "Distributed.RunCleanupTimeout must be positive and no greater than 4294967294 milliseconds.");
        }
    }

    [Test]
    [Arguments(0L, false)]
    [Arguments(-1L, true)]
    [Arguments(-2L, false)]
    [Arguments(100L, true)]
    [Arguments((long) uint.MaxValue - 1, true)]
    [Arguments((long) uint.MaxValue, false)]
    public async Task ModuleResultTimeout_Validates_Timer_Bounds_And_Allows_Infinite(long milliseconds, bool valid)
    {
        var options = new DistributedOptions { ModuleResultTimeout = TimeSpan.FromMilliseconds(milliseconds) }.EnableForTest();

        var failures = DistributedOptionsValidator.Validate(options);

        await Assert.That(failures.Any(failure => failure.Contains(nameof(DistributedOptions.ModuleResultTimeout))))
            .IsEqualTo(!valid);
    }

    [Test]
    [Arguments(-1L, false)]
    [Arguments(0L, false)]
    [Arguments((long) uint.MaxValue - 1, true)]
    [Arguments((long) uint.MaxValue, false)]
    public async Task RunCleanupTimeout_Requires_A_Positive_Supported_Timer_Duration(long milliseconds, bool valid)
    {
        var options = new DistributedOptions { RunCleanupTimeout = TimeSpan.FromMilliseconds(milliseconds) }.EnableForTest();

        var failures = DistributedOptionsValidator.Validate(options);

        await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.RunCleanupTimeout", StringComparison.Ordinal)))
            .IsEqualTo(!valid);
    }

    [Test]
    public async Task ModuleResultTimeout_Defaults_To_Forty_Five_Minutes()
    {
        var options = new DistributedOptions();

        using (Assert.Multiple())
        {
            await Assert.That(options.WorkerRegistrationTimeout).IsEqualTo(TimeSpan.FromMinutes(5));
            await Assert.That(options.MinimumWorkerCount).IsEqualTo(0);
            await Assert.That(options.ModuleResultTimeout).IsEqualTo(TimeSpan.FromMinutes(45));
            await Assert.That(options.RequireExplicitRunId).IsFalse();
        }
    }

    [Test]
    public async Task Capabilities_CanBeBoundFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Distributed:Capabilities:0"] = "docker",
                ["Distributed:Capabilities:1"] = "gpu",
                ["Distributed:WorkerRegistrationTimeout"] = "00:00:30",
                ["Distributed:MinimumWorkerCount"] = "2",
            })
            .Build();
        var options = new DistributedOptions();

        configuration.GetSection("Distributed").Bind(options);

        using (Assert.Multiple())
        {
            await Assert.That(options.Capabilities)
                .IsEquivalentTo([Capability.Docker, Capability.Gpu]);
            await Assert.That(options.WorkerRegistrationTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
            await Assert.That(options.MinimumWorkerCount).IsEqualTo(2);
        }
    }

    [Test]
    public async Task Auto_Role_Uses_Instance_Index()
    {
        var master = new RoleDetector(Microsoft.Extensions.Options.Options.Create(new DistributedOptions
        {
            InstanceIndex = 0,
        }));
        var worker = new RoleDetector(Microsoft.Extensions.Options.Options.Create(new DistributedOptions
        {
            InstanceIndex = 2,
        }));

        using (Assert.Multiple())
        {
            await Assert.That(master.DetectRole()).IsEqualTo(DistributedRole.Master);
            await Assert.That(worker.DetectRole()).IsEqualTo(DistributedRole.Worker);
        }
    }

    [Test]
    public async Task Explicit_Role_Overrides_Instance_Index()
    {
        var master = new RoleDetector(Microsoft.Extensions.Options.Options.Create(new DistributedOptions
        {
            InstanceIndex = 4,
            Role = DistributedRole.Master,
        }));
        var worker = new RoleDetector(Microsoft.Extensions.Options.Options.Create(new DistributedOptions
        {
            InstanceIndex = 0,
            Role = DistributedRole.Worker,
        }));

        using (Assert.Multiple())
        {
            await Assert.That(master.DetectRole()).IsEqualTo(DistributedRole.Master);
            await Assert.That(worker.DetectRole()).IsEqualTo(DistributedRole.Worker);
        }
    }

    [Test]
    public async Task Legacy_Instance_Environment_Variable_Does_Not_Override_Role()
    {
        var previousValue = Environment.GetEnvironmentVariable("MODULAR_PIPELINES_INSTANCE");

        try
        {
            Environment.SetEnvironmentVariable("MODULAR_PIPELINES_INSTANCE", "0");
            var detector = new RoleDetector(Microsoft.Extensions.Options.Options.Create(new DistributedOptions
            {
                InstanceIndex = 2,
            }));

            await Assert.That(detector.DetectRole()).IsEqualTo(DistributedRole.Worker);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MODULAR_PIPELINES_INSTANCE", previousValue);
        }
    }

    [Test]
    public async Task Registration_Activates_Distributed_Backend_With_One_Instance()
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with { TotalInstances = 1 });
        builder.AddModule<NoOpModule>();

        await using var pipeline = await builder.BuildAsync();

        await Assert.That(pipeline.Services.GetRequiredService<IExecutionBackend>())
            .IsTypeOf<DistributedModuleExecutor>();
    }

    [Test]
    public async Task RequireExplicitRunId_Turns_On_The_Requirement_And_Startup_Validation()
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with { RunId = "explicit-run" });

        builder.RequireExplicitRunId();

        using var provider = builder.Services.BuildServiceProvider();
        using (Assert.Multiple())
        {
            await Assert.That(provider.GetRequiredService<IOptions<DistributedOptions>>().Value.RequireExplicitRunId)
                .IsTrue();
            await Assert.That(provider.GetServices<IAsyncStartupValidator>()).IsNotEmpty();
        }
    }

    [Test]
    public async Task RequireExplicitRunId_Survives_A_Later_Binding_That_Turns_It_Off()
    {
        var previousRunId = Environment.GetEnvironmentVariable("MODULARPIPELINES_RUN_ID");

        try
        {
            Environment.SetEnvironmentVariable("MODULARPIPELINES_RUN_ID", null);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Distributed:TotalInstances"] = "1",
                    ["Distributed:RequireExplicitRunId"] = "false",
                })
                .Build();
            var builder = TestPipelineBuilder.Create();
            builder.RequireExplicitRunId();
            builder.AddDistributedMode(configuration.GetSection("Distributed"));
            builder.AddModule<NoOpModule>();

            // The backend's requirement was registered first, so the binding above would have
            // reset the flag; run identifier resolution must still refuse the generated fallback.
            await Assert.That(async () => await builder.BuildAsync())
                .Throws<InvalidOperationException>()
                .And.HasMessageContaining("requires one shared RunId");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MODULARPIPELINES_RUN_ID", previousRunId);
        }
    }

    [Test]
    public async Task Multiple_Instances_Without_A_Shared_Coordinator_Fail_At_Startup()
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with
        {
            TotalInstances = 2,
            InstanceIndex = 1,
            RunId = "shared-run",
        });
        builder.AddModule<NoOpModule>();

        var exception = await Assert.That(async () =>
            {
                await using var pipeline = await builder.BuildAsync();
                _ = pipeline.Services.GetRequiredService<IExecutionBackend>();
            })
            .Throws<InvalidOperationException>();
        await Assert.That(exception!.Message).Contains("no shared coordinator");
    }

    [Test]
    public async Task Instance_Index_Must_Be_Less_Than_Total_Instances()
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with
        {
            TotalInstances = 2,
            InstanceIndex = 2,
            RunId = "shared-run",
        });
        builder.AddModule<NoOpModule>();

        var result = await builder.ValidateAsync();

        await Assert.That(result.Errors.Any(error => error.Message.Contains("Distributed.InstanceIndex"))).IsTrue();
    }

    [Test]
    public async Task Worker_Timeout_Must_Exceed_The_Heartbeat_Interval()
    {
        var failures = DistributedOptionsValidator.Validate(new DistributedOptions
        {
            WorkerHeartbeatInterval = TimeSpan.FromSeconds(10),
            WorkerTimeout = TimeSpan.FromSeconds(10),
        }.EnableForTest());

        await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.WorkerTimeout", StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    public async Task Master_Timeout_Must_Exceed_The_Heartbeat_Interval()
    {
        var failures = DistributedOptionsValidator.Validate(new DistributedOptions
        {
            WorkerHeartbeatInterval = TimeSpan.FromSeconds(10),
            MasterTimeout = TimeSpan.FromSeconds(10),
        }.EnableForTest());

        await Assert.That(failures.Any(failure => failure.StartsWith("Distributed.MasterTimeout", StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    public async Task Registering_Two_Coordinator_Backends_Fails()
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with { RunId = "run" });
        builder.AddDistributedCoordinator<ModularPipelines.Distributed.Coordination.InMemoryDistributedCoordinator>();
        builder.AddDistributedCoordinatorFactory<UnusedCoordinatorFactory>();
        builder.AddModule<NoOpModule>();

        var exception = await Assert.That(async () => await builder.BuildAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(exception!.Message).Contains("More than one distributed coordinator backend");
    }

    [Test]
    public async Task DependencyBasedPostConfigure_Selects_Worker_Backend()
    {
        var builder = TestPipelineBuilder.Create();
        builder.Services.AddSingleton(new RoleSelection(DistributedRole.Worker));
        builder.Services.AddOptions<DistributedOptions>()
            .PostConfigure<RoleSelection>((options, selection) =>
                typeof(DistributedOptions).GetProperty(nameof(DistributedOptions.Role))!.SetValue(options, selection.Role));
        builder.AddDistributedMode(_ => _);
        builder.AddModule<NoOpModule>();

        await using var pipeline = await builder.BuildAsync();

        await Assert.That(pipeline.Services.GetRequiredService<IExecutionBackend>())
            .IsTypeOf<WorkerModuleExecutor>();
    }

    [Test]
    public async Task Invalid_MaxParallelism_Fails_Pipeline_Validation()
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with { MaxParallelism = 0 });
        builder.AddModule<NoOpModule>();

        var result = await builder.ValidateAsync();

        await Assert.That(result.Errors.Any(error =>
            error.Category == ValidationErrorCategory.Options
            && error.Message.Contains("Distributed.MaxParallelism"))).IsTrue();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task MaxParallelism_Validation_Does_Not_Require_Pipeline_Options(int maxParallelism)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<DistributedOptions>>(
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions { MaxParallelism = maxParallelism }));
        await using var provider = services.BuildServiceProvider();

        var result = await new OptionsValidator().ValidateAsync(provider, CancellationToken.None);

        await Assert.That(result.Errors.Any(error =>
            error.Category == ValidationErrorCategory.Options
            && error.Message.Contains("Distributed.MaxParallelism"))).IsEqualTo(maxParallelism < 1);
    }

    [Test]
    public async Task Parameterless_Registration_Binds_Standard_Environment_Variables()
    {
        var previousInstanceIndex = Environment.GetEnvironmentVariable("MODULARPIPELINES_INSTANCE_INDEX");
        var previousTotalInstances = Environment.GetEnvironmentVariable("MODULARPIPELINES_TOTAL_INSTANCES");
        var previousMaxParallelism = Environment.GetEnvironmentVariable("MODULARPIPELINES_MAX_PARALLELISM");
        var previousRunId = Environment.GetEnvironmentVariable("MODULARPIPELINES_RUN_ID");
        var previousRole = Environment.GetEnvironmentVariable("MODULARPIPELINES_ROLE");

        try
        {
            Environment.SetEnvironmentVariable("MODULARPIPELINES_INSTANCE_INDEX", "3");
            Environment.SetEnvironmentVariable("MODULARPIPELINES_TOTAL_INSTANCES", "5");
            Environment.SetEnvironmentVariable("MODULARPIPELINES_MAX_PARALLELISM", "3");
            Environment.SetEnvironmentVariable("MODULARPIPELINES_RUN_ID", "test-run");
            Environment.SetEnvironmentVariable("MODULARPIPELINES_ROLE", "worker");
            var builder = TestPipelineBuilder.Create();

            builder.AddDistributedMode();

            using var provider = builder.Services.BuildServiceProvider();
            var options = provider.GetRequiredService<IOptions<DistributedOptions>>().Value;
            using (Assert.Multiple())
            {
                await Assert.That(options.InstanceIndex).IsEqualTo(3);
                await Assert.That(options.TotalInstances).IsEqualTo(5);
                await Assert.That(options.MaxParallelism).IsEqualTo(3);
                await Assert.That(options.RunId).IsEqualTo("test-run");
                await Assert.That(options.Role).IsEqualTo(DistributedRole.Worker);
                await Assert.That(options.Enabled).IsTrue();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("MODULARPIPELINES_INSTANCE_INDEX", previousInstanceIndex);
            Environment.SetEnvironmentVariable("MODULARPIPELINES_TOTAL_INSTANCES", previousTotalInstances);
            Environment.SetEnvironmentVariable("MODULARPIPELINES_MAX_PARALLELISM", previousMaxParallelism);
            Environment.SetEnvironmentVariable("MODULARPIPELINES_RUN_ID", previousRunId);
            Environment.SetEnvironmentVariable("MODULARPIPELINES_ROLE", previousRole);
        }
    }

    private sealed class UnusedCoordinatorFactory : IDistributedCoordinatorFactory
    {
        public Task<IDistributedMasterCoordinator> CreateMasterAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IDistributedWorkerCoordinator> CreateWorkerAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class NoOpModule : Module<int>
    {
        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed record RoleSelection(DistributedRole Role);
}

internal static class DistributedOptionsTestExtensions
{
    public static DistributedOptions EnableForTest(this DistributedOptions options)
    {
        return options with { Enabled = true };
    }
}
