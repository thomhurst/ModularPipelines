using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModularPipelines.Distributed.Coordination;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Execution;
using ModularPipelines.Events;
using ModularPipelines.Exceptions;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.TestHelpers;
using Moq;

namespace ModularPipelines.Distributed.UnitTests.Integration;

public class DistributedFailureModePipelineTests
{
    private const string MasterCapability = "failure-mode-master";
    private const string WorkerCapability = "failure-mode-worker";
    private const string CleanupLock = "failure-cleanup";
    private const string FailureMessage = "Failure mode test exception";

    [Test]
    [Arguments(FailureMode.FailFast)]
    [Arguments(FailureMode.ContinueOnFailure)]
    [Timeout(30_000)]
    public async Task Failure_Mode_Controls_Remote_Work(FailureMode mode, CancellationToken cancellationToken)
    {
        var coordinator = new InMemoryDistributedCoordinator();
        var workerExecution = new WorkerExecution();
        var runId = Guid.NewGuid().ToString("N");

        PipelineBuilder CreateBuilder(int index)
        {
            var builder = TestPipelineBuilder.Create();
            builder.ConfigureOptions(options => options with { FailureMode = mode });
            builder.AddDistributedMode(options => options with
            {
                InstanceIndex = index,
                RunId = runId,
                TotalInstances = 2,
                MinimumWorkerCount = 1,
                WorkerRegistrationTimeout = TimeSpan.FromSeconds(10),
                ModuleResultTimeout = TimeSpan.FromSeconds(10),
                Capabilities = [new Capability(index == 0 ? MasterCapability : WorkerCapability)],
            });
            builder.Services.AddSingleton(workerExecution);
            if (mode == FailureMode.FailFast)
            {
                builder.Services.AddSingleton<IModuleEventHandler, WaitForWorkerCancellation>();
            }
            builder.Services.AddSingleton<IDistributedMasterCoordinator>(coordinator);
            builder.Services.AddSingleton<IDistributedWorkerCoordinator>(coordinator);
            builder.AddModule<FailingModule>();
            builder.AddModule<IndependentModule>();
            builder.AddModule<RequiredDependent>();
            builder.AddModule<IndependentFollowUp>();
            return builder;
        }

        await using var master = await CreateBuilder(0).BuildAsync();
        await using var worker = await CreateBuilder(1).BuildAsync();
        var masterRun = master.RunAsync(cancellationToken);
        var workerRun = worker.RunAsync(cancellationToken);

        var results = master.Services.GetRequiredService<IModuleResultRegistry>();
        var broadcast = coordinator.WaitForCancellationAsync(CancellationToken.None);

        try
        {
            await Task.WhenAll(masterRun, workerRun);
        }
        catch (Exception exception) when (mode == FailureMode.FailFast
            && exception is ModuleFailedException or PipelineFailedException)
        {
            // FailFast reports the module failure by throwing after teardown.
        }

        var failedResult = results.GetResult(typeof(FailingModule));
        await Assert.That(failedResult?.Status).IsEqualTo(ModuleStatus.Failed);
        await Assert.That(failedResult?.ExceptionOrDefault?.ToString()).Contains(FailureMessage);

        var independentResult = results.GetResult(typeof(IndependentModule));
        var followUpResult = results.GetResult(typeof(IndependentFollowUp));
        if (mode == FailureMode.FailFast)
        {
            await Assert.That(masterRun.IsFaulted).IsTrue();
            await Assert.That(broadcast.IsCompletedSuccessfully).IsTrue();
            await Assert.That(await broadcast).IsEqualTo(DistributedCancellationReason.PipelineFailed);
            await Assert.That(independentResult?.Status).IsEqualTo(ModuleStatus.Canceled);
            await Assert.That(followUpResult?.Status).IsEqualTo(ModuleStatus.Canceled);
            await Assert.That(workerExecution.CancellationObserved.Task.IsCompletedSuccessfully).IsTrue();
            await Assert.That(workerExecution.FailureHandlerFinished.Task.IsCompletedSuccessfully).IsTrue();
        }
        else
        {
            await Assert.That(broadcast.IsCompleted).IsFalse();
            await Assert.That((await masterRun).Succeeded).IsFalse();
            await Assert.That(independentResult?.Status).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That(followUpResult?.Status).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That(results.GetResult(typeof(RequiredDependent))?.Status).IsEqualTo(ModuleStatus.DependencyFailed);
            await Assert.That(workerExecution.CancellationObserved.Task.IsCompleted).IsFalse();
        }
    }

    [Test]
    [Arguments(FailureMode.FailFast, false, false, false)]
    [Arguments(FailureMode.ContinueOnFailure, false, false, false)]
    [Arguments(FailureMode.FailFast, true, false, false)]
    [Arguments(FailureMode.FailFast, false, true, false)]
    [Arguments(FailureMode.FailFast, false, false, true)]
    [Timeout(30_000)]
    public async Task Master_Waits_For_Remote_Failure_Cleanup(
        FailureMode mode,
        bool alwaysRunThrows,
        bool cleanupPollTimesOut,
        bool resultWaitCanceled,
        CancellationToken cancellationToken)
    {
        var coordinator = new CompletionTrackingCoordinator(cleanupPollTimesOut, resultWaitCanceled);
        var cleanup = new FailureCleanup();
        var alwaysRunFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alwaysRunFailure = new InvalidOperationException("AlwaysRun finalization failed");
        var runId = Guid.NewGuid().ToString("N");

        PipelineBuilder CreateBuilder(int index)
        {
            var builder = TestPipelineBuilder.Create();
            builder.ConfigureOptions(options => options with { FailureMode = mode });
            builder.AddDistributedMode(options => options with
            {
                InstanceIndex = index,
                RunId = runId,
                TotalInstances = 2,
                MinimumWorkerCount = 1,
                WorkerHeartbeatInterval = cleanupPollTimesOut ? TimeSpan.FromSeconds(15) : TimeSpan.FromMilliseconds(100),
                WorkerRegistrationTimeout = TimeSpan.FromSeconds(10),
                ModuleResultTimeout = cleanupPollTimesOut ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(10),
                Capabilities = [new Capability(index == 0 ? MasterCapability : WorkerCapability)],
            });
            builder.Services.AddSingleton(cleanup);
            builder.Services.AddSingleton<IModuleEventHandler, BlockingFailureHandler>();
            if (index == 0 && alwaysRunThrows)
            {
                var alwaysRun = new Mock<IAlwaysRunHandler>();
                alwaysRun.Setup(handler => handler.WaitForAlwaysRunModulesAsync(
                        It.IsAny<IModuleScheduler>(),
                        It.IsAny<IReadOnlyList<IModule>>(),
                        It.IsAny<Func<ModuleState, Task>>()))
                    .Returns(() =>
                    {
                        alwaysRunFailed.TrySetResult();
                        return Task.FromException(alwaysRunFailure);
                    });
                builder.Services.AddSingleton(alwaysRun.Object);
            }

            builder.Services.AddSingleton<IDistributedMasterCoordinator>(coordinator);
            builder.Services.AddSingleton<IDistributedWorkerCoordinator>(coordinator);
            builder.AddModule<RemoteFailingModule>();
            if (resultWaitCanceled)
            {
                builder.AddModule<FailFastTriggerModule>();
            }

            if (!alwaysRunThrows && !cleanupPollTimesOut)
            {
                builder.AddModule<KeyedAlwaysRunModule>();
            }

            return builder;
        }

        await using var master = await CreateBuilder(0).BuildAsync();
        await using var worker = await CreateBuilder(1).BuildAsync();
        var masterRun = master.RunAsync(cancellationToken);
        var workerRun = worker.RunAsync(cancellationToken);
        var prematurelyCompleted = false;
        try
        {
            await cleanup.Started.Task.WaitAsync(cancellationToken);
            if (alwaysRunThrows)
            {
                await alwaysRunFailed.Task.WaitAsync(cancellationToken);
            }
            if (mode == FailureMode.FailFast)
            {
                var reason = await coordinator.WaitForCancellationAsync(cancellationToken);
                await Assert.That(reason).IsEqualTo(DistributedCancellationReason.PipelineFailed);
            }
            else
            {
                var result = coordinator.WaitForResultAsync(ModuleId.FromType(typeof(RemoteFailingModule)), cancellationToken);
                await Assert.That(result.IsCompleted).IsFalse();
            }

            if (cleanupPollTimesOut)
            {
                await coordinator.CleanupPollStarted.Task.WaitAsync(cancellationToken);
            }

            try
            {
                await coordinator.Completed.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
                prematurelyCompleted = true;
            }
            catch (TimeoutException)
            {
                // The handler is still blocked, so the master cannot signal completion yet.
            }
        }
        finally
        {
            cleanup.Release.TrySetResult();
            try
            {
                await Task.WhenAll(masterRun, workerRun);
            }
            catch (Exception exception) when (mode == FailureMode.FailFast
                && (exception is ModuleFailedException or PipelineFailedException
                    || ReferenceEquals(exception, alwaysRunFailure)))
            {
                // The failing result is raised only after the master has finalized the run.
            }
        }

        await Assert.That(prematurelyCompleted).IsFalse();
        if (!alwaysRunThrows && !cleanupPollTimesOut)
        {
            await Assert.That(cleanup.AlwaysRunStartedAt).IsGreaterThanOrEqualTo(cleanup.FinishedAt);
        }

        var failedModuleId = ModuleId.FromType(typeof(RemoteFailingModule));
        var finalResult = await coordinator.WaitForResultAsync(failedModuleId, cancellationToken);
        await Assert.That(finalResult.CommandCount).IsEqualTo(2);
        var masterCommands = master.Services.GetRequiredService<ICommandExecutionCounter>();
        await Assert.That(masterCommands.GetCount(typeof(RemoteFailingModule))).IsEqualTo(2);
        var report = master.Services.GetRequiredService<DistributedTelemetryTracker>()
            .CreateReport(DateTimeOffset.MinValue, DateTimeOffset.UtcNow, 2);
        await Assert.That(report!.Modules.Single(module => module.ModuleId == failedModuleId).ExecutionFinishedAt)
            .IsGreaterThanOrEqualTo(cleanup.FinishedAt);
        if (alwaysRunThrows)
        {
            await Assert.That(masterRun.Exception?.InnerException).IsSameReferenceAs(alwaysRunFailure);
        }

        await Assert.That(coordinator.Completed.Task.IsCompletedSuccessfully).IsTrue();
        await Assert.That(master.Services.GetRequiredService<IModuleResultRegistry>()
            .GetResult(typeof(RemoteFailingModule))?.Status).IsEqualTo(ModuleStatus.Failed);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Ignored_Failure_Does_Not_Stop_Required_Dependent(CancellationToken cancellationToken)
    {
        var builder = TestPipelineBuilder.Create();
        builder.AddDistributedMode(options => options with { TotalInstances = 1 });
        builder.AddModule<IgnoredFailureModule>();
        builder.AddModule<IgnoredFailureDependent>();

        await using var pipeline = await builder.BuildAsync();
        var summary = await pipeline.RunAsync(cancellationToken);

        var results = pipeline.Services.GetRequiredService<IModuleResultRegistry>();
        await Assert.That(summary.Succeeded).IsTrue();
        await Assert.That(results.GetResult(typeof(IgnoredFailureModule))?.Status).IsEqualTo(ModuleStatus.FailureIgnored);
        await Assert.That(results.GetResult(typeof(IgnoredFailureDependent))?.Status).IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    [Arguments(true, ModuleStatus.DependencyFailed)]
    [Arguments(false, ModuleStatus.Succeeded)]
    [Timeout(30_000)]
    public async Task Optional_Dependency_Blocks_Dependent_Only_When_Registered_And_Failed(
        bool registerDependency, ModuleStatus expectedStatus, CancellationToken cancellationToken)
    {
        var builder = TestPipelineBuilder.Create();
        builder.ConfigureOptions(options => options with { FailureMode = FailureMode.ContinueOnFailure });
        builder.AddDistributedMode(options => options with
        {
            TotalInstances = 1,
            Capabilities = [new Capability(WorkerCapability)],
        });
        builder.AddModule<OptionalFailureDependent>();
        if (registerDependency)
        {
            builder.AddModule<RemoteFailingModule>();
        }

        await using var pipeline = await builder.BuildAsync();
        await pipeline.RunAsync(cancellationToken);

        var results = pipeline.Services.GetRequiredService<IModuleResultRegistry>();
        await Assert.That(results.GetResult(typeof(OptionalFailureDependent))?.Status).IsEqualTo(expectedStatus);
    }

    private sealed class CompletionTrackingCoordinator(bool cleanupPollTimesOut, bool resultWaitCanceled)
        : InMemoryDistributedCoordinator, IDistributedMasterCoordinator
    {
        private int _interceptedResultWait;

        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CleanupPollStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<SerializedModuleResult> IDistributedWorkerCoordinator.WaitForResultAsync(
            ModuleId moduleId, CancellationToken cancellationToken)
        {
            if (resultWaitCanceled && moduleId == ModuleId.FromType(typeof(RemoteFailingModule))
                && Interlocked.Exchange(ref _interceptedResultWait, 1) == 0)
            {
                // Model a remote waiter that observes cancellation before reading a stored early result.
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return await WaitForResultAsync(moduleId, cancellationToken);
        }

        async Task<IReadOnlyList<ModuleLease>> IDistributedMasterCoordinator.GetActiveLeasesAsync(CancellationToken cancellationToken)
        {
            var leases = await GetActiveLeasesAsync(cancellationToken);
            if (cleanupPollTimesOut && leases.Any(lease => lease.FailureCleanupPending))
            {
                CleanupPollStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return leases;
        }

        async Task IDistributedMasterCoordinator.SignalCompletionAsync(CancellationToken cancellationToken)
        {
            await SignalCompletionAsync(cancellationToken);
            Completed.TrySetResult();
        }
    }

    private sealed class FailureCleanup
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset FinishedAt { get; set; }

        public DateTimeOffset AlwaysRunStartedAt { get; set; }
    }

    private sealed class BlockingFailureHandler(
        FailureCleanup cleanup, ICommandExecutionCounter commands) : IModuleEventHandler
    {
        public async Task OnModuleFailureAsync(IModuleHookContext context, Exception exception, CancellationToken cancellationToken)
        {
            if (context.ModuleType != typeof(RemoteFailingModule))
            {
                return;
            }

            cleanup.Started.TrySetResult();
            await cleanup.Release.Task.WaitAsync(cancellationToken);
            commands.Record(typeof(RemoteFailingModule));
            cleanup.FinishedAt = DateTimeOffset.UtcNow;
        }
    }

    [DependsOn<RemoteFailingModule>]
    [NotInParallel(CleanupLock)]
    [RequiresCapability(MasterCapability)]
    private sealed class KeyedAlwaysRunModule(FailureCleanup cleanup) : Module<bool>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module.WithAlwaysRun();

        protected internal override Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            cleanup.AlwaysRunStartedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(true);
        }
    }

    [NotInParallel(CleanupLock)]
    [RequiresCapability(WorkerCapability)]
    private sealed class RemoteFailingModule(ICommandExecutionCounter commands) : Module<bool>
    {
        protected internal override Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            commands.Record(typeof(RemoteFailingModule));
            throw new InvalidDataException(FailureMessage);
        }
    }

    [DependsOn<RemoteFailingModule>(Optional = true)]
    private sealed class OptionalFailureDependent : SimpleTestModule<bool>
    {
        protected override bool Result => true;
    }

    [RequiresCapability(MasterCapability)]
    private sealed class FailFastTriggerModule(FailureCleanup cleanup) : Module<bool>
    {
        protected internal override async Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            await cleanup.Started.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("Cancel the remote result wait");
        }
    }

    private sealed class WorkerExecution
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FailureHandlerFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class WaitForWorkerCancellation(WorkerExecution worker) : IModuleEventHandler
    {
        public async Task OnModuleFailureAsync(IModuleHookContext context, Exception exception, CancellationToken cancellationToken)
        {
            if (context.ModuleType == typeof(FailingModule))
            {
                // Bound the wait so the regression fails without leaving a blocked pipeline.
                await worker.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                worker.FailureHandlerFinished.TrySetResult();
            }
        }
    }

    [RequiresCapability(MasterCapability)]
    private sealed class FailingModule(WorkerExecution worker) : Module<bool>
    {
        protected internal override async Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            await worker.Started.Task.WaitAsync(cancellationToken);
            throw new InvalidDataException(FailureMessage);
        }
    }

    [RequiresCapability(WorkerCapability)]
    private sealed class IndependentModule(
        WorkerExecution worker,
        IOptions<PipelineOptions> options,
        IDistributedWorkerCoordinator coordinator) : Module<bool>
    {
        protected internal override async Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => worker.CancellationObserved.TrySetResult());
            worker.Started.TrySetResult();
            if (options.Value.FailureMode == FailureMode.FailFast)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            else
            {
                // Keep running until the master handles the failed dependency and publishes its dependent's result.
                await coordinator.WaitForResultAsync(ModuleId.FromType(typeof(RequiredDependent)), cancellationToken);
            }

            return true;
        }
    }

    [RequiresCapability(MasterCapability)]
    [DependsOn<FailingModule>]
    private sealed class RequiredDependent : Module<bool>
    {
        protected internal override Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A required dependency failed.");
    }

    [RequiresCapability(WorkerCapability)]
    [DependsOn<IndependentModule>]
    private sealed class IndependentFollowUp : SimpleTestModule<bool>
    {
        protected override bool Result => true;
    }

    private sealed class IgnoredFailureModule : Module<bool>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module.WithIgnoreFailures();

        protected internal override Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            throw new InvalidDataException(FailureMessage);
    }

    [DependsOn<IgnoredFailureModule>]
    private sealed class IgnoredFailureDependent : SimpleTestModule<bool>
    {
        protected override bool Result => true;
    }
}
