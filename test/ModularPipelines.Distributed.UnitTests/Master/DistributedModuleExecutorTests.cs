using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using ModularPipelines.Attributes;
using ModularPipelines.Caching;
using ModularPipelines.Configuration;
using ModularPipelines;
using ModularPipelines.Distributed.Artifacts;
using ModularPipelines.Distributed.Coordination;
using ModularPipelines.Distributed.Master;
using ModularPipelines.Distributed.Serialization;
using ModularPipelines.Distributed.Worker;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Attributes;
using ModularPipelines.Engine.Dependencies;
using ModularPipelines.Engine.Execution;
using ModularPipelines.Enums;
using ModularPipelines.FileSystem;
using ModularPipelines.Helpers;
using ModularPipelines.Logging;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.TestHelpers;

namespace ModularPipelines.Distributed.UnitTests.Master;

public class DistributedModuleExecutorTests
{
    // Real, empty registries so the master's pre-distribution dependency validation is a no-op
    // for these dependency-free test modules (matches the production DI singletons).
    private static ModuleDependencyRegistry NewDependencyRegistry() => new();

    private static ModuleMetadataRegistry NewMetadataRegistry() =>
        new(new ModuleAttributeEventService());

    private static ModuleResultRegistrar NewResultRegistrar(IModuleResultRegistry resultRegistry) =>
        new(resultRegistry, NullLogger<ModuleResultRegistrar>.Instance);

    private static IParallelLimitProvider NewParallelLimitProvider(int maxParallelism = 2)
    {
        var parallelLimitProvider = new Mock<IParallelLimitProvider>();
        parallelLimitProvider.Setup(x => x.GetMaxDegreeOfParallelism()).Returns(maxParallelism);
        return parallelLimitProvider.Object;
    }

    private static AlwaysRunHandler NewAlwaysRunHandler(IModuleRunner moduleRunner)
    {
        return new AlwaysRunHandler(
            moduleRunner,
            NewParallelLimitProvider(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            NullLogger<AlwaysRunHandler>.Instance,
            TimeProvider.System);
    }

    // --- Test module types ---

    private class SimpleResult
    {
        public string Message { get; set; } = string.Empty;
    }

    private class DistributedModule : Module<SimpleResult>
    {
        protected internal override Task<SimpleResult> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult<SimpleResult>(new SimpleResult { Message = "done" });
    }

    [ModuleId("cached-distributed-module")]
    private class CachedDistributedModule : Module<SimpleResult>
    {
        protected override void Configure(ModuleConfigurationBuilder module) =>
            module.WithCacheKeyPart("stable-input");

        protected internal override Task<SimpleResult> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A master cache hit must skip execution.");
    }

    [DependsOn<CachedDistributedModule>]
    private sealed class CachedDependentModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            Task.FromResult("dependent");
    }

    private sealed record PathResult(FilePath File, FolderPath Folder);

    private sealed class CachedPathModule : Module<PathResult>
    {
        protected override void Configure(ModuleConfigurationBuilder module) =>
            module.WithCacheKeyPart("paths");

        protected internal override Task<PathResult> ExecuteAsync(
            IModuleContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The coordinator must restore or collect the result.");
    }

    private sealed class AnotherCachedDistributedModule : Module<SimpleResult>
    {
        protected override void Configure(ModuleConfigurationBuilder module) =>
            module.WithCacheKeyPart("another-stable-input");

        protected internal override Task<SimpleResult> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A master cache hit must skip execution.");
    }

    [ProducesArtifact("cached-output", "cached-output.txt")]
    private sealed class CachedArtifactModule : Module<SimpleResult>
    {
        protected override void Configure(ModuleConfigurationBuilder module) =>
            module.WithCacheKeyPart("cached-artifact-input");

        protected internal override Task<SimpleResult> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A master cache hit must skip execution.");
    }

    [RequiresCapability(Capability.Names.Linux, Capability.Names.Windows)]
    private class CachedModuleWithConflictingCapabilities : Module<SimpleResult>
    {
        protected override void Configure(ModuleConfigurationBuilder module) =>
            module.WithCacheKeyPart("stable-input");

        protected internal override Task<SimpleResult> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SimpleResult());
    }

    private class ShortTimeoutDistributedModule : Module<SimpleResult>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
                .WithTimeout(TimeSpan.FromMilliseconds(50));

        protected internal override Task<SimpleResult> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult<SimpleResult>(new SimpleResult { Message = "done" });
    }

    [RunIf<OnLinux>]
    private class LinuxOnlyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult<string>("linux done");
    }

    [RequiresCapability(Capability.Names.Gpu)]
    private sealed class GpuOnlyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult("gpu done");
    }

    [RequiresCapability(Capability.Names.Gpu)]
    private sealed class ShortTimeoutGpuOnlyModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithTimeout(TimeSpan.FromMilliseconds(25));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult("gpu done");
    }

    [RunIf<OnUnix>]
    private class UnixModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult<string>("unix done");
    }

    [GroupedOperatingSystem<OnLinux>]
    [GroupedOperatingSystem<OnWindows>]
    private sealed class GroupedOperatingSystemModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult("grouped OS done");
    }

    [GroupedOperatingSystem<OnLinux>]
    [GroupedNonPlatformCondition]
    private sealed class MixedGroupedOperatingSystemModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult("mixed grouped OS done");
    }

    [GroupedOperatingSystem<OnLinux>]
    [GroupedWorkerCondition]
    private sealed class MixedWorkerGroupedOperatingSystemModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult("mixed worker grouped OS done");
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    private sealed class GroupedOperatingSystemAttribute<TCondition>() : RunConditionAttribute(ConditionIntent.Run)
        where TCondition : IRunCondition, new()
    {
        public override Type? GroupKey => typeof(GroupedOperatingSystemAttribute<>);

        public override string ConditionNames => typeof(TCondition).Name;

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) =>
            new TCondition().EvaluateAsync(context, cancellationToken);
    }

    private sealed class GroupedNonPlatformConditionAttribute() : RunConditionAttribute(ConditionIntent.Run), IPlanningSafe
    {
        public override Type? GroupKey => typeof(GroupedOperatingSystemAttribute<>);

        public override string ConditionNames => nameof(GroupedNonPlatformConditionAttribute);

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class GroupedWorkerConditionAttribute() : RunConditionAttribute(ConditionIntent.Run)
    {
        public override Type? GroupKey => typeof(GroupedOperatingSystemAttribute<>);

        public override string ConditionNames => nameof(GroupedWorkerConditionAttribute);

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private class AnotherDistributedModule : Module<int>
    {
        protected internal override Task<int> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult(42);
    }

    private sealed class AlwaysRunDistributedModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module.WithAlwaysRun();

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult(42);
    }

    private sealed class ShortTimeoutAlwaysRunDistributedModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithAlwaysRun()
            .WithTimeout(TimeSpan.FromMilliseconds(100));

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult(42);
    }

    [ProducesArtifact("distributed-output", "missing-output.txt")]
    private class ArtifactLoggingModule : Module<SimpleResult>
    {
        protected internal override Task<SimpleResult> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult(new SimpleResult { Message = "done" });
    }

    [ConsumesArtifact(typeof(ArtifactLoggingModule), "distributed-output")]
    private class ArtifactDownloadModule : Module<SimpleResult>
    {
        protected internal override Task<SimpleResult> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult(new SimpleResult { Message = "done" });
    }

    [ModularPipelines.DependsOn<DistributedModule>]
    private class DependsOnDistributedModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            ModularPipelines.IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult<string>("dependent done");
    }

    /// <summary>
    /// Wraps an <see cref="IDistributedMasterCoordinator"/> so that <see cref="DequeueModuleAsync"/>
    /// returns null immediately by default. Tests can instead gate delegation until their
    /// simulated external worker has claimed its assignment.
    /// </summary>
    private class ResultTrackingCoordinator(
        IDistributedMasterCoordinator inner,
        bool dequeueAfterRelease = false,
        Func<CancellationToken, Task>? afterWorkerSnapshot = null) : IDistributedMasterCoordinator
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _resultWaits = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<SerializedModuleResult>> _publishedResults = new();
        private readonly TaskCompletionSource _assignmentDequeued =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _dequeueCount;

        public TaskCompletionSource ResultWaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentDictionary<ModuleId, CancellationToken> ResultWaitTokens { get; } = new();

        public TaskCompletionSource WorkerQueryStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CompletionSignaled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DequeueCount => Volatile.Read(ref _dequeueCount);

        private TaskCompletionSource WorkerQueryRelease { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseWorkerQuery() => WorkerQueryRelease.TrySetResult();

        public Task WaitForAssignmentDequeuedAsync() => _assignmentDequeued.Task;

        public Task EnqueueModuleAsync(ModuleAssignment assignment, CancellationToken cancellationToken)
            => inner.EnqueueModuleAsync(assignment, cancellationToken);

        public async Task<ModuleLease?> DequeueModuleAsync(
            WorkerId workerId,
            IReadOnlySet<Capability> workerCapabilities,
            CancellationToken cancellationToken)
        {
            if (!dequeueAfterRelease)
            {
                return null;
            }

            await WorkerQueryRelease.Task.WaitAsync(cancellationToken);
            var assignment = await inner.DequeueModuleAsync(workerId, workerCapabilities, cancellationToken);
            if (assignment is not null)
            {
                Interlocked.Increment(ref _dequeueCount);
                _assignmentDequeued.TrySetResult();
            }

            return assignment;
        }

        public async Task PublishResultAsync(
            SerializedModuleResult result,
            ModuleLease? lease,
            CancellationToken cancellationToken)
        {
            await inner.PublishResultAsync(result, lease, cancellationToken);
            _publishedResults.GetOrAdd(
                result.ModuleId,
                _ => new TaskCompletionSource<SerializedModuleResult>(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(result);
        }

        public Task<SerializedModuleResult> WaitForResultPublishedAsync(Type moduleType) =>
            _publishedResults.GetOrAdd(
                ModuleId.FromType(moduleType),
                _ => new TaskCompletionSource<SerializedModuleResult>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public Task<SerializedModuleResult> WaitForResultAsync(ModuleId moduleId, CancellationToken cancellationToken)
        {
            ResultWaitStarted.TrySetResult();
            ResultWaitTokens[moduleId] = cancellationToken;
            _resultWaits.GetOrAdd(
                moduleId,
                _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return inner.WaitForResultAsync(moduleId, cancellationToken);
        }

        public Task WaitForResultStartedAsync(Type moduleType) =>
            _resultWaits.GetOrAdd(
                ModuleId.FromType(moduleType),
                _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public Task RegisterWorkerAsync(WorkerRegistration registration, CancellationToken cancellationToken)
            => inner.RegisterWorkerAsync(registration, cancellationToken);

        public async Task<IReadOnlyList<WorkerRegistration>> GetRegisteredWorkersAsync(
            CancellationToken cancellationToken)
        {
            WorkerQueryStarted.TrySetResult();
            await WorkerQueryRelease.Task.WaitAsync(cancellationToken);
            var workers = await inner.GetRegisteredWorkersAsync(cancellationToken);
            if (afterWorkerSnapshot is not null)
            {
                await afterWorkerSnapshot(cancellationToken);
            }

            return workers;
        }

        public Task<IReadOnlyList<WorkerStatus>> GetWorkerStatusesAsync(
            CancellationToken cancellationToken) =>
            inner.GetWorkerStatusesAsync(cancellationToken);

        public async Task SignalCompletionAsync(CancellationToken cancellationToken)
        {
            await inner.SignalCompletionAsync(cancellationToken);
            CompletionSignaled.TrySetResult();
        }

        public Task BroadcastCancellationAsync(
            DistributedCancellationReason reason,
            CancellationToken cancellationToken)
            => inner.BroadcastCancellationAsync(reason, cancellationToken);

        public Task SendHeartbeatAsync(WorkerStatus status, CancellationToken cancellationToken)
            => inner.SendHeartbeatAsync(status, cancellationToken);

        public Task<DistributedCancellationReason> WaitForCancellationAsync(CancellationToken cancellationToken)
            => inner.WaitForCancellationAsync(cancellationToken);

        public Task<bool> WithdrawAssignmentAsync(ModuleId moduleId, CancellationToken cancellationToken)
            => inner.WithdrawAssignmentAsync(moduleId, cancellationToken);

        public Task<IReadOnlyList<ModuleLease>> GetActiveLeasesAsync(CancellationToken cancellationToken)
            => inner.GetActiveLeasesAsync(cancellationToken);

        public Task<IReadOnlyList<ModuleId>> RequeueExpiredLeasesAsync(CancellationToken cancellationToken)
            => inner.RequeueExpiredLeasesAsync(cancellationToken);
    }

    // --- Helpers ---

    private static ModuleResult<T> CreateSuccessResult<T>(
        T value,
        string moduleName,
        ModuleStatus status = ModuleStatus.Succeeded)
        where T : notnull
    {
        var now = DateTimeOffset.UtcNow;
        return new ModuleResult<T>.Success(value)
        {
            Name = moduleName,
            TypeName = moduleName,
            Duration = TimeSpan.FromMilliseconds(100),
            StartTime = now,
            EndTime = now.AddMilliseconds(100),
            Status = status,
        };
    }

    /// <summary>
    /// Creates a properly-typed failure result that can be serialized as ModuleResult&lt;T&gt;.
    /// </summary>
    private static IModuleResult CreateTypedFailureResult<TModule>(TModule module, Exception exception) where TModule : IModule
    {
        var moduleType = typeof(TModule);
        var ctx = new ModuleExecutionContext(module, moduleType);
        return ModuleResultFactory.CreateException(module.ResultType, exception, ctx);
    }

    /// <summary>
    /// Creates a mock IModuleScheduler that yields the given module states, then completes.
    /// </summary>
    private static Mock<IModuleScheduler> CreateMockScheduler(params ModuleState[] modulesToYield)
    {
        var scheduler = new Mock<IModuleScheduler>();
        var channel = Channel.CreateUnbounded<ModuleState>();

        foreach (var ms in modulesToYield)
        {
            channel.Writer.TryWrite(ms);
        }
        channel.Writer.Complete();

        scheduler.Setup(s => s.ReadyModules).Returns(channel.Reader);
        scheduler.Setup(s => s.RunSchedulerAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct =>
            {
                var tcs = new TaskCompletionSource();
                ct.Register(() => tcs.TrySetCanceled(ct));
                return tcs.Task;
            });
        scheduler.Setup(s => s.MarkModuleStarted(It.IsAny<Type>())).Returns(true);
        scheduler.Setup(s => s.CancelPendingModules()).Returns([]);

        return scheduler;
    }

    // Host shutdown is independent of the execution and test-deadline cancellation tokens.
    private static DistributedModuleExecutor CreateExecutor(
        Mock<IModuleScheduler> scheduler,
        Mock<IModuleRunner>? moduleRunner = null,
        IModuleResultRegistry? resultRegistry = null,
        IDistributedMasterCoordinator? coordinator = null,
        DistributedResultCollector? resultCollector = null,
        ArtifactLifecycleManager? artifactManager = null,
        DistributedOptions? distributedOptions = null,
        IInternalModuleLogger? moduleLogger = null,
        ILogger<DistributedModuleExecutor>? executorLogger = null,
        IAlwaysRunHandler? alwaysRunHandler = null,
        IModuleConditionHandler? conditionHandler = null,
        IModuleCacheResultRepository? cacheResultRepository = null,
        DistributedCacheHitTracker? cacheHitTracker = null,
        PipelineOptions? pipelineOptions = null,
        IParallelLimitProvider? parallelLimitProvider = null,
        IEnumerable<IModule>? registeredModules = null,
        IMetricsCollector? metricsCollector = null,
        IFileSystemProvider? fileSystemProvider = null,
        CancellationToken applicationStopping = default)
    {
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.ApplicationStopping).Returns(applicationStopping);

        var factory = new Mock<IModuleSchedulerFactory>();
        factory.Setup(f => f.Create()).Returns(scheduler.Object);

        var regEventExecutor = new Mock<IRegistrationEventExecutor>();
        regEventExecutor.Setup(r => r.InvokeRegistrationEventsAsync(It.IsAny<IEnumerable<IModule>>()))
            .Returns(Task.CompletedTask);

        coordinator ??= new InMemoryDistributedCoordinator();
        if (coordinator is IMocked<IDistributedMasterCoordinator> mockedCoordinator)
        {
            mockedCoordinator.Mock.SetReturnsDefault(Task.FromResult<IReadOnlyList<string>>([]));
            mockedCoordinator.Mock.SetReturnsDefault(Task.FromResult<IReadOnlyList<WorkerStatus>>([]));
        }

        var typeRegistry = new ModuleTypeRegistry();
        var serializer = new ModuleResultSerializer(typeRegistry);
        resultRegistry ??= new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(
            coordinator,
            typeRegistry,
            resultRegistry,
            conditionHandler: conditionHandler);
        resultCollector ??= new DistributedResultCollector(coordinator, serializer);
        moduleRunner ??= new Mock<IModuleRunner>();
        alwaysRunHandler ??= Mock.Of<IAlwaysRunHandler>();

        return new DistributedModuleExecutor(
            lifetime.Object,
            factory.Object,
            moduleRunner.Object,
            alwaysRunHandler,
            regEventExecutor.Object,
            coordinator,
            coordinator,
            publisher,
            resultCollector,
            typeRegistry,
            serializer,
            resultRegistry,
            NewResultRegistrar(resultRegistry),
            NewDependencyRegistry(),
            NewMetadataRegistry(),
            Microsoft.Extensions.Options.Options.Create(distributedOptions ?? new DistributedOptions()),
            parallelLimitProvider ?? NewParallelLimitProvider(),
            NewModuleLoggerScopeFactory(moduleLogger, fileSystemProvider),
            artifactManager,
            executorLogger ?? NullLogger<DistributedModuleExecutor>.Instance,
            cacheResultRepository,
            Microsoft.Extensions.Options.Options.Create(pipelineOptions ?? new PipelineOptions()),
            cacheHitTracker,
            registeredModules,
            metricsCollector: metricsCollector);
    }

    private static IServiceScopeFactory NewModuleLoggerScopeFactory(
        IInternalModuleLogger? moduleLogger = null,
        IFileSystemProvider? fileSystemProvider = null)
    {
        moduleLogger ??= Mock.Of<IInternalModuleLogger>();
        var loggerProvider = new Mock<IInternalModuleLoggerAccessor>();
        loggerProvider.Setup(provider => provider.GetLogger(It.IsAny<Type>())).Returns(moduleLogger);
        var services = new ServiceCollection();
        services.AddScoped(_ => loggerProvider.Object);
        services.AddScoped(_ => Mock.Of<IPipelineContext>());
        services.AddSingleton(fileSystemProvider ?? SystemFileSystemProvider.Instance);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CoordinatorPathsRetainRegisteredProvider(bool fromCache, CancellationToken cancellationToken)
    {
        var provider = Mock.Of<IFileSystemProvider>();
        var module = new CachedPathModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, module.GetType()));
        var types = new ModuleTypeRegistry();
        types.Register(module.GetType());
        var serializer = new ModuleResultSerializer(types);
        var serialized = serializer.Serialize(
            CreateSuccessResult(new PathResult(new FilePath("result.txt"), new FolderPath("result")), module.GetType().Name),
            ModuleId.FromType(module.GetType()),
            WorkerId.FromInstanceIndex(1));
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(x => x.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(serialized);
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(x => x.GetResultAsync(
                It.IsAny<Module<PathResult>>(), It.IsAny<IPipelineContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Yield();
                return (ModuleResult<PathResult>) serializer.Deserialize(serialized)!;
            });
        var executor = CreateExecutor(
            scheduler,
            coordinator: coordinator.Object,
            resultCollector: new DistributedResultCollector(coordinator.Object, serializer),
            cacheResultRepository: fromCache ? cache.Object : null,
            fileSystemProvider: provider,
            applicationStopping: CancellationToken.None);

        await executor.ExecuteAsync([module], new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(new ModuleResultRegistry()), cancellationToken);

        var result = await module.AsInternal().ResultTask;
        await Assert.That(result.Status).IsEqualTo(fromCache ? ModuleStatus.RestoredFromCache : ModuleStatus.Succeeded);
        var paths = (PathResult) result.ValueOrDefault!;
        await Assert.That(paths.File.Provider).IsSameReferenceAs(provider);
        await Assert.That(paths.Folder.Provider).IsSameReferenceAs(provider);
        await Assert.That(AmbientModuleOutputContext.Current).IsNull();
    }

    [Test]
    public async Task Rejected_Cache_Hit_Uses_Accepted_Result_Without_Recording_A_Hit()
    {
        var module = new CachedDistributedModule();
        var state = new ModuleState(module, module.GetType());
        var scheduler = CreateMockScheduler(state);
        var accepted = CreateTypedFailureResult(module, new InvalidOperationException("Accepted failure"));
        var cached = CreateSuccessResult(new SimpleResult { Message = "rejected" }, module.GetType().Name);
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(x => x.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(), It.IsAny<IPipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cached);
        var registry = new ModuleResultRegistry();
        var tracker = new DistributedCacheHitTracker();
        IModuleResult? rejected = null;
        var context = new Mock<IExecutionBackendContext>();
        context.Setup(x => x.TryApplyResult(module, It.IsAny<IModuleResult>()))
            .Returns<IModule, IModuleResult>((_, candidate) =>
            {
                rejected = candidate;
                ModuleCompletionSourceApplicator.TryApply(module, accepted);
                registry.RegisterResult(module.GetType(), accepted);
                return false;
            });
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        var executor = CreateExecutor(scheduler, resultRegistry: registry, coordinator: coordinator.Object,
            cacheResultRepository: cache.Object, cacheHitTracker: tracker);

        await executor.ExecuteAsync([module], new Dictionary<Type, TimeSpan>(), context.Object, CancellationToken.None);

        await Assert.That(state.Result).IsSameReferenceAs(accepted);
        await Assert.That(registry.GetResult(module.GetType())).IsSameReferenceAs(accepted);
        await Assert.That(tracker.Contains(state.Result!)).IsFalse();
        await Assert.That(tracker.Contains(rejected!)).IsFalse();
        scheduler.Verify(x => x.MarkModuleCompleted(module.GetType(), false, accepted.ExceptionOrDefault, accepted.Status), Times.Once());
        coordinator.Verify(x => x.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Collection_Uses_Coordinator_Result_Over_Local_Attempt_Unless_Collection_Fails(
        bool collectionThrows,
        bool acceptedFailure)
    {
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, module.GetType()));
        var registry = new ModuleResultRegistry();
        var context = new ExecutionBackendContext(registry);
        var accepted = acceptedFailure
            ? CreateTypedFailureResult(module, new InvalidOperationException("Accepted failure"))
            : CreateSuccessResult(new SimpleResult { Message = "accepted" }, module.GetType().Name);
        var candidate = acceptedFailure
            ? CreateSuccessResult(new SimpleResult { Message = "rejected" }, module.GetType().Name)
            : CreateTypedFailureResult(module, new InvalidOperationException("Rejected failure"));
        var types = new ModuleTypeRegistry();
        types.Register(module.GetType());
        var serializer = new ModuleResultSerializer(types);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(x => x.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .Returns<ModuleId, CancellationToken>((_, _) =>
            {
                context.TryApplyResult(module, accepted);
                return collectionThrows
                    ? Task.FromException<SerializedModuleResult>(new InvalidOperationException("Collection failed"))
                    : Task.FromResult(serializer.Serialize(candidate, ModuleId.FromType(module.GetType()), WorkerId.FromInstanceIndex(1)));
            });
        var executor = CreateExecutor(scheduler, resultRegistry: registry, coordinator: coordinator.Object,
            resultCollector: new DistributedResultCollector(coordinator.Object, serializer));

        await executor.ExecuteAsync([module]);

        var expected = collectionThrows ? accepted : candidate;
        await Assert.That(registry.GetResult(module.GetType())!.Status).IsEqualTo(expected.Status);
        await Assert.That((await module.AsInternal().ResultTask).Status).IsEqualTo(expected.Status);
        scheduler.Verify(x => x.MarkModuleCompleted(module.GetType(), expected.ExceptionOrDefault == null,
            It.IsAny<Exception?>(), It.IsAny<ModuleStatus?>()), Times.Once());
        if (collectionThrows)
        {
            coordinator.Verify(x => x.PublishResultAsync(
                It.Is<SerializedModuleResult>(result => serializer.Deserialize(result)!.Status == accepted.Status),
                It.IsAny<ModuleLease?>(),
                It.IsAny<CancellationToken>()), Times.Once());
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Master_Cache_Hit_Completes_Module_Without_Dispatch(bool hasStoredId)
    {
        var module = new CachedDistributedModule();
        var moduleState = new ModuleState(module, typeof(CachedDistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var cachedResult = CreateSuccessResult(
            new SimpleResult { Message = "cached" },
            nameof(CachedDistributedModule)) with
        {
            ModuleId = hasStoredId ? new ModuleId("stale-cache-id") : default,
        };
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(c => c.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(cachedResult);
        var resultRegistry = new ModuleResultRegistry();
        var cacheHitTracker = new DistributedCacheHitTracker();
        var executionContext = new Mock<IExecutionBackendContext>();
        executionContext.Setup(context => context.TryApplyResult(
                module,
                It.IsAny<IModuleResult>()))
            .Returns<IModule, IModuleResult>((target, result) =>
            {
                resultRegistry.RegisterResult(target.GetType(), result);
                return ModuleCompletionSourceApplicator.TryApply(target, result);
            });
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            cacheResultRepository: cache.Object,
            cacheHitTracker: cacheHitTracker);

        await executor.ExecuteAsync([module], new Dictionary<Type, TimeSpan>(), executionContext.Object, CancellationToken.None);

        var result = await ((IInternalModule) module).ResultTask;
        await Assert.That(result.ModuleId).IsEqualTo(ModuleId.FromType(typeof(CachedDistributedModule)));
        await Assert.That(cachedResult.ModuleId).IsEqualTo(hasStoredId ? new ModuleId("stale-cache-id") : default);
        await Assert.That(result.StartTime).IsEqualTo(cachedResult.StartTime);
        await Assert.That(result.EndTime).IsEqualTo(cachedResult.EndTime);
        await Assert.That(result.Status).IsEqualTo(ModuleStatus.RestoredFromCache);
        await Assert.That(result.ValueOrDefault).IsSameReferenceAs(cachedResult.ValueOrDefault);
        await Assert.That(moduleState.Result).IsSameReferenceAs(result);
        await Assert.That(resultRegistry.GetResult(typeof(CachedDistributedModule)))
            .IsSameReferenceAs(result);
        await Assert.That(cacheHitTracker.Contains(result)).IsTrue();
        executionContext.Verify(context => context.TryApplyResult(module, result), Times.Once());
        coordinator.Verify(c => c.EnqueueModuleAsync(
            It.IsAny<ModuleAssignment>(),
            It.IsAny<CancellationToken>()), Times.Never());
        coordinator.Verify(c => c.WaitForResultAsync(
            It.IsAny<ModuleId>(),
            It.IsAny<CancellationToken>()), Times.Never());
        scheduler.Verify(c => c.MarkModuleStarted(typeof(CachedDistributedModule)), Times.Never());
        scheduler.Verify(c => c.MarkModuleCompleted(
            typeof(CachedDistributedModule),
            true,
            null,
            ModuleStatus.RestoredFromCache), Times.Once());
    }

    [Test]
    [Timeout(10_000)]
    public async Task Worker_Claims_Dependent_Of_Master_Cache_Hit(CancellationToken testCancellation)
    {
        var cached = new CachedDistributedModule();
        var dependent = new CachedDependentModule();
        var ready = Channel.CreateUnbounded<ModuleState>();
        ready.Writer.TryWrite(new ModuleState(cached, cached.GetType()));
        var scheduler = CreateMockScheduler();
        scheduler.Setup(instance => instance.ReadyModules).Returns(ready.Reader);
        scheduler.Setup(instance => instance.MarkModuleCompleted(
                cached.GetType(), true, null, ModuleStatus.RestoredFromCache))
            .Callback(() =>
            {
                ready.Writer.TryWrite(new ModuleState(dependent, dependent.GetType()));
                ready.Writer.Complete();
            });
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(instance => instance.GetResultAsync(cached, It.IsAny<IPipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSuccessResult(new SimpleResult { Message = "cached value" }, nameof(CachedDistributedModule)));
        var coordinator = new InMemoryDistributedCoordinator();
        var tracking = new ResultTrackingCoordinator(coordinator);
        var executor = CreateExecutor(scheduler, coordinator: tracking, cacheResultRepository: cache.Object, applicationStopping: CancellationToken.None);
        var types = new ModuleTypeRegistry();
        types.Register(cached.GetType());
        types.Register(dependent.GetType());
        var serializer = new ModuleResultSerializer(types);
        var execution = executor.ExecuteAsync([cached, dependent]);
        try
        {
            await tracking.WaitForResultStartedAsync(dependent.GetType()).WaitAsync(testCancellation);
            var lease = await coordinator.DequeueModuleAsync(DistributedTestData.Worker, new HashSet<Capability>(), testCancellation);
            await Assert.That(lease).IsNotNull();
            await Assert.That(lease!.Assignment.ModuleId).IsEqualTo(ModuleId.FromType(dependent.GetType()));
            await Assert.That(lease.Assignment.DependencyResultReferences.Single().IsAvailable).IsTrue();

            // A worker has its own module instances and cannot use the master's local completion.
            var workerCached = new CachedDistributedModule();
            var workerRegistry = new ModuleResultRegistry();
            await DependencyResultApplicator.FetchAndApplyAsync(
                lease.Assignment.DependencyResultReferences,
                new DependencyResultCache(coordinator, testCancellation),
                DependencyResultApplicator.BuildModuleLookup([workerCached, new CachedDependentModule()]),
                serializer,
                workerRegistry,
                NullLogger.Instance,
                cancellationToken: testCancellation).WaitAsync(testCancellation);
            var restored = await ((IInternalModule) workerCached).ResultTask.WaitAsync(testCancellation);
            await Assert.That(restored.Status).IsEqualTo(ModuleStatus.RestoredFromCache);
            await Assert.That(((SimpleResult) restored.ValueOrDefault!).Message).IsEqualTo("cached value");
            var result = CreateSuccessResult("dependent completed", nameof(CachedDependentModule));
            await coordinator.PublishResultAsync(serializer.Serialize(result, lease.Assignment.ModuleId, lease.WorkerId), lease, testCancellation);
            await execution.WaitAsync(testCancellation);
        }
        finally
        {
            // Unblock collection even if fetching the dependency times out on a broken implementation.
            await coordinator.PublishResultAsync(serializer.Serialize(
                CreateSuccessResult("cleanup", nameof(CachedDependentModule)), ModuleId.FromType(dependent.GetType()), DistributedTestData.Worker),
                lease: null, CancellationToken.None);
            await execution.WaitAsync(TestHostSettings.DefaultTestTimeout, CancellationToken.None);
        }
    }

    [Test]
    public async Task Cache_Hit_State_Application_Failure_Does_Not_Fall_Back_To_Dispatch()
    {
        var module = new CachedDistributedModule();
        var moduleState = new ModuleState(module, typeof(CachedDistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var stateException = new InvalidOperationException("Scheduler state rejected the completion.");
        scheduler.Setup(c => c.MarkModuleCompleted(
                typeof(CachedDistributedModule),
                true,
                null,
                ModuleStatus.RestoredFromCache))
            .Throws(stateException);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var cachedResult = CreateSuccessResult(
            new SimpleResult { Message = "cached" },
            nameof(CachedDistributedModule));
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(c => c.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(cachedResult);
        var executor = CreateExecutor(
            scheduler,
            coordinator: coordinator.Object,
            cacheResultRepository: cache.Object);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync([module]));

        await Assert.That(exception).IsSameReferenceAs(stateException);
        coordinator.Verify(c => c.EnqueueModuleAsync(
            It.IsAny<ModuleAssignment>(),
            It.IsAny<CancellationToken>()), Times.Never());
    }

    [Test]
    public async Task Cache_Hit_Tracking_Is_Isolated_By_Result_Instance()
    {
        var cacheHitTracker = new DistributedCacheHitTracker();
        var previousResult = CreateSuccessResult(
            new SimpleResult { Message = "previous" },
            nameof(CachedDistributedModule));
        var currentResult = CreateSuccessResult(
            new SimpleResult { Message = "current" },
            nameof(CachedDistributedModule));

        cacheHitTracker.Record(previousResult);

        await Assert.That(cacheHitTracker.Contains(previousResult)).IsTrue();
        await Assert.That(cacheHitTracker.Contains(currentResult)).IsFalse();
    }

    [Test]
    // Cover the 5-second overlap, 30-second completion, and 30-second cleanup budgets.
    [Timeout(70_000)]
    // Exercise the ordering repeatedly under the same parallel CI load as #5101.
    [Repeat(49)]
    public async Task Cache_Lookups_For_Ready_Modules_Run_Concurrently(
        CancellationToken cancellationToken)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var progress = new ConcurrentQueue<string>();
        void Record(string stage) => progress.Enqueue($"{elapsed.Elapsed.TotalMilliseconds:F1} ms: {stage}");
        using var overlapDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Record("fixture setup");
        var first = new CachedDistributedModule();
        var second = new AnotherCachedDistributedModule();
        var scheduler = CreateMockScheduler(
            new ModuleState(first, typeof(CachedDistributedModule)),
            new ModuleState(second, typeof(AnotherCachedDistributedModule)));
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Setup(instance => instance.MarkModuleCompleted(
                It.IsAny<Type>(), It.IsAny<bool>(), It.IsAny<Exception?>(), It.IsAny<ModuleStatus?>()))
            .Callback<Type, bool, Exception?, ModuleStatus?>((type, _, _, _) => Record($"completed {type.Name}"));
        scheduler.Setup(instance => instance.RunSchedulerAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token =>
            {
                var completion = new TaskCompletionSource();
                token.Register(() =>
                {
                    Record("scheduler cancellation");
                    completion.TrySetCanceled(token);
                });
                return completion.Task;
            });
        // Both lookups must start before release. Resume the held lookup inline so this
        // ordering assertion does not also depend on a thread-pool slot under CI load.
        var releaseFirst = new TaskCompletionSource();
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(repository => repository.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(),
                It.IsAny<CancellationToken>()))
            .Returns<Module<SimpleResult>, IPipelineContext, CancellationToken>(
                async (module, _, token) =>
                {
                    if (ReferenceEquals(module, first))
                    {
                        Record("first lookup started");
                        firstStarted.TrySetResult();
                        await releaseFirst.Task.WaitAsync(token);
                        Record("first lookup released");
                    }
                    else
                    {
                        Record("second lookup started");
                        secondStarted.TrySetResult();
                    }

                    return CreateSuccessResult(
                        new SimpleResult { Message = "cached" },
                        module.GetType().Name);
                });
        var executor = CreateExecutor(
            scheduler,
            cacheResultRepository: cache.Object,
            applicationStopping: cancellationToken);

        Record("execute called");
        overlapDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        var execution = executor.ExecuteAsync([first, second]);
        Record("execute returned task");
        Exception? failure = null;
        try
        {
            await firstStarted.Task.WaitAsync(overlapDeadline.Token);
            Record("first start observed");
            await secondStarted.Task.WaitAsync(overlapDeadline.Token);
            Record("second start observed");
            await Assert.That(execution.IsCompleted).IsFalse();
            releaseFirst.TrySetResult();
            Record("release signaled");
            // The overlap assertion keeps its five-second deadline. Normal completion also
            // drains the worker and scheduler via CancelAsync, which queues thread-pool work.
            // Give that separate shutdown phase the standard test budget under parallel CI load.
            await execution.WaitAsync(TestHostSettings.DefaultTestTimeout, cancellationToken);
            Record("execution completed");

            scheduler.Verify(instance => instance.MarkModuleCompleted(
                It.IsAny<Type>(),
                true,
                null,
                ModuleStatus.RestoredFromCache), Times.Exactly(2));
        }
        catch (Exception exception)
        {
            Record($"execution {execution.Status}; thread-pool threads {ThreadPool.ThreadCount}; pending work {ThreadPool.PendingWorkItemCount}");
            failure = exception;
        }
        finally
        {
            releaseFirst.TrySetResult();
            try
            {
                // Observe completion even when the test's timeout token has already fired.
                await execution.WaitAsync(TestHostSettings.DefaultTestTimeout, CancellationToken.None);
                Record("cleanup completed");
            }
            catch (Exception cleanupException)
            {
                Record($"cleanup failed: {cleanupException}");
                failure ??= cleanupException;
            }
        }

        if (failure is not null)
        {
            throw new InvalidOperationException(
                $"Cache lookup concurrency failed. Progress:{Environment.NewLine}{string.Join(Environment.NewLine, progress)}",
                failure);
        }
    }

    [Test]
    public async Task Cached_Result_Survives_Artifact_Upload_Failure()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"distributed-cached-artifact-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        await File.WriteAllTextAsync(Path.Combine(workingDirectory, "cached-output.txt"), "cached output");
        var module = new CachedArtifactModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(CachedArtifactModule)));
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(instance => instance.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var store = new Mock<IDistributedArtifactStore>();
        store.Setup(instance => instance.UploadAsync(
                It.IsAny<ArtifactDescriptor>(),
                It.IsAny<Stream>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("upload failed"));
        var artifactManager = new ArtifactLifecycleManager(
            store.Object,
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions()),
            NullLogger<ArtifactLifecycleManager>.Instance,
            workingDirectory);
        var cachedResult = CreateSuccessResult(
            new SimpleResult { Message = "cached" },
            nameof(CachedArtifactModule));
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(repository => repository.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(cachedResult);
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            artifactManager: artifactManager,
            cacheResultRepository: cache.Object);

        try
        {
            await executor.ExecuteAsync([module]);

            await Assert.That(resultRegistry.GetResult(typeof(CachedArtifactModule))?.Status)
                .IsEqualTo(ModuleStatus.RestoredFromCache);
            coordinator.Verify(instance => instance.EnqueueModuleAsync(
                It.IsAny<ModuleAssignment>(),
                It.IsAny<CancellationToken>()), Times.Never());
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    // =================================================================
    // Result Registration Tests
    // =================================================================

    [Test]
    public async Task Distributed_Module_Success_Registers_Result_In_Registry()
    {
        // Arrange
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);

        var executor = CreateExecutor(scheduler,
            resultRegistry: resultRegistry,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        // Simulate worker publishing a result
        var successResult = CreateSuccessResult(new SimpleResult { Message = "done" }, "DistributedModule");
        var serialized = serializer.Serialize(
            successResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        // Act
        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        // Assert
        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.Status).IsEqualTo(ModuleStatus.Succeeded);
        await Assert.That(registeredResult.Name).IsEqualTo("DistributedModule");
    }

    [Test]
    public async Task Distributed_Module_Failure_Registers_Failure_Result_In_Registry()
    {
        // Arrange
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);

        var executor = CreateExecutor(scheduler,
            resultRegistry: resultRegistry,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        // Create a properly typed failure result.
        var failureResult = CreateTypedFailureResult(module, new InvalidOperationException("Worker error"));
        var serialized = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        // Act
        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        // Assert
        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsNotNull();
    }

    [Test]
    public async Task History_Restored_Module_Is_Precompleted_Before_Distribution()
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler();
        scheduler.Setup(instance => instance.GetModuleState(typeof(DistributedModule)))
            .Returns(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var historyResult = CreateSuccessResult(
            new SimpleResult { Message = "history" },
            "DistributedModule",
            ModuleStatus.RestoredFromHistory);
        resultRegistry.RegisterResult(typeof(DistributedModule), historyResult);

        var executor = CreateExecutor(scheduler, resultRegistry: resultRegistry);

        await executor.ExecuteAsync([module]);

        await Assert.That(moduleState.Result).IsSameReferenceAs(historyResult);
        scheduler.Verify(instance => instance.MarkModuleCompleted(
            typeof(DistributedModule),
            true,
            null,
            ModuleStatus.RestoredFromHistory), Times.Once());
    }

    [Test]
    public async Task Caller_Cancellation_Interrupts_Precompleted_Result_Publication()
    {
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler();
        var registry = new ModuleResultRegistry();
        registry.RegisterResult(module.GetType(), CreateSuccessResult(
            new SimpleResult { Message = "history" }, module.GetType().Name, ModuleStatus.RestoredFromHistory));
        using var cancellation = new CancellationTokenSource();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(x => x.PublishResultAsync(It.IsAny<SerializedModuleResult>(), It.IsAny<ModuleLease?>(), It.IsAny<CancellationToken>()))
            .Returns<SerializedModuleResult, ModuleLease?, CancellationToken>((_, _, token) =>
            {
                publishing.TrySetResult();
                return releasePublication.Task.WaitAsync(token);
            });
        var executor = CreateExecutor(scheduler, resultRegistry: registry, coordinator: coordinator.Object);
        var execution = executor.ExecuteAsync([module], new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(registry), cancellation.Token);
        try
        {
            await publishing.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
            await cancellation.CancelAsync();
            await Assert.That(async () => await execution.WaitAsync(TestHostSettings.DefaultTestTimeout))
                .Throws<OperationCanceledException>();
        }
        finally
        {
            releasePublication.TrySetResult();
            try
            {
                await execution.WaitAsync(TestHostSettings.DefaultTestTimeout);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Test]
    public async Task History_Restored_Result_Is_Published_Before_Dependent_Assignment()
    {
        var dependency = new DistributedModule();
        var dependent = new DependsOnDistributedModule();
        var dependentState = new ModuleState(dependent, typeof(DependsOnDistributedModule));
        var scheduler = CreateMockScheduler(dependentState);
        var resultRegistry = new ModuleResultRegistry();
        var historyResult = CreateSuccessResult(
            new SimpleResult { Message = "history" },
            nameof(DistributedModule),
            ModuleStatus.RestoredFromHistory);
        resultRegistry.RegisterResult(typeof(DistributedModule), historyResult);

        var responseTypeRegistry = new ModuleTypeRegistry();
        responseTypeRegistry.Register(typeof(DependsOnDistributedModule));
        var responseSerializer = new ModuleResultSerializer(responseTypeRegistry);
        var dependentResult = CreateSuccessResult("dependent done", nameof(DependsOnDistributedModule));
        var serializedDependentResult = responseSerializer.Serialize(
            dependentResult,
            ModuleId.FromType(typeof(DependsOnDistributedModule)),

            workerId: WorkerId.FromInstanceIndex(1));

        var calls = new ConcurrentQueue<string>();
        ModuleAssignment? publishedAssignment = null;
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(),
                It.IsAny<ModuleLease?>(),
                It.IsAny<CancellationToken>()))
            .Callback<SerializedModuleResult, ModuleLease?, CancellationToken>((result, _, _) =>
                calls.Enqueue($"result:{result.ModuleId}"))
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.EnqueueModuleAsync(
                It.IsAny<ModuleAssignment>(),
                It.IsAny<CancellationToken>()))
            .Callback<ModuleAssignment, CancellationToken>((assignment, _) =>
            {
                publishedAssignment = assignment;
                calls.Enqueue($"assignment:{assignment.ModuleId}");
            })
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(instance => instance.WaitForResultAsync(
                ModuleId.FromType(typeof(DependsOnDistributedModule)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(serializedDependentResult);
        coordinator.Setup(instance => instance.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object);

        await executor.ExecuteAsync([dependency, dependent]);

        var recordedCalls = calls.ToArray();
        await Assert.That(recordedCalls[0])
            .IsEqualTo($"result:{ModuleId.FromType(typeof(DistributedModule))}");
        await Assert.That(recordedCalls[1])
            .IsEqualTo($"assignment:{ModuleId.FromType(typeof(DependsOnDistributedModule))}");
        await Assert.That(publishedAssignment).IsNotNull();
        await Assert.That(publishedAssignment!.DependencyResultReferences!.Single().IsAvailable)
            .IsTrue();
    }

    [Test]
    public async Task History_Result_Publish_Failure_Stops_Dispatch_And_Broadcasts_Cancellation()
    {
        var firstModule = new DistributedModule();
        var secondModule = new AnotherDistributedModule();
        var scheduler = CreateMockScheduler();
        var resultRegistry = new ModuleResultRegistry();
        resultRegistry.RegisterResult(
            typeof(DistributedModule),
            CreateSuccessResult(
                new SimpleResult { Message = "history" },
                nameof(DistributedModule),
                ModuleStatus.RestoredFromHistory));
        resultRegistry.RegisterResult(
            typeof(AnotherDistributedModule),
            CreateSuccessResult(
                42,
                nameof(AnotherDistributedModule),
                ModuleStatus.RestoredFromHistory));

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(),
                It.IsAny<ModuleLease?>(),
                It.IsAny<CancellationToken>()))
            .Returns<SerializedModuleResult, ModuleLease?, CancellationToken>((result, _, _) =>
                result.ModuleId == ModuleId.FromType(typeof(DistributedModule))
                    ? Task.FromException(new InvalidOperationException("Transient publish failure"))
                    : Task.CompletedTask);
        coordinator.Setup(instance => instance.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object);

        var exception = await Assert.That(async () => await executor.ExecuteAsync([firstModule, secondModule]))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).IsEqualTo("Transient publish failure");
        coordinator.Verify(instance => instance.PublishResultAsync(
                It.Is<SerializedModuleResult>(result =>
                result.ModuleId == ModuleId.FromType(typeof(AnotherDistributedModule))),
            It.IsAny<ModuleLease?>(),
            It.IsAny<CancellationToken>()), Times.Never());
        coordinator.Verify(
            instance => instance.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None),
            Times.Once());
    }

    [Test]
    public async Task Canceled_Distributed_Module_Registers_Failure_Result()
    {
        // Arrange: coordinator throws OperationCanceledException on WaitForResult
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("Canceled by test"));
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);

        var executor = CreateExecutor(scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            resultCollector: resultCollector);

        // Act
        await executor.ExecuteAsync([module]);

        // Assert - cancellation should register a failure result
        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsNotNull();
    }

    [Test]
    public async Task Collection_Exception_Registers_Failure_Result_And_Cancels_Pipeline()
    {
        // Arrange: coordinator throws a non-cancellation exception
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Deserialization failed"));
        coordinator.Setup(c => c.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(),
                It.IsAny<ModuleLease?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);

        var executor = CreateExecutor(scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            resultCollector: resultCollector);

        // Act
        await executor.ExecuteAsync([module]);

        // Assert
        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsNotNull();
        coordinator.Verify(c => c.PublishResultAsync(
                It.Is<SerializedModuleResult>(result =>
                result.ModuleId == ModuleId.FromType(typeof(DistributedModule))),
            It.IsAny<ModuleLease?>(),
            It.Is<CancellationToken>(token => token.CanBeCanceled)), Times.Once());
    }

    [Test]
    [Timeout(5_000)]
    public async Task Failure_Result_Publish_Failure_Still_Cancels_Pipeline(
        CancellationToken testCancellation)
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.EnqueueModuleAsync(
                It.IsAny<ModuleAssignment>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.WaitForResultAsync(
                It.IsAny<ModuleId>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Result collection failed"));
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(),
                It.IsAny<ModuleLease?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Broker unavailable"));
        coordinator.Setup(instance => instance.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None))
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.SignalCompletionAsync(CancellationToken.None))
            .Returns(Task.CompletedTask);

        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            resultCollector: resultCollector,
            applicationStopping: CancellationToken.None);

        await Assert.That(async () => await executor.ExecuteAsync([module])
            .WaitAsync(TimeSpan.FromSeconds(3), testCancellation)).Throws<InvalidOperationException>();

        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule)))
            .IsNotNull();
        coordinator.Verify(
            instance => instance.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None),
            Times.Once());
        coordinator.Verify(
            instance => instance.SignalCompletionAsync(CancellationToken.None),
            Times.Once());
    }

    [Test]
    [Timeout(30_000)]
    public async Task Missing_Result_Times_Out_And_Completes_Pipeline(CancellationToken testCancellation)
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var inner = new InMemoryDistributedCoordinator(
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions { WorkerTimeout = TimeSpan.FromMinutes(1) }));
        var coordinator = new ResultTrackingCoordinator(inner);
        var options = new DistributedOptions
        {
            ModuleResultTimeout = TimeSpan.FromSeconds(1),
            WorkerHeartbeatInterval = TimeSpan.FromMilliseconds(50),
            WorkerTimeout = TimeSpan.FromMinutes(1),
        };
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator,
            distributedOptions: options,
            pipelineOptions: new PipelineOptions { DefaultModuleTimeout = Timeout.InfiniteTimeSpan },
            applicationStopping: CancellationToken.None);

        var execution = executor.ExecuteAsync(
            [module],
            new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(resultRegistry),
            testCancellation);
        await coordinator.WaitForResultStartedAsync(typeof(DistributedModule)).WaitAsync(testCancellation);

        // Unclaimed work waits for capacity rather than timing out.
        await Task.Delay(1500, testCancellation);
        await Assert.That(execution.IsCompleted).IsFalse();

        // A worker claims the module and then stalls.
        await inner.DequeueModuleAsync(DistributedTestData.Worker, new HashSet<Capability>(), testCancellation);
        await execution.WaitAsync(testCancellation);

        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsTypeOf<TimeoutException>();
        await Assert.That(registeredResult.Status).IsEqualTo(ModuleStatus.TimedOut);
        await Assert.That(coordinator.ResultWaitTokens[ModuleId.FromType(typeof(DistributedModule))].IsCancellationRequested).IsTrue();
        scheduler.Verify(
            instance => instance.MarkModuleCompleted(typeof(DistributedModule), false, null, ModuleStatus.TimedOut),
            Times.Once());
    }

    [Test]
    [Timeout(10_000)]
    public async Task Master_Backstop_Allows_Every_Module_Attempt_Plus_Result_Timeout(CancellationToken testCancellation)
    {
        var module = new ShortTimeoutDistributedModule();
        var moduleState = new ModuleState(module, typeof(ShortTimeoutDistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var inner = new InMemoryDistributedCoordinator(
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions { WorkerTimeout = TimeSpan.FromMinutes(1) }));
        var coordinator = new ResultTrackingCoordinator(inner);
        var options = new DistributedOptions
        {
            ModuleResultTimeout = TimeSpan.FromMilliseconds(500),
            WorkerHeartbeatInterval = TimeSpan.FromMilliseconds(50),
            WorkerTimeout = TimeSpan.FromMinutes(1),
        };
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator,
            distributedOptions: options,
            pipelineOptions: new PipelineOptions { DefaultRetryCount = 2 },
            applicationStopping: CancellationToken.None);

        var execution = executor.ExecuteAsync([module]);
        await coordinator.WaitForResultStartedAsync(typeof(ShortTimeoutDistributedModule)).WaitAsync(testCancellation);
        await inner.DequeueModuleAsync(DistributedTestData.Worker, new HashSet<Capability>(), testCancellation);
        var claimedAt = System.Diagnostics.Stopwatch.StartNew();
        await execution.WaitAsync(testCancellation);

        // Three 50 ms attempts plus the 500 ms result timeout, measured from the claim.
        await Assert.That(claimedAt.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(600));
        var registeredResult = resultRegistry.GetResult(typeof(ShortTimeoutDistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsTypeOf<TimeoutException>();
        // The master's failure result is final and releases the stalled worker's lease.
        await Assert.That(await inner.GetActiveLeasesAsync(testCancellation)).IsEmpty();
        var published = await inner.WaitForResultAsync(
            ModuleId.FromType(typeof(ShortTimeoutDistributedModule)),
            testCancellation);
        await Assert.That(published.WorkerId).IsEqualTo(WorkerId.FromInstanceIndex(0));
    }

    [Test]
    [Timeout(30_000)]
    public async Task Lost_Worker_Fails_Module_No_Live_Worker_Can_Claim(CancellationToken testCancellation)
    {
        var fixture = await LostWorkerFixture.StartAsync(testCancellation, withSurvivor: false);
        await fixture.Execution.WaitAsync(testCancellation);

        var registeredResult = fixture.ResultRegistry.GetResult(typeof(GpuOnlyModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
        await Assert.That(registeredResult.Status).IsEqualTo(ModuleStatus.Failed);
        fixture.Scheduler.Verify(
            instance => instance.MarkModuleCompleted(typeof(GpuOnlyModule), false, null, ModuleStatus.Failed),
            Times.Once());
    }

    [Test]
    [Timeout(30_000)]
    public async Task Lost_Worker_Module_Fails_When_Remaining_Capable_Worker_Disappears_Without_Claiming(
        CancellationToken testCancellation)
    {
        var fixture = await LostWorkerFixture.StartAsync(testCancellation);

        // The frozen coordinator clock keeps the surviving worker live, so the requeued module waits.
        await Task.Delay(1000, testCancellation);
        await Assert.That(fixture.Execution.IsCompleted).IsFalse();

        // The surviving worker stops heartbeating without claiming the module.
        fixture.Clock.Advance(fixture.Options.WorkerTimeout + TimeSpan.FromMilliseconds(1));
        await fixture.Execution.WaitAsync(testCancellation);

        var registeredResult = fixture.ResultRegistry.GetResult(typeof(GpuOnlyModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
        await Assert.That(registeredResult.Status).IsEqualTo(ModuleStatus.Failed);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Lost_Worker_Module_Waits_For_Another_Live_Capable_Worker(CancellationToken testCancellation)
    {
        var fixture = await LostWorkerFixture.StartAsync(testCancellation);

        // The lease has expired, but the surviving GPU worker can still claim the requeued module.
        await Task.Delay(1000, testCancellation);
        await Assert.That(fixture.Execution.IsCompleted).IsFalse();

        await fixture.Inner.PublishResultAsync(
            SerializeGpuResult(LostWorkerFixture.Survivor),
            lease: null,
            testCancellation);
        await fixture.Execution.WaitAsync(testCancellation);

        await Assert.That(fixture.ResultRegistry.GetResult(typeof(GpuOnlyModule))?.Status)
            .IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Lost_Worker_Module_Is_Not_Failed_When_A_Worker_Claims_It_After_The_Liveness_Check(
        CancellationToken testCancellation)
    {
        var module = new GpuOnlyModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(GpuOnlyModule)));
        var resultRegistry = new ModuleResultRegistry();
        var options = LostWorkerFixture.CreateOptions(totalInstances: 2);
        options = options with { WorkerRegistrationTimeout = TimeSpan.Zero };
        var clock = new FakeTimeProvider();
        var inner = new InMemoryDistributedCoordinator(Microsoft.Extensions.Options.Options.Create(options), clock);
        var replacement = WorkerId.FromInstanceIndex(3);
        var replacementLease = new TaskCompletionSource<ModuleLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 0;
        var coordinator = new ResultTrackingCoordinator(
            inner,
            afterWorkerSnapshot: async cancellationToken =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 0)
                {
                    return;
                }

                // A replacement that is not in the snapshot claims the requeued module.
                replacementLease.TrySetResult(await inner.DequeueModuleAsync(
                    replacement,
                    new HashSet<Capability> { Capability.Gpu },
                    cancellationToken));
            });
        coordinator.ReleaseWorkerQuery();
        await inner.RegisterWorkerAsync(
            LostWorkerFixture.GpuRegistration(DistributedTestData.Worker),
            testCancellation);
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator,
            distributedOptions: options,
            applicationStopping: CancellationToken.None);

        var execution = executor.ExecuteAsync([module]);
        await coordinator.WaitForResultStartedAsync(typeof(GpuOnlyModule)).WaitAsync(testCancellation);
        await inner.DequeueModuleAsync(DistributedTestData.Worker, new HashSet<Capability> { Capability.Gpu }, testCancellation);
        Volatile.Write(ref armed, 1);
        clock.Advance(options.WorkerTimeout + TimeSpan.FromMilliseconds(1));

        var lease = await replacementLease.Task.WaitAsync(testCancellation);
        await Assert.That(lease).IsNotNull();

        // Later maintenance passes see the replacement's lease, so the module keeps waiting for it.
        await Task.Delay(500, testCancellation);
        await Assert.That(execution.IsCompleted).IsFalse();
        await inner.PublishResultAsync(SerializeGpuResult(replacement), lease, testCancellation);
        await execution.WaitAsync(testCancellation);

        await Assert.That(resultRegistry.GetResult(typeof(GpuOnlyModule))?.Status)
            .IsEqualTo(ModuleStatus.Succeeded);
    }

    private static SerializedModuleResult SerializeGpuResult(WorkerId workerId) =>
        new ModuleResultSerializer(new ModuleTypeRegistry()).Serialize(
            CreateSuccessResult("gpu done", nameof(GpuOnlyModule)),
            ModuleId.FromType(typeof(GpuOnlyModule)),
            workerId: workerId);

    /// <summary>
    /// A GPU module whose claiming worker is lost, optionally with a second GPU worker. The coordinator
    /// clock is frozen, so worker liveness changes only when the test advances it. The ten-minute
    /// result backstop never fires within a test, so any failure comes from stranded-work detection.
    /// </summary>
    private sealed record LostWorkerFixture(
        DistributedOptions Options,
        FakeTimeProvider Clock,
        InMemoryDistributedCoordinator Inner,
        ModuleResultRegistry ResultRegistry,
        Mock<IModuleScheduler> Scheduler,
        Task Execution)
    {
        public static readonly WorkerId Survivor = WorkerId.FromInstanceIndex(2);

        public static DistributedOptions CreateOptions(int totalInstances) => new()
        {
            TotalInstances = totalInstances,
            ModuleResultTimeout = TimeSpan.FromMinutes(10),
            WorkerHeartbeatInterval = TimeSpan.FromMilliseconds(50),
            WorkerTimeout = TimeSpan.FromSeconds(30),
            WorkerRegistrationTimeout = TimeSpan.FromMilliseconds(300),
        };

        public static WorkerRegistration GpuRegistration(WorkerId workerId) => new()
        {
            WorkerId = workerId,
            Capabilities = [Capability.Gpu],
            RegisteredAt = DateTimeOffset.UtcNow,
            PipelineSchemaVersion = CreateSchema(typeof(GpuOnlyModule)),
        };

        public static async Task<LostWorkerFixture> StartAsync(
            CancellationToken cancellationToken,
            bool withSurvivor = true)
        {
            var module = new GpuOnlyModule();
            var scheduler = CreateMockScheduler(new ModuleState(module, typeof(GpuOnlyModule)));
            var resultRegistry = new ModuleResultRegistry();
            var options = CreateOptions(totalInstances: withSurvivor ? 3 : 2);
            var clock = new FakeTimeProvider();
            var inner = new InMemoryDistributedCoordinator(Microsoft.Extensions.Options.Options.Create(options), clock);
            var coordinator = new ResultTrackingCoordinator(inner);
            coordinator.ReleaseWorkerQuery();
            await inner.RegisterWorkerAsync(GpuRegistration(DistributedTestData.Worker), cancellationToken);
            if (withSurvivor)
            {
                await inner.RegisterWorkerAsync(GpuRegistration(Survivor), cancellationToken);
            }

            var executor = CreateExecutor(
                scheduler,
                resultRegistry: resultRegistry,
                coordinator: coordinator,
                distributedOptions: options);

            var execution = executor.ExecuteAsync([module]);
            await coordinator.WaitForResultStartedAsync(typeof(GpuOnlyModule)).WaitAsync(cancellationToken);

            // The first GPU worker claims the module and is then lost; only the survivor heartbeats.
            await inner.DequeueModuleAsync(
                DistributedTestData.Worker,
                new HashSet<Capability> { Capability.Gpu },
                cancellationToken);
            clock.Advance(options.WorkerTimeout + TimeSpan.FromMilliseconds(1));
            if (withSurvivor)
            {
                await inner.SendHeartbeatAsync(new WorkerStatus { WorkerId = Survivor }, cancellationToken);
            }

            return new LostWorkerFixture(options, clock, inner, resultRegistry, scheduler, execution);
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task Infinite_Result_Timeout_Waits_Until_Result_Is_Published(CancellationToken testCancellation)
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var innerCoordinator = new InMemoryDistributedCoordinator();
        var coordinator = new ResultTrackingCoordinator(innerCoordinator);
        var options = new DistributedOptions { ModuleResultTimeout = Timeout.InfiniteTimeSpan };
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator,
            distributedOptions: options,
            applicationStopping: CancellationToken.None);

        var execution = executor.ExecuteAsync([module]);

        await Assert.That(async () => await execution.WaitAsync(TimeSpan.FromMilliseconds(100), testCancellation))
            .Throws<TimeoutException>();

        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var successResult = CreateSuccessResult(new SimpleResult { Message = "done" }, "DistributedModule");
        var serialized = serializer.Serialize(
            successResult,
            ModuleId.FromType(typeof(DistributedModule)),
            WorkerId.FromInstanceIndex(1));

        await innerCoordinator.PublishResultAsync(serialized, lease: null, testCancellation);
        await execution.WaitAsync(TimeSpan.FromSeconds(2), testCancellation);

        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule))).IsNotNull();
    }

    // =================================================================
    // Fail-Fast Cascade Tests
    // =================================================================

    [Test]
    public async Task Failed_Module_Cancels_Pipeline_For_Remaining_Modules()
    {
        // Arrange: two modules - first fails, second should be canceled
        var moduleA = new DistributedModule();
        var moduleB = new AnotherDistributedModule();
        var stateA = new ModuleState(moduleA, typeof(DistributedModule));
        var stateB = new ModuleState(moduleB, typeof(AnotherDistributedModule));

        var scheduler = CreateMockScheduler(stateA, stateB);
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(AnotherDistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);

        var executor = CreateExecutor(scheduler,
            resultRegistry: resultRegistry,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        // Simulate: module A gets a failure result, module B gets nothing
        var failureResult = CreateTypedFailureResult(moduleA, new Exception("A failed"));
        var serializedFailure = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        // Act
        var executionTask = executor.ExecuteAsync([moduleA, moduleB]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serializedFailure, lease: null, CancellationToken.None);
        // Don't publish moduleB result - it should be canceled
        await executionTask;

        // Assert - module A has failure, module B also gets a failure (canceled)
        var resultA = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(resultA).IsNotNull();
        await Assert.That(resultA!.ExceptionOrDefault).IsNotNull();

        var resultB = resultRegistry.GetResult(typeof(AnotherDistributedModule));
        await Assert.That(resultB).IsNotNull();
        await Assert.That(resultB!.ExceptionOrDefault).IsNotNull();
    }

    [Test]
    [Timeout(10_000)]
    public async Task Pending_Canceled_Results_Are_Published_Before_AlwaysRun_Completes(CancellationToken testCancellation)
    {
        var failed = new DistributedModule();
        var pending = new AnotherDistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(failed, failed.GetType()));
        scheduler.Setup(instance => instance.CancelPendingModules()).Returns([pending]);
        var conditions = new Mock<IModuleConditionHandler>();
        conditions.Setup(instance => instance.PrepareExecutionRoutingAsync(failed, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Assignment failed"));
        var coordinator = new InMemoryDistributedCoordinator();
        var tracking = new ResultTrackingCoordinator(coordinator);
        var types = new ModuleTypeRegistry();
        types.Register(pending.GetType());
        var serializer = new ModuleResultSerializer(types);
        var alwaysRun = new Mock<IAlwaysRunHandler>();
        alwaysRun.Setup(instance => instance.WaitForAlwaysRunModulesAsync(
                scheduler.Object, It.IsAny<IReadOnlyList<IModule>>(), It.IsAny<Func<ModuleState, Task>>()))
            .Returns(async () =>
            {
                // A worker performing cleanup can fetch this result while the master waits for cleanup.
                var published = await coordinator.WaitForResultAsync(ModuleId.FromType(pending.GetType()), testCancellation);
                await Assert.That(serializer.Deserialize(published)?.Status).IsEqualTo(ModuleStatus.Canceled);
            });
        var executor = CreateExecutor(scheduler, coordinator: tracking, conditionHandler: conditions.Object,
            alwaysRunHandler: alwaysRun.Object,
            applicationStopping: CancellationToken.None);

        await executor.ExecuteAsync([failed, pending]).WaitAsync(testCancellation);

        alwaysRun.VerifyAll();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task Canceled_Result_Publication_Failure_Stops_InFlight_Cleanup(
        bool stallPublication, CancellationToken testCancellation)
    {
        var pending = new AnotherDistributedModule();
        var cleanup = new AlwaysRunDistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(cleanup, cleanup.GetType()));
        scheduler.Setup(instance => instance.CancelPendingModules()).Returns([pending]);
        var resultWaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedPublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationToken = CancellationToken.None;
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.WaitForResultAsync(
                It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .Returns<ModuleId, CancellationToken>(async (_, token) =>
            {
                resultWaitStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null!;
            });
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(), null, It.IsAny<CancellationToken>()))
            .Returns<SerializedModuleResult, ModuleLease?, CancellationToken>((result, _, token) =>
            {
                if (result.ModuleId != ModuleId.FromType(pending.GetType()))
                {
                    return Task.CompletedTask;
                }

                publicationToken = token;
                // Ignore cancellation to verify the master also bounds its wait.
                return stallPublication ? failedPublication.Task : Task.FromException(new InvalidOperationException("Broker unavailable"));
            });
        var executor = CreateExecutor(scheduler, coordinator: coordinator.Object,
            distributedOptions: new DistributedOptions
            {
                WorkerHeartbeatInterval = TimeSpan.FromMilliseconds(10),
                WorkerTimeout = TimeSpan.FromMilliseconds(200),
            },
            applicationStopping: CancellationToken.None);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);
        var execution = executor.ExecuteAsync([pending, cleanup], new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(new ModuleResultRegistry()), cancellation.Token);
        try
        {
            await resultWaitStarted.Task.WaitAsync(testCancellation);
            await cancellation.CancelAsync();
            await Assert.That(async () => await execution.WaitAsync(TimeSpan.FromSeconds(3), testCancellation))
                .Throws<InvalidOperationException>();
            if (stallPublication)
            {
                await Assert.That(publicationToken.IsCancellationRequested).IsTrue();
            }

            coordinator.Verify(instance => instance.SignalCompletionAsync(CancellationToken.None), Times.Once());
        }
        finally
        {
            failedPublication.TrySetResult();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task Canceled_Publication_Failure_Interrupts_AlwaysRun_Handler(CancellationToken testCancellation)
    {
        var pending = new AnotherDistributedModule();
        var scheduler = CreateMockScheduler();
        scheduler.Setup(instance => instance.CancelPendingModules()).Returns([pending]);
        var publication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(), null, It.IsAny<CancellationToken>()))
            .Returns(publication.Task);
        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler.Setup(instance => instance.WaitForAlwaysRunModulesAsync(
                scheduler.Object, It.IsAny<IReadOnlyList<IModule>>(), It.IsAny<Func<ModuleState, Task>>()))
            .Callback(() =>
            {
                cleanupStarted.TrySetResult();
                publication.TrySetException(new InvalidOperationException("Broker unavailable"));
            })
            .Returns(cleanup.Task);
        var executor = CreateExecutor(scheduler, coordinator: coordinator.Object,
            alwaysRunHandler: alwaysRunHandler.Object,
            applicationStopping: CancellationToken.None);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);
        await cancellation.CancelAsync();
        try
        {
            var execution = executor.ExecuteAsync([pending], new Dictionary<Type, TimeSpan>(),
                new ExecutionBackendContext(new ModuleResultRegistry()), cancellation.Token);
            await cleanupStarted.Task.WaitAsync(testCancellation);
            await Assert.That(async () => await execution.WaitAsync(TimeSpan.FromSeconds(3), testCancellation))
                .Throws<InvalidOperationException>();
            coordinator.Verify(instance => instance.SignalCompletionAsync(CancellationToken.None), Times.Once());
        }
        finally
        {
            publication.TrySetResult();
            cleanup.TrySetResult();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task Terminal_Publication_Failure_Completes_Cached_Or_Skipped_Scheduler_State(
        bool cacheHit, CancellationToken testCancellation)
    {
        IModule module = cacheHit ? new CachedDistributedModule() : new CachedModuleWithConflictingCapabilities();
        var scheduler = CreateMockScheduler(new ModuleState(module, module.GetType()));
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(instance => instance.GetResultAsync(It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cacheHit ? CreateSuccessResult(new SimpleResult(), module.GetType().Name) : null);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Broker unavailable"));
        var executor = CreateExecutor(scheduler, coordinator: coordinator.Object, cacheResultRepository: cache.Object, applicationStopping: CancellationToken.None);

        await Assert.That(async () => await executor.ExecuteAsync([module]).WaitAsync(testCancellation))
            .Throws<InvalidOperationException>();

        scheduler.Verify(instance => instance.MarkModuleCompleted(module.GetType(), true, null,
            cacheHit ? ModuleStatus.RestoredFromCache : ModuleStatus.Skipped), Times.Once());
        coordinator.Verify(instance => instance.SignalCompletionAsync(CancellationToken.None), Times.Once());
    }

    [Test]
    [Timeout(10_000)]
    public async Task Worker_Shutdown_Waits_For_Canceled_Result_Publication(CancellationToken testCancellation)
    {
        var failed = new DistributedModule();
        var pending = new AnotherDistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(failed, failed.GetType()));
        scheduler.Setup(instance => instance.CancelPendingModules()).Returns([pending]);
        var conditions = new Mock<IModuleConditionHandler>();
        conditions.Setup(instance => instance.PrepareExecutionRoutingAsync(failed, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Assignment failed"));
        var publicationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(), null, It.IsAny<CancellationToken>()))
            .Returns<SerializedModuleResult, ModuleLease?, CancellationToken>(async (result, _, _) =>
            {
                if (result.ModuleId == ModuleId.FromType(pending.GetType()))
                {
                    publicationStarted.TrySetResult();
                    await releasePublication.Task.WaitAsync(testCancellation);
                }
            });
        var executor = CreateExecutor(scheduler, coordinator: coordinator.Object, conditionHandler: conditions.Object, applicationStopping: CancellationToken.None);
        var execution = executor.ExecuteAsync([failed, pending]);
        try
        {
            await publicationStarted.Task.WaitAsync(testCancellation);
            await Assert.That(execution.IsCompleted).IsFalse();
            coordinator.Verify(instance => instance.SignalCompletionAsync(It.IsAny<CancellationToken>()), Times.Never());
        }
        finally
        {
            releasePublication.TrySetResult();
            await execution.WaitAsync(testCancellation);
        }

        coordinator.Verify(instance => instance.SignalCompletionAsync(CancellationToken.None), Times.Once());
    }

    [Test]
    public async Task FailFast_Does_Not_Cancel_InFlight_AlwaysRun_Result()
    {
        var failedModule = new DistributedModule();
        var alwaysRunModule = new AlwaysRunDistributedModule();
        var scheduler = CreateMockScheduler(
            new ModuleState(failedModule, typeof(DistributedModule)),
            new ModuleState(alwaysRunModule, typeof(AlwaysRunDistributedModule)));
        var pipelineCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler
            .Setup(x => x.CancelPendingModules())
            .Callback(() => pipelineCanceled.TrySetResult())
            .Returns([]);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(AlwaysRunDistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var failureResult = CreateTypedFailureResult(failedModule, new Exception("failed"));
        var serializedFailure = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var alwaysRunResult = CreateSuccessResult(42, nameof(AlwaysRunDistributedModule));
        var serializedAlwaysRunResult = serializer.Serialize(
            alwaysRunResult,
            ModuleId.FromType(typeof(AlwaysRunDistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var releaseAlwaysRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alwaysRunStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler
            .Setup(x => x.WaitForAlwaysRunModulesAsync(
                scheduler.Object,
                It.Is<IReadOnlyList<IModule>>(modules => modules.Contains(alwaysRunModule)),
                It.IsAny<Func<ModuleState, Task>>()))
            .Callback(() => alwaysRunStarted.TrySetResult())
            .Returns(releaseAlwaysRun.Task);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            alwaysRunHandler: alwaysRunHandler.Object,
            resultRegistry: resultRegistry,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        var executionTask = executor.ExecuteAsync([failedModule, alwaysRunModule]);
        await noDequeue.WaitForResultStartedAsync(typeof(DistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        await noDequeue.WaitForResultStartedAsync(typeof(AlwaysRunDistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serializedFailure, lease: null, CancellationToken.None);
        await pipelineCanceled.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);

        var alwaysRunWaitToken = noDequeue.ResultWaitTokens[ModuleId.FromType(typeof(AlwaysRunDistributedModule))];
        await Assert.That(alwaysRunWaitToken.IsCancellationRequested).IsFalse();
        await Assert.That(executionTask.IsCompleted).IsFalse();

        // Workers learn about the failure immediately, not after AlwaysRun teardown finishes.
        var reason = await coordinator.WaitForCancellationAsync(CancellationToken.None)
            .WaitAsync(TestHostSettings.DefaultTestTimeout);
        await Assert.That(reason).IsEqualTo(DistributedCancellationReason.PipelineFailed);
        await Assert.That(executionTask.IsCompleted).IsFalse();

        await coordinator.PublishResultAsync(serializedAlwaysRunResult, lease: null, CancellationToken.None);
        await alwaysRunStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await Assert.That(executionTask.IsCompleted).IsFalse();
        await Assert.That(noDequeue.CompletionSignaled.Task.IsCompleted).IsFalse();

        releaseAlwaysRun.TrySetResult();
        await executionTask.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await noDequeue.CompletionSignaled.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await Assert.That(resultRegistry.GetResult(typeof(AlwaysRunDistributedModule))?.ExceptionOrDefault).IsNull();
        alwaysRunHandler.VerifyAll();
    }

    [Test]
    public async Task FailFast_Classifies_Subsequent_AlwaysRun_Timeout()
    {
        var failedModule = new DistributedModule();
        var alwaysRunModule = new ShortTimeoutAlwaysRunDistributedModule();
        var scheduler = CreateMockScheduler(
            new ModuleState(failedModule, typeof(DistributedModule)),
            new ModuleState(alwaysRunModule, typeof(ShortTimeoutAlwaysRunDistributedModule)));
        scheduler.Setup(x => x.CancelPendingModules()).Returns([]);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(ShortTimeoutAlwaysRunDistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var failureResult = CreateTypedFailureResult(failedModule, new Exception("failed"));
        var serializedFailure = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var coordinator = new InMemoryDistributedCoordinator(
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions { WorkerTimeout = TimeSpan.FromMinutes(1) }));
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            alwaysRunHandler: Mock.Of<IAlwaysRunHandler>(),
            resultRegistry: resultRegistry,
            coordinator: noDequeue,
            resultCollector: new DistributedResultCollector(noDequeue, serializer),
            distributedOptions: new DistributedOptions
            {
                ModuleResultTimeout = TimeSpan.FromMilliseconds(200),
                WorkerHeartbeatInterval = TimeSpan.FromMilliseconds(50),
                WorkerTimeout = TimeSpan.FromMinutes(1),
            });

        var executionTask = executor.ExecuteAsync([failedModule, alwaysRunModule]);
        await noDequeue.WaitForResultStartedAsync(typeof(DistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        await noDequeue.WaitForResultStartedAsync(typeof(ShortTimeoutAlwaysRunDistributedModule))
            .WaitAsync(TestHostSettings.DefaultTestTimeout);
        var workerCapabilities = new HashSet<Capability>();
        var failedClaim = await coordinator.DequeueModuleAsync(DistributedTestData.Worker, workerCapabilities, CancellationToken.None);
        var alwaysRunClaim = await coordinator.DequeueModuleAsync(DistributedTestData.Worker, workerCapabilities, CancellationToken.None);
        await Assert.That(alwaysRunClaim!.Assignment.AlwaysRun).IsTrue();
        await coordinator.PublishResultAsync(serializedFailure, failedClaim, CancellationToken.None);
        await executionTask.WaitAsync(TestHostSettings.DefaultTestTimeout);

        var result = resultRegistry.GetResult(typeof(ShortTimeoutAlwaysRunDistributedModule));
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Status).IsEqualTo(ModuleStatus.TimedOut);
        await Assert.That(result.ExceptionOrDefault).IsTypeOf<TimeoutException>();
    }

    [Test]
    public async Task FailFast_LateStarts_AlwaysRun_Through_Distributed_Path()
    {
        var failedModule = new DistributedModule();
        var failedState = new ModuleState(failedModule, typeof(DistributedModule));
        var alwaysRunModule = new AlwaysRunDistributedModule();
        var alwaysRunState = new ModuleState(alwaysRunModule, typeof(AlwaysRunDistributedModule));
        var coordinator = new InMemoryDistributedCoordinator();
        var trackingCoordinator = new ResultTrackingCoordinator(coordinator, dequeueAfterRelease: true);
        var scheduler = CreateMockScheduler(failedState);
        scheduler.Setup(x => x.GetModuleState(typeof(AlwaysRunDistributedModule))).Returns(alwaysRunState);
        scheduler.Setup(x => x.GetModuleCompletionTask(typeof(AlwaysRunDistributedModule)))
            .Returns(alwaysRunState.CompletionSource.Task);
        scheduler.Setup(x => x.MarkModuleStarted(typeof(AlwaysRunDistributedModule)))
            .Callback(() => alwaysRunState.State = ModuleExecutionState.Executing)
            .Returns(true);
        scheduler.Setup(x => x.CancelPendingModules())
            .Callback(trackingCoordinator.ReleaseWorkerQuery)
            .Returns([]);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(AlwaysRunDistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var failureResult = CreateTypedFailureResult(failedModule, new Exception("failed"));
        var serializedFailure = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var moduleRunner = new Mock<IModuleRunner>();
        moduleRunner.Setup(x => x.ExecuteWithoutDependencyWaitAsync(
                It.Is<ModuleState>(state => ReferenceEquals(state.Module, alwaysRunModule)),
                It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                ModuleCompletionSourceApplicator.TryApply(
                    alwaysRunModule,
                    CreateSuccessResult(42, nameof(AlwaysRunDistributedModule)));
                alwaysRunState.State = ModuleExecutionState.Completed;
                alwaysRunState.CompletionSource.TrySetResult(alwaysRunModule);
            })
            .Returns(Task.CompletedTask);
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            resultRegistry,
            trackingCoordinator,
            new DistributedResultCollector(trackingCoordinator, serializer),
            alwaysRunHandler: NewAlwaysRunHandler(moduleRunner.Object));

        var executionTask = executor.ExecuteAsync([failedModule, alwaysRunModule]);
        await trackingCoordinator.WaitForResultStartedAsync(typeof(DistributedModule))
            .WaitAsync(TestHostSettings.DefaultTestTimeout);
        var failedAssignment = await coordinator.DequeueModuleAsync(
            DistributedTestData.Worker,
            new HashSet<Capability>(),
            CancellationToken.None);
        await Assert.That(failedAssignment?.Assignment.ModuleId).IsEqualTo((ModuleId?) ModuleId.FromType(typeof(DistributedModule)));
        await coordinator.PublishResultAsync(serializedFailure, lease: null, CancellationToken.None);

        await trackingCoordinator.WaitForResultPublishedAsync(typeof(AlwaysRunDistributedModule))
            .WaitAsync(TestHostSettings.DefaultTestTimeout);
        await executionTask.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await Assert.That(resultRegistry.GetResult(typeof(AlwaysRunDistributedModule))?.Status)
            .IsEqualTo(ModuleStatus.Succeeded);
        moduleRunner.VerifyAll();
    }

    [Test]
    public async Task AlwaysRun_Handler_Failure_Is_Rethrown_After_Worker_Shutdown()
    {
        var failure = new InvalidOperationException("AlwaysRun failed");
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(DistributedModule)));
        scheduler.Setup(x => x.CancelPendingModules()).Returns([]);
        var coordinator = new InMemoryDistributedCoordinator();
        var trackingCoordinator = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var failureResult = CreateTypedFailureResult(module, new Exception("pipeline failed"));
        var serializedFailure = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler.Setup(x => x.WaitForAlwaysRunModulesAsync(
                scheduler.Object,
                It.IsAny<IReadOnlyList<IModule>>(),
                It.IsAny<Func<ModuleState, Task>>()))
            .ThrowsAsync(failure);
        var executor = CreateExecutor(
            scheduler,
            coordinator: trackingCoordinator,
            resultCollector: new DistributedResultCollector(trackingCoordinator, serializer),
            alwaysRunHandler: alwaysRunHandler.Object);

        var executionTask = executor.ExecuteAsync([module]);
        await trackingCoordinator.WaitForResultStartedAsync(typeof(DistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serializedFailure, lease: null, CancellationToken.None);
        var exception = await Assert.That(async () => await executionTask)
            .Throws<InvalidOperationException>();

        await Assert.That(exception).IsSameReferenceAs(failure);
        await trackingCoordinator.CompletionSignaled.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        alwaysRunHandler.VerifyAll();
    }

    [Test]
    public async Task Late_AlwaysRun_Module_Without_A_Route_Is_Skipped()
    {
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(DistributedModule)));
        scheduler.Setup(x => x.CancelPendingModules()).Returns([]);
        var unroutableModule = new CachedModuleWithConflictingCapabilities();
        var unroutableState = new ModuleState(unroutableModule, typeof(CachedModuleWithConflictingCapabilities));
        var coordinator = new InMemoryDistributedCoordinator();
        var trackingCoordinator = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(CachedModuleWithConflictingCapabilities));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var serializedFailure = serializer.Serialize(
            CreateTypedFailureResult(module, new Exception("pipeline failed")),
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler.Setup(x => x.WaitForAlwaysRunModulesAsync(
                scheduler.Object,
                It.IsAny<IReadOnlyList<IModule>>(),
                It.IsAny<Func<ModuleState, Task>>()))
            .Returns((IModuleScheduler _, IReadOnlyList<IModule> _, Func<ModuleState, Task> startLate) =>
                startLate(unroutableState));
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: trackingCoordinator,
            resultCollector: new DistributedResultCollector(trackingCoordinator, serializer),
            alwaysRunHandler: alwaysRunHandler.Object);

        var executionTask = executor.ExecuteAsync([module]);
        await trackingCoordinator.WaitForResultStartedAsync(typeof(DistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serializedFailure, lease: null, CancellationToken.None);
        await executionTask.WaitAsync(TestHostSettings.DefaultTestTimeout);

        scheduler.Verify(s => s.MarkModuleCompleted(
            typeof(CachedModuleWithConflictingCapabilities),
            true,
            null,
            ModuleStatus.Skipped));
        await Assert.That(resultRegistry.GetResult(typeof(CachedModuleWithConflictingCapabilities))?.Status)
            .IsEqualTo(ModuleStatus.Skipped);
    }

    [Test]
    public async Task FailFast_Withdraws_Queued_NonAlwaysRun_Assignments()
    {
        var failedModule = new DistributedModule();
        var queuedModule = new AnotherDistributedModule();
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator, dequeueAfterRelease: true);
        var scheduler = CreateMockScheduler(
            new ModuleState(failedModule, typeof(DistributedModule)),
            new ModuleState(queuedModule, typeof(AnotherDistributedModule)));
        var pipelineCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler
            .Setup(x => x.CancelPendingModules())
            .Callback(() =>
            {
                noDequeue.ReleaseWorkerQuery();
                pipelineCanceled.TrySetResult();
            })
            .Returns([]);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(AnotherDistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var failureResult = CreateTypedFailureResult(failedModule, new Exception("failed"));
        var serializedFailure = serializer.Serialize(
            failureResult,
            ModuleId.FromType(typeof(DistributedModule)),
            workerId: WorkerId.FromInstanceIndex(1));
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);
        var moduleRunner = new Mock<IModuleRunner>();
        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler
            .Setup(x => x.WaitForAlwaysRunModulesAsync(
                scheduler.Object,
                It.IsAny<IReadOnlyList<IModule>>(),
                It.IsAny<Func<ModuleState, Task>>()))
            .Returns(Task.CompletedTask);
        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            alwaysRunHandler: alwaysRunHandler.Object,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        var executionTask = executor.ExecuteAsync([failedModule, queuedModule]);
        await noDequeue.WaitForResultStartedAsync(typeof(DistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        await noDequeue.WaitForResultStartedAsync(typeof(AnotherDistributedModule)).WaitAsync(TestHostSettings.DefaultTestTimeout);
        var externalWorkerAssignment = await coordinator.DequeueModuleAsync(
            DistributedTestData.Worker,
            new HashSet<Capability>(),
            CancellationToken.None);
        await Assert.That(externalWorkerAssignment?.Assignment.ModuleId)
            .IsEqualTo((ModuleId?) ModuleId.FromType(typeof(DistributedModule)));
        await coordinator.PublishResultAsync(serializedFailure, lease: null, CancellationToken.None);
        await pipelineCanceled.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);

        await executionTask.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await Assert.That(noDequeue.DequeueCount).IsEqualTo(0);
        await Assert.That(await coordinator.WithdrawAssignmentAsync(
                ModuleId.FromType(typeof(AnotherDistributedModule)),
                CancellationToken.None))
            .IsFalse();
        await Assert.That(await coordinator.WaitForCancellationAsync(CancellationToken.None))
            .IsEqualTo(DistributedCancellationReason.PipelineFailed);
        moduleRunner.Verify(runner => runner.ExecuteWithoutDependencyWaitAsync(
            It.IsAny<ModuleState>(),
            It.IsAny<CancellationToken>()), Times.Never);
        alwaysRunHandler.VerifyAll();
    }

    // =================================================================
    // Master-as-Worker Tests
    // =================================================================

    [Test]
    public async Task Master_Worker_Loop_Executes_Module_And_Publishes_Result()
    {
        // Arrange: the master dequeues a module from the work queue, executes it, and publishes the result
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator, serializer);
        var moduleRunner = new Mock<IModuleRunner>();

        ModuleState? capturedState = null;
        var assignmentExecutionScopeWasActive = false;
        moduleRunner.Setup(r => r.ExecuteWithoutDependencyWaitAsync(
                It.IsAny<ModuleState>(), It.IsAny<CancellationToken>()))
            .Callback<ModuleState, CancellationToken>((state, _) =>
            {
                capturedState = state;
                assignmentExecutionScopeWasActive = DistributedAssignmentExecutionScope.IsActive;
                // Simulate successful execution by setting the module's CompletionSource
                var result = CreateSuccessResult(new SimpleResult { Message = "master-executed" }, "DistributedModule");
                ModuleCompletionSourceApplicator.TryApply(module, result);
            })
            .Returns(Task.CompletedTask);

        var executor = CreateExecutor(scheduler,
            moduleRunner: moduleRunner,
            resultRegistry: resultRegistry,
            coordinator: coordinator,
            resultCollector: resultCollector);

        // Act
        await executor.ExecuteAsync([module]);

        // Remote assignment execution is independent of the engine scheduler.
        await Assert.That(capturedState).IsNotNull();
        await Assert.That(capturedState!.Scheduler).IsNull();
        await Assert.That(assignmentExecutionScopeWasActive).IsTrue();

        // The result was published through the coordinator and collected by the result collector
        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        await Assert.That(registeredResult).IsNotNull();
        await Assert.That(registeredResult!.Status).IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    public async Task Master_Worker_ArtifactLogging_UsesModuleScope()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"distributed-artifact-logging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        var module = new ArtifactLoggingModule();
        var moduleState = new ModuleState(module, typeof(ArtifactLoggingModule));
        var scheduler = CreateMockScheduler(moduleState);
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(ArtifactLoggingModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator, serializer);
        var moduleRunner = new Mock<IModuleRunner>();
        var fallbackLogger = new Mock<ILogger<ArtifactLifecycleManager>>();
        var moduleLogger = new Mock<IInternalModuleLogger>();
        moduleLogger.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        IModuleLogger? ambientLogger = null;
        Type? ambientModuleType = null;

        moduleRunner.Setup(runner => runner.ExecuteWithoutDependencyWaitAsync(
                It.IsAny<ModuleState>(),
                It.IsAny<CancellationToken>()))
            .Callback<ModuleState, CancellationToken>((_, _) =>
            {
                ambientLogger = AmbientModuleOutputContext.Current?.Logger;
                ambientModuleType = AmbientModuleOutputContext.Current?.ModuleType;
                var result = CreateSuccessResult(
                    new SimpleResult { Message = "master-executed" },
                    nameof(ArtifactLoggingModule));
                ModuleCompletionSourceApplicator.TryApply(module, result);
            })
            .Returns(Task.CompletedTask);
        var artifactManager = new ArtifactLifecycleManager(
            Mock.Of<IDistributedArtifactStore>(),
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions()),
            fallbackLogger.Object,
            workingDirectory);
        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            resultRegistry,
            coordinator,
            resultCollector,
            artifactManager,
            moduleLogger: moduleLogger.Object);

        try
        {
            await executor.ExecuteAsync([module]);

            await Assert.That(ambientLogger).IsSameReferenceAs(moduleLogger.Object);
            await Assert.That(ambientModuleType).IsEqualTo(typeof(ArtifactLoggingModule));
            moduleLogger.Verify(
                logger => logger.Log(
                    LogLevel.Warning,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((state, _) => state!.ToString()!.Contains("No files matched pattern")),
                    null,
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
            fallbackLogger.VerifyNoOtherCalls();
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    [Test]
    public async Task Master_Worker_ArtifactDownloadFailure_MarksModuleLoggerFailed()
    {
        var failure = new InvalidOperationException("download failed");
        var module = new ArtifactDownloadModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(ArtifactDownloadModule)));
        var moduleRunner = new Mock<IModuleRunner>();
        var moduleLogger = new Mock<IInternalModuleLogger>();
        moduleLogger.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var store = new Mock<IDistributedArtifactStore>();
        store.Setup(artifactStore => artifactStore.ListArtifactsAsync(
                ModuleId.FromType(typeof(ArtifactLoggingModule)),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var artifactManager = new ArtifactLifecycleManager(
            store.Object,
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions()),
            NullLogger<ArtifactLifecycleManager>.Instance);
        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            artifactManager: artifactManager,
            moduleLogger: moduleLogger.Object);

        await executor.ExecuteAsync([module]);

        moduleLogger.Verify(logger => logger.SetException(failure), Times.Once);
        moduleRunner.Verify(runner => runner.ExecuteWithoutDependencyWaitAsync(
            It.IsAny<ModuleState>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Master_Worker_ArtifactUploadFailure_UsesModuleLogger()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"distributed-artifact-upload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        await File.WriteAllTextAsync(Path.Combine(workingDirectory, "missing-output.txt"), "output");
        var module = new ArtifactLoggingModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(ArtifactLoggingModule)));
        var moduleRunner = new Mock<IModuleRunner>();
        var moduleLogger = new Mock<IInternalModuleLogger>();
        moduleLogger.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var executorLogger = new Mock<ILogger<DistributedModuleExecutor>>();
        var store = new Mock<IDistributedArtifactStore>();
        store.Setup(artifactStore => artifactStore.UploadAsync(
                It.IsAny<ArtifactDescriptor>(),
                It.IsAny<Stream>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("upload failed"));
        moduleRunner.Setup(runner => runner.ExecuteWithoutDependencyWaitAsync(
                It.IsAny<ModuleState>(),
                It.IsAny<CancellationToken>()))
            .Callback<ModuleState, CancellationToken>((_, _) =>
            {
                var result = CreateSuccessResult(
                    new SimpleResult { Message = "master-executed" },
                    nameof(ArtifactLoggingModule));
                ModuleCompletionSourceApplicator.TryApply(module, result);
            })
            .Returns(Task.CompletedTask);
        var artifactManager = new ArtifactLifecycleManager(
            store.Object,
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions()),
            NullLogger<ArtifactLifecycleManager>.Instance,
            workingDirectory);
        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            artifactManager: artifactManager,
            moduleLogger: moduleLogger.Object,
            executorLogger: executorLogger.Object);

        try
        {
            await executor.ExecuteAsync([module]);

            moduleLogger.Verify(
                logger => logger.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((state, _) => state!.ToString()!.Contains("Failed to upload artifacts for")),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
            // Moq inspects this expression to assert no matching log call; it does not emit a log.
#pragma warning disable CA1873 // Argument matchers must be evaluated regardless of whether logging is enabled.
            executorLogger.Verify(
                logger => logger.Log(
                    It.IsAny<LogLevel>(),
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((state, _) => state!.ToString()!.Contains("Failed to upload artifacts for")),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Never);
#pragma warning restore CA1873
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    [Test]
    public async Task Master_Worker_Populates_Required_Dependency_Metadata()
    {
        var dependency = new DistributedModule();
        var dependent = new DependsOnDistributedModule();
        var scheduler = CreateMockScheduler(
            new ModuleState(dependent, typeof(DependsOnDistributedModule)));
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        typeRegistry.Register(typeof(DependsOnDistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator, serializer);
        var moduleRunner = new Mock<IModuleRunner>();
        ModuleState? capturedState = null;

        moduleRunner.Setup(runner => runner.ExecuteWithoutDependencyWaitAsync(
                It.IsAny<ModuleState>(),
                It.IsAny<CancellationToken>()))
            .Callback<ModuleState, CancellationToken>((state, _) =>
            {
                capturedState = state;
                var result = CreateSuccessResult("dependent done", "DependsOnDistributedModule");
                ModuleCompletionSourceApplicator.TryApply(dependent, result);
            })
            .Returns(Task.CompletedTask);

        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            resultRegistry,
            coordinator,
            resultCollector);

        await executor.ExecuteAsync([dependency, dependent]);

        await Assert.That(capturedState).IsNotNull();
        await Assert.That(capturedState!.Dependencies[typeof(DistributedModule)]).IsFalse();
    }

    [Test]
    public async Task CreateAssignment_Auto_Detects_Linux_Capability_From_RunIfAll()
    {
        // Arrange
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(LinuxOnlyModule));
        _ = new ModuleResultSerializer(typeRegistry);
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator, typeRegistry, resultRegistry);

        var module = new LinuxOnlyModule();

        // Act
        var assignment = publisher.CreateAssignment(module);

        // Assert - "linux" capability auto-detected from [RunIf<OnLinux>]
        await Assert.That(assignment.RequiredCapabilities).IsEqualTo(CapabilityRequirement.AllOf(Capability.Linux));
    }

    [Test]
    public async Task CreateAssignment_Routes_Unix_Group_To_Linux_Or_MacOS_Workers()
    {
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(UnixModule));
        _ = new ModuleResultSerializer(typeRegistry);
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator, typeRegistry, resultRegistry);

        var assignment = publisher.CreateAssignment(new UnixModule());

        await Assert.That(assignment.RequiredCapabilities)
            .IsEqualTo(CapabilityRequirement.AnyOf(Capability.Linux, Capability.MacOS));
    }

    [Test]
    public async Task CreateAssignment_Unions_Grouped_Operating_System_Alternatives()
    {
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(GroupedOperatingSystemModule));
        _ = new ModuleResultSerializer(typeRegistry);
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator, typeRegistry, resultRegistry);

        var assignment = publisher.CreateAssignment(new GroupedOperatingSystemModule());

        await Assert.That(assignment.RequiredCapabilities)
            .IsEqualTo(CapabilityRequirement.AnyOf(Capability.Linux, Capability.Windows));
    }

    [Test]
    public async Task CreateAssignment_Leaves_Planning_Safe_Mixed_Group_Unrestricted()
    {
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(MixedGroupedOperatingSystemModule));
        _ = new ModuleResultSerializer(typeRegistry);
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator, typeRegistry, resultRegistry);

        var assignment = publisher.CreateAssignment(new MixedGroupedOperatingSystemModule());

        await Assert.That(assignment.RequiredCapabilities.IsSatisfiedBy([Capability.Windows])).IsTrue();
    }

    [Test]
    public async Task CreateAssignment_Leaves_Worker_Only_Group_Unrestricted()
    {
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(MixedWorkerGroupedOperatingSystemModule));
        _ = new ModuleResultSerializer(typeRegistry);
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator, typeRegistry, resultRegistry);

        var assignment = publisher.CreateAssignment(new MixedWorkerGroupedOperatingSystemModule());

        await Assert.That(assignment.RequiredCapabilities.IsSatisfiedBy([Capability.Windows])).IsTrue();
    }

    [Test]
    public async Task CreateAssignment_Omits_Os_Routing_When_Local_Alternative_Matched()
    {
        var coordinator = new InMemoryDistributedCoordinator();
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(MixedGroupedOperatingSystemModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultRegistry = new ModuleResultRegistry();
        var routingOptions = Microsoft.Extensions.Options.Options.Create(new DistributedOptions());
        var conditionRouting = new DistributedConditionRouting(
            routingOptions,
            new ModularPipelines.Distributed.Configuration.RoleDetector(routingOptions));
        var module = new MixedGroupedOperatingSystemModule();
        var conditionHandler = new Mock<IModuleConditionHandler>();
        conditionHandler
            .Setup(handler => handler.PrepareExecutionRoutingAsync(
                module,
                It.IsAny<CancellationToken>()))
            .Callback(() => conditionRouting.MarkConditionGroupSatisfied(
                module,
                typeof(GroupedOperatingSystemAttribute<>)))
            .Returns(Task.CompletedTask);
        var publisher = new DistributedWorkPublisher(
            coordinator,
            typeRegistry,
            resultRegistry,
            executionLocationContext: conditionRouting,
            conditionHandler: conditionHandler.Object);

        var assignment = await publisher.CreateAssignmentAsync(
            module,
            CancellationToken.None);

        await Assert.That(assignment.RequiredCapabilities.IsSatisfiedBy([Capability.Windows])).IsTrue();
        conditionHandler.Verify(handler => handler.PrepareExecutionRoutingAsync(
            module,
            CancellationToken.None));
    }

    // =================================================================
    // Completion Signal Tests
    // =================================================================

    [Test]
    public async Task Executor_Signals_Completion_To_Workers_After_Success()
    {
        // Arrange
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);

        var executor = CreateExecutor(scheduler,
            coordinator: coordinator.Object,
            resultCollector: resultCollector);

        // Act
        await executor.ExecuteAsync([module]);

        // Assert
        coordinator.Verify(c => c.SignalCompletionAsync(CancellationToken.None), Times.Once());
    }

    [Test]
    public async Task Executor_Signals_Completion_Even_When_Execution_Fails()
    {
        // Arrange
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Boom"));
        coordinator.Setup(c => c.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);

        var executor = CreateExecutor(scheduler,
            coordinator: coordinator.Object,
            resultCollector: resultCollector);

        // Act
        await executor.ExecuteAsync([module]);

        // Assert - always signals completion, even on failure
        coordinator.Verify(c => c.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None), Times.Once());
        coordinator.Verify(c => c.SignalCompletionAsync(CancellationToken.None), Times.Once());
    }

    [Test]
    [Timeout(15_000)]
    public async Task Executor_Signals_Completion_When_Worker_Readiness_Is_Canceled(
        CancellationToken testCancellation)
    {
        var workerQueryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator
            .Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async cancellationToken =>
            {
                workerQueryStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return [];
            });
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            CreateMockScheduler(),
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: new DistributedOptions
            {
                TotalInstances = 2,
                MinimumWorkerCount = 1,
                WorkerRegistrationTimeout = TestHostSettings.DefaultTestTimeout,
            },
            applicationStopping: CancellationToken.None);
        var execution = executor.ExecuteAsync(
            [new DistributedModule()],
            new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(resultRegistry),
            executionCancellation.Token);

        await workerQueryStarted.Task.WaitAsync(testCancellation);
        await executionCancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await execution.WaitAsync(testCancellation));

        coordinator.Verify(c => c.SignalCompletionAsync(CancellationToken.None), Times.Once());
    }

    [Test]
    [Timeout(10_000)]
    public async Task External_Cancellation_Stops_Master_Worker_Before_Publishing_Completes(
        CancellationToken testCancellation)
    {
        var dequeueStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dequeueCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .Returns<WorkerId, IReadOnlySet<Capability>, CancellationToken>(async (_, _, cancellationToken) =>
            {
                dequeueStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    dequeueCanceled.TrySetResult();
                }

                return null;
            });
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var conditionHandler = new Mock<IModuleConditionHandler>();
        conditionHandler.Setup(handler => handler.PrepareExecutionRoutingAsync(
                It.IsAny<IModule>(),
                It.IsAny<CancellationToken>()))
            .Returns(publishRelease.Task);
        var module = new DistributedModule();
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            CreateMockScheduler(new ModuleState(module, typeof(DistributedModule))),
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            conditionHandler: conditionHandler.Object,
            applicationStopping: CancellationToken.None);
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);

        var execution = executor.ExecuteAsync(
            [module],
            new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(resultRegistry),
            executionCancellation.Token);
        await dequeueStarted.Task.WaitAsync(testCancellation);
        await executionCancellation.CancelAsync();

        await dequeueCanceled.Task.WaitAsync(testCancellation);
        publishRelease.TrySetResult();
        await execution.WaitAsync(testCancellation);
    }

    [Test]
    [Timeout(10_000)]
    public async Task External_Cancellation_Does_Not_Cancel_InFlight_Master_AlwaysRun(
        CancellationToken testCancellation)
    {
        var module = new AlwaysRunDistributedModule();
        var assignment = new ModuleAssignment
        {
            ModuleId = ModuleId.FromType(typeof(AlwaysRunDistributedModule)),
            RequiredCapabilities = CapabilityRequirement.None,
            AlwaysRun = true,
            PipelineSchemaVersion = CreateSchema(typeof(AlwaysRunDistributedModule)),
        };
        var runnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRunner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resultPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alwaysRunWaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAlwaysRunWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dequeueCount = 0;
        var executionToken = CancellationToken.None;
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .Returns<WorkerId, IReadOnlySet<Capability>, CancellationToken>(async (_, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref dequeueCount) == 1)
                {
                    return DistributedTestData.Lease(assignment);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null;
            });
        coordinator.Setup(c => c.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(),
                It.IsAny<ModuleLease?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => resultPublished.TrySetResult())
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var moduleRunner = new Mock<IModuleRunner>();
        moduleRunner.Setup(runner => runner.ExecuteWithoutDependencyWaitAsync(
                It.Is<ModuleState>(state => ReferenceEquals(state.Module, module)),
                It.IsAny<CancellationToken>()))
            .Returns<ModuleState, CancellationToken>(async (_, cancellationToken) =>
            {
                executionToken = cancellationToken;
                runnerStarted.TrySetResult();
                await releaseRunner.Task.WaitAsync(testCancellation);
                ModuleCompletionSourceApplicator.TryApply(
                    module,
                    CreateSuccessResult(42, nameof(AlwaysRunDistributedModule)));
            });

        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler.Setup(handler => handler.WaitForAlwaysRunModulesAsync(
                It.IsAny<IModuleScheduler>(),
                It.IsAny<IReadOnlyList<IModule>>(),
                It.IsAny<Func<ModuleState, Task>>()))
            .Callback(() => alwaysRunWaitStarted.TrySetResult())
            .Returns(releaseAlwaysRunWait.Task);

        var scheduler = new Mock<IModuleScheduler>();
        var readyModules = Channel.CreateUnbounded<ModuleState>();
        scheduler.Setup(instance => instance.ReadyModules).Returns(readyModules.Reader);
        scheduler.Setup(instance => instance.RunSchedulerAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(cancellationToken =>
                Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        scheduler.Setup(instance => instance.CancelPendingModules()).Returns([]);

        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            moduleRunner,
            resultRegistry,
            coordinator.Object,
            alwaysRunHandler: alwaysRunHandler.Object,
            applicationStopping: CancellationToken.None);
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);

        var execution = executor.ExecuteAsync(
            [module],
            new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(resultRegistry),
            executionCancellation.Token);
        await runnerStarted.Task.WaitAsync(testCancellation);
        await executionCancellation.CancelAsync();
        await alwaysRunWaitStarted.Task.WaitAsync(testCancellation);

        await Assert.That(executionToken.IsCancellationRequested).IsFalse();
        releaseRunner.TrySetResult();
        await resultPublished.Task.WaitAsync(testCancellation);
        releaseAlwaysRunWait.TrySetResult();
        await execution.WaitAsync(testCancellation);
        moduleRunner.VerifyAll();
        alwaysRunHandler.VerifyAll();
    }

    [Test]
    public async Task Executor_Broadcasts_Cancellation_When_Assignment_Creation_Fails()
    {
        var failure = new InvalidOperationException("Routing failed");
        var conditionHandler = new Mock<IModuleConditionHandler>();
        conditionHandler.Setup(handler => handler.PrepareExecutionRoutingAsync(
                It.IsAny<IModule>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var module = new DistributedModule();
        var secondModule = new AnotherDistributedModule();
        var resultRegistry = new ModuleResultRegistry();
        var alwaysRunHandler = new Mock<IAlwaysRunHandler>();
        alwaysRunHandler.Setup(handler => handler.WaitForAlwaysRunModulesAsync(
                It.IsAny<IModuleScheduler>(),
                It.IsAny<IReadOnlyList<IModule>>(),
                It.IsAny<Func<ModuleState, Task>>()))
            .Returns(Task.CompletedTask);
        var executor = CreateExecutor(
            CreateMockScheduler(
                new ModuleState(module, typeof(DistributedModule)),
                new ModuleState(secondModule, typeof(AnotherDistributedModule))),
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            alwaysRunHandler: alwaysRunHandler.Object,
            conditionHandler: conditionHandler.Object);

        await executor.ExecuteAsync([module, secondModule]);

        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule))?.ExceptionOrDefault)
            .IsSameReferenceAs(failure);
        coordinator.Verify(instance => instance.PublishResultAsync(
            It.Is<SerializedModuleResult>(result => result.ModuleId == ModuleId.FromType(typeof(DistributedModule))),
            null, It.Is<CancellationToken>(token => token.CanBeCanceled)), Times.Once());
        conditionHandler.Verify(handler => handler.PrepareExecutionRoutingAsync(
            It.IsAny<IModule>(),
            It.IsAny<CancellationToken>()), Times.Once());
        coordinator.Verify(instance => instance.EnqueueModuleAsync(
            It.IsAny<ModuleAssignment>(),
            It.IsAny<CancellationToken>()), Times.Never());
        alwaysRunHandler.Verify(handler => handler.WaitForAlwaysRunModulesAsync(
            It.IsAny<IModuleScheduler>(),
            It.IsAny<IReadOnlyList<IModule>>(),
            It.IsAny<Func<ModuleState, Task>>()), Times.Once());
        coordinator.Verify(
            instance => instance.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None),
            Times.Once());
        coordinator.Verify(
            instance => instance.SignalCompletionAsync(CancellationToken.None),
            Times.Once());
    }

    [Test]
    public async Task Executor_Signals_Shutdown_When_Worker_Wait_Fails()
    {
        var failure = new InvalidOperationException("Worker registration failed");
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        coordinator.Setup(instance => instance.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(instance => instance.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var module = new DistributedModule();
        var executor = CreateExecutor(
            CreateMockScheduler(new ModuleState(module, typeof(DistributedModule))),
            coordinator: coordinator.Object,
            distributedOptions: new DistributedOptions { TotalInstances = 2, MinimumWorkerCount = 1 });

        var exception = await Assert.That(async () => await executor.ExecuteAsync([module]))
            .Throws<InvalidOperationException>();

        await Assert.That(exception).IsSameReferenceAs(failure);
        coordinator.Verify(
            instance => instance.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None),
            Times.Once());
        coordinator.Verify(
            instance => instance.SignalCompletionAsync(CancellationToken.None),
            Times.Once());
    }

    [Test]
    public async Task Executor_Broadcasts_Cancellation_When_Application_Is_Stopping()
    {
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(DistributedModule)));
        var executor = CreateExecutor(
            scheduler,
            coordinator: coordinator.Object,
            applicationStopping: stopping.Token);

        await executor.ExecuteAsync([module]);

        coordinator.Verify(
            c => c.BroadcastCancellationAsync(DistributedCancellationReason.Stopped, CancellationToken.None),
            Times.Once());
        coordinator.Verify(
            c => c.SignalCompletionAsync(CancellationToken.None),
            Times.Once());
    }

    // =================================================================
    // Empty Module List
    // =================================================================

    [Test]
    public async Task Empty_Module_List_Returns_Immediately()
    {
        var scheduler = CreateMockScheduler();
        var executor = CreateExecutor(scheduler);

        var result = await executor.ExecuteAsync([]);

        await Assert.That(result.Count).IsEqualTo(0);
    }

    // =================================================================
    // Scheduler Interaction Tests
    // =================================================================

    [Test]
    public async Task Skipped_Worker_Result_Completes_Scheduler_With_Skipped_Status_And_Reported_Duration()
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var metrics = new Mock<IMetricsCollector>();
        var executor = CreateExecutor(scheduler,
            coordinator: noDequeue,
            resultCollector: new DistributedResultCollector(noDequeue, serializer),
            metricsCollector: metrics.Object);
        var workerStart = DateTimeOffset.UtcNow.AddMinutes(-2);
        var workerEnd = workerStart.AddMilliseconds(523);
        var skipped = ModuleResultFactory.CreateSkipped(
            ((IModule) module).ResultType,
            new ModuleExecutionContext(module, typeof(DistributedModule))
            {
                SkipResult = SkipDecision.Skip("Not needed"),
                Status = ModuleStatus.Skipped,
                StartTime = workerStart,
                EndTime = workerEnd,
                Duration = workerEnd - workerStart,
            });

        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(
            serializer.Serialize(skipped, ModuleId.FromType(typeof(DistributedModule)), WorkerId.FromInstanceIndex(1)),
            lease: null,
            CancellationToken.None);
        await executionTask;

        scheduler.Verify(
            s => s.MarkModuleCompleted(typeof(DistributedModule), true, null, ModuleStatus.Skipped),
            Times.Once());
        metrics.Verify(
            m => m.RecordReportedExecutionDuration(
                typeof(DistributedModule),
                TimeSpan.FromMilliseconds(523)),
            Times.Once());
    }

    [Test]
    public async Task Distributed_Module_Marks_Scheduler_Started_And_Completed()
    {
        // Arrange
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);

        var executor = CreateExecutor(scheduler,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        // Simulate worker result
        var successResult = CreateSuccessResult(new SimpleResult { Message = "ok" }, "DistributedModule");
        var serialized = serializer.Serialize(successResult, ModuleId.FromType(typeof(DistributedModule)), WorkerId.FromInstanceIndex(1));
        // Act
        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        // Assert
        scheduler.Verify(s => s.MarkModuleStarted(typeof(DistributedModule)), Times.Once());
        scheduler.Verify(s => s.MarkModuleCompleted(typeof(DistributedModule), true, null, ModuleStatus.Succeeded), Times.Once());
    }

    [Test]
    public async Task Rejected_Start_Does_Not_Publish_Or_Collect_Result()
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        scheduler.Setup(s => s.MarkModuleStarted(typeof(DistributedModule))).Returns(false);

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var executor = CreateExecutor(scheduler, coordinator: coordinator.Object);

        await executor.ExecuteAsync([module]);

        coordinator.Verify(
            c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            Times.Never());
        coordinator.Verify(
            c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()),
            Times.Never());
        scheduler.Verify(
            s => s.MarkModuleCompleted(
                typeof(DistributedModule),
                It.IsAny<bool>(),
                It.IsAny<Exception?>(),
                It.IsAny<ModuleStatus?>()),
            Times.Never());
    }

    [Test]
    public async Task Cache_Miss_With_Rejected_Start_Discards_Fingerprint()
    {
        var module = new CachedDistributedModule();
        var moduleState = new ModuleState(module, typeof(CachedDistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        scheduler.Setup(s => s.MarkModuleStarted(typeof(CachedDistributedModule))).Returns(false);
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(c => c.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleResult<SimpleResult>?) null);

        var executor = CreateExecutor(scheduler, cacheResultRepository: cache.Object);

        await executor.ExecuteAsync([module]);

        cache.Verify(c => c.DiscardFingerprint(module), Times.Once());
    }

    [Test]
    public async Task Cache_Miss_With_Unroutable_Assignment_Skips_And_Discards_Fingerprint()
    {
        var module = new CachedModuleWithConflictingCapabilities();
        var moduleState = new ModuleState(module, typeof(CachedModuleWithConflictingCapabilities));
        var scheduler = CreateMockScheduler(moduleState);
        var cache = new Mock<IModuleCacheResultRepository>();
        cache.Setup(c => c.GetResultAsync(
                It.IsAny<Module<SimpleResult>>(),
                It.IsAny<IPipelineContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleResult<SimpleResult>?) null);

        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new InMemoryDistributedCoordinator();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator,
            cacheResultRepository: cache.Object);

        await executor.ExecuteAsync([module]);
        var published = coordinator.WaitForResultAsync(ModuleId.FromType(module.GetType()), CancellationToken.None);
        await Assert.That(published.IsCompletedSuccessfully).IsTrue();

        cache.Verify(c => c.DiscardFingerprint(module), Times.Once());
        scheduler.Verify(s => s.MarkModuleCompleted(
            typeof(CachedModuleWithConflictingCapabilities),
            true,
            null,
            ModuleStatus.Skipped));
        await Assert.That(resultRegistry.GetResult(module.GetType())?.Status)
            .IsEqualTo(ModuleStatus.Skipped);
    }

    [Test]
    public async Task Deferred_Start_Publishes_Only_After_Scheduler_Requeues_Module()
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState, moduleState);
        scheduler.SetupSequence(s => s.MarkModuleStarted(typeof(DistributedModule)))
            .Returns(false)
            .Returns(true);
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);
        var executor = CreateExecutor(
            scheduler,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        var successResult = CreateSuccessResult(new SimpleResult { Message = "ok" }, "DistributedModule");
        var serialized = serializer.Serialize(
            successResult,
            ModuleId.FromType(typeof(DistributedModule)),
            WorkerId.FromInstanceIndex(1));
        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        scheduler.Verify(s => s.MarkModuleStarted(typeof(DistributedModule)), Times.Exactly(2));
        scheduler.Verify(
            s => s.MarkModuleCompleted(typeof(DistributedModule), true, null, ModuleStatus.Succeeded),
            Times.Once());
    }

    [Test]
    [Timeout(5_000)]
    public async Task Cancellation_After_Start_Claim_Completes_Module_Result(
        CancellationToken testCancellation)
    {
        using var stoppingCts = new CancellationTokenSource();
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        scheduler.Setup(s => s.CancelPendingModules())
            .Returns([]);
        scheduler.Setup(s => s.MarkModuleStarted(typeof(DistributedModule)))
            .Returns(() =>
            {
                stoppingCts.Cancel();
                return true;
            });

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(
                It.IsAny<ModuleAssignment>(),
                It.IsAny<CancellationToken>()))
            .Returns<ModuleAssignment, CancellationToken>((_, token) => Task.FromCanceled(token));
        coordinator.Setup(c => c.WaitForResultAsync(
                It.IsAny<ModuleId>(),
                It.IsAny<CancellationToken>()))
            .Returns<ModuleId, CancellationToken>((_, token) =>
                Task.FromCanceled<SerializedModuleResult>(token));
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            applicationStopping: stoppingCts.Token);

        await executor.ExecuteAsync([module])
            .WaitAsync(TimeSpan.FromSeconds(3), testCancellation);
        var moduleResult = await ((IInternalModule) module).ResultTask
            .WaitAsync(TimeSpan.FromSeconds(1), testCancellation);

        await Assert.That(moduleResult).IsNotNull();
        await Assert.That(moduleResult!.ExceptionOrDefault)
            .IsTypeOf<OperationCanceledException>();
        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule)))
            .IsSameReferenceAs(moduleResult);
        coordinator.Verify(instance => instance.PublishResultAsync(
            It.Is<SerializedModuleResult>(result => result.ModuleId == ModuleId.FromType(typeof(DistributedModule))),
            null, It.Is<CancellationToken>(token => token.CanBeCanceled)), Times.Once());
        scheduler.Verify(
            s => s.MarkModuleCompleted(typeof(DistributedModule), false, null, ModuleStatus.Canceled),
            Times.Once());
    }

    [Test]
    [Timeout(30_000)]
    public async Task Publish_Failure_Completes_Module_Result(
        CancellationToken testCancellation)
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        scheduler.Setup(s => s.CancelPendingModules())
            .Returns([]);

        var publishException = new InvalidOperationException("Broker unavailable");
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(
                It.IsAny<ModuleAssignment>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(publishException);
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            applicationStopping: testCancellation);

        await executor.ExecuteAsync([module])
            .WaitAsync(testCancellation);
        var resultTask = ((IInternalModule) module).ResultTask;
        await Assert.That(resultTask.IsCompletedSuccessfully).IsTrue();
        var moduleResult = await resultTask;

        await Assert.That(moduleResult).IsNotNull();
        await Assert.That(moduleResult!.ExceptionOrDefault)
            .IsSameReferenceAs(publishException);
        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule)))
            .IsSameReferenceAs(moduleResult);
        coordinator.Verify(
            c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()),
            Times.Never());
        scheduler.Verify(
            s => s.MarkModuleCompleted(typeof(DistributedModule), false, publishException, ModuleStatus.Failed),
            Times.Once());
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    [Timeout(5_000)]
    public async Task Oversized_Combined_Result_Deadline_Fails_Before_Publishing(
        int retryCount,
        CancellationToken testCancellation)
    {
        var module = new DistributedModule();
        var moduleType = typeof(DistributedModule);
        var scheduler = CreateMockScheduler(new ModuleState(module, moduleType));
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            pipelineOptions: new PipelineOptions
            {
                DefaultModuleTimeout = TimeSpan.FromDays(30),
                DefaultRetryCount = retryCount,
            },
            applicationStopping: testCancellation);

        await executor.ExecuteAsync([module]).WaitAsync(testCancellation);

        var result = resultRegistry.GetResult(moduleType);
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Status).IsEqualTo(ModuleStatus.Failed);
        await Assert.That(result.ExceptionOrDefault!.Message).Contains("Distributed.ModuleResultTimeout");
        coordinator.Verify(
            c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Test]
    [Timeout(5_000)]
    public async Task Publish_Timeout_Completes_Module_Result(
        CancellationToken testCancellation)
    {
        var module = new ShortTimeoutDistributedModule();
        var moduleState = new ModuleState(module, typeof(ShortTimeoutDistributedModule));
        var scheduler = CreateMockScheduler(moduleState);

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(
                It.IsAny<ModuleAssignment>(),
                It.IsAny<CancellationToken>()))
            .Returns<ModuleAssignment, CancellationToken>(
                (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.BroadcastCancellationAsync(It.IsAny<DistributedCancellationReason>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: new DistributedOptions { ModuleResultTimeout = TimeSpan.FromMilliseconds(200) },
            applicationStopping: CancellationToken.None);

        await executor.ExecuteAsync([module])
            .WaitAsync(TimeSpan.FromSeconds(3), testCancellation);
        var moduleResult = await ((IInternalModule) module).ResultTask
            .WaitAsync(TimeSpan.FromSeconds(1), testCancellation);

        await Assert.That(moduleResult.ExceptionOrDefault)
            .IsTypeOf<TimeoutException>();
        await Assert.That(resultRegistry.GetResult(typeof(ShortTimeoutDistributedModule)))
            .IsSameReferenceAs(moduleResult);
        coordinator.Verify(
            c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()),
            Times.Never());
        scheduler.Verify(
            s => s.MarkModuleCompleted(typeof(ShortTimeoutDistributedModule), false, null, ModuleStatus.TimedOut),
            Times.Once());
        coordinator.Verify(
            c => c.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed, CancellationToken.None),
            Times.Once());
    }

    [Test]
    public async Task Distributed_Module_Failure_Marks_Scheduler_With_Success_False()
    {
        // Arrange
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);

        var executor = CreateExecutor(scheduler,
            coordinator: noDequeue,
            resultCollector: resultCollector);

        // Simulate worker failure (properly-typed so serializer accepts it)
        var failureResult = CreateTypedFailureResult(module, new Exception("Failed"));
        var serialized = serializer.Serialize(failureResult, ModuleId.FromType(typeof(DistributedModule)), WorkerId.FromInstanceIndex(1));
        // Act
        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        // Assert
        scheduler.Verify(s => s.MarkModuleCompleted(typeof(DistributedModule), false, null, null), Times.Once());
    }

    // =================================================================
    // Module Type Registration
    // =================================================================

    [Test]
    public async Task Executor_Registers_All_Module_Types_In_TypeRegistry()
    {
        // Arrange
        var moduleA = new DistributedModule();
        var moduleB = new AnotherDistributedModule();
        var stateA = new ModuleState(moduleA, typeof(DistributedModule));
        var stateB = new ModuleState(moduleB, typeof(AnotherDistributedModule));

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var scheduler = CreateMockScheduler(stateA, stateB);
        var typeRegistry = new ModuleTypeRegistry();
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);

        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);
        var factory = new Mock<IModuleSchedulerFactory>();
        factory.Setup(f => f.Create()).Returns(scheduler.Object);
        var regEventExecutor = new Mock<IRegistrationEventExecutor>();
        regEventExecutor.Setup(r => r.InvokeRegistrationEventsAsync(It.IsAny<IEnumerable<IModule>>()))
            .Returns(Task.CompletedTask);
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator.Object, typeRegistry, resultRegistry);
        var moduleRunner = new Mock<IModuleRunner>();

        var executor = new DistributedModuleExecutor(
            lifetime.Object, factory.Object, moduleRunner.Object, Mock.Of<IAlwaysRunHandler>(), regEventExecutor.Object,
            coordinator.Object, coordinator.Object, publisher, resultCollector, typeRegistry, serializer,
            resultRegistry, NewResultRegistrar(resultRegistry), NewDependencyRegistry(), NewMetadataRegistry(),
            Microsoft.Extensions.Options.Options.Create(new DistributedOptions()),
            NewParallelLimitProvider(),
            NewModuleLoggerScopeFactory(),
            null, NullLogger<DistributedModuleExecutor>.Instance);

        // Act
        await executor.ExecuteAsync([moduleA, moduleB]);

        // Assert - both types are registered and resolvable
        var resolvedA = typeRegistry.Resolve(ModuleId.FromType(typeof(DistributedModule)));
        var resolvedB = typeRegistry.Resolve(ModuleId.FromType(typeof(AnotherDistributedModule)));
        await Assert.That(resolvedA).IsNotNull();
        await Assert.That(resolvedB).IsNotNull();
    }

    // =================================================================
    // Worker Readiness Barrier Tests
    // =================================================================

    [Test]
    public async Task Executor_Distributes_Work_Before_Worker_Registers()
    {
        // Arrange: configure 2 total instances (1 master + 1 worker)
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);
        var resultRegistry = new ModuleResultRegistry();

        // Above DefaultTestTimeout so a regressed worker gate fails on the guard instead of
        // falling through to dispatch first.
        var distributedOptions = new DistributedOptions { TotalInstances = 2, WorkerRegistrationTimeout = TimeSpan.FromMinutes(1) };

        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);
        var factory = new Mock<IModuleSchedulerFactory>();
        factory.Setup(f => f.Create()).Returns(scheduler.Object);
        var regEventExecutor = new Mock<IRegistrationEventExecutor>();
        regEventExecutor.Setup(r => r.InvokeRegistrationEventsAsync(It.IsAny<IEnumerable<IModule>>()))
            .Returns(Task.CompletedTask);
        var moduleRunner = new Mock<IModuleRunner>();
        var publisher = new DistributedWorkPublisher(noDequeue, typeRegistry, resultRegistry);

        var executor = new DistributedModuleExecutor(
            lifetime.Object, factory.Object, moduleRunner.Object, Mock.Of<IAlwaysRunHandler>(), regEventExecutor.Object,
            noDequeue, noDequeue, publisher, resultCollector, typeRegistry, serializer,
            resultRegistry, NewResultRegistrar(resultRegistry), NewDependencyRegistry(), NewMetadataRegistry(),
            Microsoft.Extensions.Options.Options.Create(distributedOptions),
            NewParallelLimitProvider(),
            NewModuleLoggerScopeFactory(),
            null, NullLogger<DistributedModuleExecutor>.Instance);

        // Act
        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        var workers = await coordinator.GetRegisteredWorkersAsync(CancellationToken.None);
        var successResult = CreateSuccessResult(new SimpleResult { Message = "ok" }, "DistributedModule");
        var serialized = serializer.Serialize(
            successResult,
            ModuleId.FromType(typeof(DistributedModule)),
            WorkerId.FromInstanceIndex(1));
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        // Assert - result collection started while no external workers were registered.
        var registeredResult = resultRegistry.GetResult(typeof(DistributedModule));
        using (Assert.Multiple())
        {
            await Assert.That(workers).IsEmpty();
            await Assert.That(registeredResult).IsNotNull();
            await Assert.That(registeredResult!.Status).IsEqualTo(ModuleStatus.Succeeded);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Executor_Waits_For_Configured_Minimum_Worker_Count(bool hasFilteredModule)
    {
        var module = new DistributedModule();
        var moduleState = new ModuleState(module, typeof(DistributedModule));
        var scheduler = CreateMockScheduler(moduleState);
        var coordinator = new InMemoryDistributedCoordinator();
        var noDequeue = new ResultTrackingCoordinator(coordinator);
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        IModule[] registeredModules = hasFilteredModule
            ? [module, new AnotherDistributedModule()]
            : [module];
        foreach (var registered in registeredModules)
        {
            typeRegistry.Register(registered.GetType());
        }

        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(noDequeue, serializer);
        var resultRegistry = new ModuleResultRegistry();
        var options = new DistributedOptions
        {
            TotalInstances = 2,
            MinimumWorkerCount = 1,

            // Above DefaultTestTimeout so a regressed worker gate fails on the guard instead of
            // falling through to dispatch first.
            WorkerRegistrationTimeout = TimeSpan.FromMinutes(1),
        };

        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: noDequeue,
            resultCollector: resultCollector,
            distributedOptions: options,
            registeredModules: registeredModules);

        var executionTask = executor.ExecuteAsync([module]);
        await noDequeue.WorkerQueryStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await Assert.That(noDequeue.ResultWaitStarted.Task.IsCompleted).IsFalse();

        await coordinator.RegisterWorkerAsync(
            new WorkerRegistration { WorkerId = WorkerId.FromInstanceIndex(1), Capabilities = [], RegisteredAt = DateTimeOffset.UtcNow, PipelineSchemaVersion = typeRegistry.GetPipelineSchemaVersion() },
            CancellationToken.None);
        noDequeue.ReleaseWorkerQuery();
        await noDequeue.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
        var successResult = CreateSuccessResult(new SimpleResult { Message = "ok" }, "DistributedModule");
        var serialized = serializer.Serialize(
            successResult,
            ModuleId.FromType(typeof(DistributedModule)),

            WorkerId.FromInstanceIndex(1));
        await coordinator.PublishResultAsync(serialized, lease: null, CancellationToken.None);
        await executionTask;

        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule))?.Status)
            .IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(15_000)]
    public async Task Executor_Minimum_Worker_Count_Excludes_Final_Workers(
        bool replacementRegisters, CancellationToken testCancellation)
    {
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(DistributedModule)));
        var coordinator = new InMemoryDistributedCoordinator();
        var finishedWorker = WorkerId.FromInstanceIndex(1);
        var registration = new WorkerRegistration
        {
            WorkerId = finishedWorker,
            Capabilities = [],
            RegisteredAt = DateTimeOffset.UtcNow,
            PipelineSchemaVersion = CreateSchema(typeof(DistributedModule)),
        };
        await coordinator.RegisterWorkerAsync(registration, testCancellation);
        await coordinator.SendHeartbeatAsync(new WorkerStatus
        {
            WorkerId = finishedWorker,
            IsFinal = true,
            UnattributedCommandCount = 7,
        }, testCancellation);

        var secondSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryCount = 0;
        var tracking = new ResultTrackingCoordinator(coordinator, afterWorkerSnapshot: async cancellationToken =>
        {
            if (replacementRegisters && Interlocked.Increment(ref queryCount) == 2)
            {
                secondSnapshot.TrySetResult();
                await releaseSnapshot.Task.WaitAsync(cancellationToken);
            }
        });
        tracking.ReleaseWorkerQuery();
        var logger = new Mock<ILogger<DistributedModuleExecutor>>();
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(scheduler,
            coordinator: tracking,
            resultRegistry: resultRegistry,
            executorLogger: logger.Object,
            distributedOptions: new DistributedOptions
            {
                TotalInstances = 2,
                MinimumWorkerCount = 1,
                WorkerRegistrationTimeout = replacementRegisters
                    ? TimeSpan.FromMinutes(1)
                    : TimeSpan.FromMilliseconds(100),
            });
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);
        var execution = executor.ExecuteAsync([module], new Dictionary<Type, TimeSpan>(),
            new ExecutionBackendContext(resultRegistry), executionCancellation.Token);
        try
        {
            if (replacementRegisters)
            {
                // A second poll proves the final registration was processed without opening the barrier.
                var nextStep = await Task.WhenAny(secondSnapshot.Task, tracking.ResultWaitStarted.Task)
                    .WaitAsync(testCancellation);
                await Assert.That(nextStep).IsEqualTo(secondSnapshot.Task);
                await Assert.That(tracking.ResultWaitStarted.Task.IsCompleted).IsFalse();
                await coordinator.RegisterWorkerAsync(registration with
                {
                    WorkerId = WorkerId.FromInstanceIndex(2),
                }, testCancellation);
                releaseSnapshot.TrySetResult();
            }

            await tracking.ResultWaitStarted.Task.WaitAsync(testCancellation);
            var typeRegistry = new ModuleTypeRegistry();
            typeRegistry.Register(typeof(DistributedModule));
            var serializer = new ModuleResultSerializer(typeRegistry);
            await coordinator.PublishResultAsync(serializer.Serialize(
                CreateSuccessResult(new SimpleResult(), nameof(DistributedModule)),
                ModuleId.FromType(typeof(DistributedModule)), WorkerId.FromInstanceIndex(0)), lease: null, testCancellation);
            await execution.WaitAsync(testCancellation);

            logger.Verify(log => log.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state!.ToString()!.Contains("0/1 required worker(s) registered")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                replacementRegisters ? Times.Never() : Times.Once());
            await Assert.That(resultRegistry.GetResult(typeof(DistributedModule))?.Status)
                .IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That((await coordinator.GetRegisteredWorkersAsync(testCancellation)).Count)
                .IsEqualTo(replacementRegisters ? 2 : 1);
            await Assert.That((await coordinator.GetWorkerStatusesAsync(testCancellation))
                .Single(status => status.WorkerId == finishedWorker).UnattributedCommandCount).IsEqualTo(7);
        }
        finally
        {
            await executionCancellation.CancelAsync();
            releaseSnapshot.TrySetResult();
            try
            {
                await execution;
            }
            catch (OperationCanceledException) when (executionCancellation.IsCancellationRequested)
            {
            }
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task Executor_Skips_Worker_Wait_When_No_Workers_Are_Expected(int totalInstances)
    {
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(DistributedModule)));
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var distributedOptions = new DistributedOptions { TotalInstances = totalInstances };
        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        coordinator.Setup(c => c.WaitForResultAsync(
                ModuleId.FromType(typeof(DistributedModule)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(serializer.Serialize(
                CreateSuccessResult(new SimpleResult(), nameof(DistributedModule)),
                ModuleId.FromType(typeof(DistributedModule)),

                workerId: WorkerId.FromInstanceIndex(0)));

        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: distributedOptions);

        await executor.ExecuteAsync([module]);

        coordinator.Verify(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()), Times.Never());
        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule))?.Status)
            .IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    [Arguments(0L)]
    [Arguments(TimeSpan.TicksPerMinute)]
    [Arguments(long.MaxValue)]
    [Timeout(5_000)]
    public async Task Initial_Routing_Fails_Immediately_When_All_Expected_Workers_Lack_The_Capability(
        long registrationTimeoutTicks,
        CancellationToken cancellationToken)
    {
        var module = new GpuOnlyModule();
        var resultRegistry = new ModuleResultRegistry();
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WorkerRegistration
            {
                WorkerId = WorkerId.FromInstanceIndex(1),
                Capabilities = [],
                RegisteredAt = DateTimeOffset.UtcNow,
                PipelineSchemaVersion = CreateSchema(typeof(GpuOnlyModule)),
            }]);
        coordinator.Setup(c => c.GetWorkerStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var executor = CreateExecutor(
            CreateMockScheduler(new ModuleState(module, typeof(GpuOnlyModule))),
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: new DistributedOptions
            {
                TotalInstances = 2,
                WorkerRegistrationTimeout = TimeSpan.FromTicks(registrationTimeoutTicks),
            },
            applicationStopping: cancellationToken);

        await executor.ExecuteAsync([module]);

        var result = resultRegistry.GetResult(typeof(GpuOnlyModule));
        await Assert.That(result?.Status).IsEqualTo(ModuleStatus.Failed);
        await Assert.That(result?.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
        await Assert.That(result?.ExceptionOrDefault?.Message).Contains("Registered external workers: 1.");
        coordinator.Verify(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()), Times.Once());
        coordinator.Verify(
            c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Test]
    [Timeout(30_000)]
    public async Task Executor_Fails_Impossible_Capability_After_Registration_Grace(
        CancellationToken cancellationToken)
    {
        var distributedOptions = new DistributedOptions
        {
            TotalInstances = 3,
            WorkerRegistrationTimeout = TimeSpan.FromMilliseconds(100),
        };

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        var registeredWorkers = new List<WorkerRegistration>
        {
            new()
            {
                WorkerId = WorkerId.FromInstanceIndex(1),
                Capabilities = [Capability.Linux],
                RegisteredAt = DateTimeOffset.UtcNow,
                PipelineSchemaVersion = CreateSchema(typeof(GpuOnlyModule)),
            },
        };
        coordinator.Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => registeredWorkers.AsReadOnly());
        coordinator.Setup(c => c.GetWorkerStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var module = new GpuOnlyModule();
        var moduleState = new ModuleState(module, typeof(GpuOnlyModule));
        var scheduler = CreateMockScheduler(moduleState);

        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(GpuOnlyModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        var resultCollector = new DistributedResultCollector(coordinator.Object, serializer);

        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.ApplicationStopping).Returns(cancellationToken);
        var factory = new Mock<IModuleSchedulerFactory>();
        factory.Setup(f => f.Create()).Returns(scheduler.Object);
        var regEventExecutor = new Mock<IRegistrationEventExecutor>();
        regEventExecutor.Setup(r => r.InvokeRegistrationEventsAsync(It.IsAny<IEnumerable<IModule>>()))
            .Returns(Task.CompletedTask);
        var moduleRunner = new Mock<IModuleRunner>();
        var resultRegistry = new ModuleResultRegistry();
        var publisher = new DistributedWorkPublisher(coordinator.Object, typeRegistry, resultRegistry);

        var executor = new DistributedModuleExecutor(
            lifetime.Object, factory.Object, moduleRunner.Object, Mock.Of<IAlwaysRunHandler>(), regEventExecutor.Object,
            coordinator.Object, coordinator.Object, publisher, resultCollector, typeRegistry, serializer,
            resultRegistry, NewResultRegistrar(resultRegistry), NewDependencyRegistry(), NewMetadataRegistry(),
            Microsoft.Extensions.Options.Options.Create(distributedOptions),
            NewParallelLimitProvider(),
            NewModuleLoggerScopeFactory(),
            null, NullLogger<DistributedModuleExecutor>.Instance);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await executor.ExecuteAsync([module]);
        sw.Stop();

        // The route is checked before publishing, so the unroutable module never enters the queue.
        coordinator.Verify(
            c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            Times.Never());
        var result = resultRegistry.GetResult(typeof(GpuOnlyModule));
        using (Assert.Multiple())
        {
            await Assert.That(sw.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50));
            await Assert.That(result?.Status).IsEqualTo(ModuleStatus.Failed);
            await Assert.That(result?.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
            await Assert.That(result?.ExceptionOrDefault?.Message).Contains("gpu");
        }

        coordinator.Verify(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce());
        coordinator.Verify(
            c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Timeout(30_000)]
    public async Task Initial_Routing_Excludes_Finished_Workers(
        bool finishedWorkerIsCapable,
        bool replacementArrives,
        CancellationToken cancellationToken)
    {
        var options = new DistributedOptions
        {
            TotalInstances = 2,
            WorkerRegistrationTimeout = TimeSpan.FromSeconds(1),
        };
        var finishedWorker = new WorkerRegistration
        {
            WorkerId = WorkerId.FromInstanceIndex(1),
            Capabilities = finishedWorkerIsCapable ? [Capability.Gpu] : [],
            RegisteredAt = DateTimeOffset.UtcNow,
            PipelineSchemaVersion = CreateSchema(typeof(GpuOnlyModule)),
        };
        var replacement = finishedWorker with
        {
            WorkerId = WorkerId.FromInstanceIndex(2),
            Capabilities = [Capability.Gpu],
        };
        var registrationQueries = 0;
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref registrationQueries) > 1 && replacementArrives
                ? [finishedWorker, replacement]
                : [finishedWorker]);
        coordinator.Setup(c => c.GetWorkerStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WorkerStatus { WorkerId = finishedWorker.WorkerId, IsFinal = true }]);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var typeRegistry = new ModuleTypeRegistry();
        typeRegistry.Register(typeof(GpuOnlyModule));
        var serializer = new ModuleResultSerializer(typeRegistry);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(serializer.Serialize(
                CreateSuccessResult("gpu done", nameof(GpuOnlyModule)),
                ModuleId.FromType(typeof(GpuOnlyModule)),
                replacement.WorkerId));

        var module = new GpuOnlyModule();
        var resultRegistry = new ModuleResultRegistry();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(GpuOnlyModule)));
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: options,
            applicationStopping: cancellationToken);

        await executor.ExecuteAsync([module]);

        var result = resultRegistry.GetResult(typeof(GpuOnlyModule));
        await Assert.That(result?.Status).IsEqualTo(replacementArrives ? ModuleStatus.Succeeded : ModuleStatus.Failed);
        if (!replacementArrives)
        {
            await Assert.That(result?.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
            await Assert.That(result?.ExceptionOrDefault?.Message).Contains("Registered external workers: 0.");
        }

        // A finished registration must neither provide a route nor fill the expected worker count.
        coordinator.Verify(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()), Times.AtLeast(2));
        coordinator.Verify(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            replacementArrives ? Times.Once() : Times.Never());
        coordinator.Verify(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()),
            replacementArrives ? Times.Once() : Times.Never());
    }

    [Test]
    [Timeout(5_000)]
    public async Task Capability_Routing_Grace_Is_Not_Limited_By_Module_Timeout(
        CancellationToken cancellationToken)
    {
        var options = new DistributedOptions
        {
            TotalInstances = 2,
            WorkerRegistrationTimeout = TimeSpan.FromMilliseconds(150),
        };
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        coordinator.Setup(c => c.GetWorkerStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var module = new ShortTimeoutGpuOnlyModule();
        var resultRegistry = new ModuleResultRegistry();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(ShortTimeoutGpuOnlyModule)));
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: options,
            applicationStopping: cancellationToken);

        await executor.ExecuteAsync([module]);

        var result = resultRegistry.GetResult(typeof(ShortTimeoutGpuOnlyModule));
        using (Assert.Multiple())
        {
            await Assert.That(result?.Status).IsEqualTo(ModuleStatus.Failed);
            await Assert.That(result?.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
        }

        coordinator.Verify(
            c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Test]
    [Timeout(30_000)]
    public async Task Capability_Routing_Does_Not_Restart_The_Registration_Window_For_A_Late_Assignment(
        CancellationToken cancellationToken)
    {
        var options = new DistributedOptions
        {
            TotalInstances = 2,
            WorkerRegistrationTimeout = TimeSpan.FromMilliseconds(300),
        };
        var registrationQueryCount = 0;
        IReadOnlyList<WorkerRegistration> capableWorkers =
        [
            new WorkerRegistration { WorkerId = WorkerId.FromInstanceIndex(1), Capabilities = [Capability.Gpu], RegisteredAt = DateTimeOffset.UtcNow, PipelineSchemaVersion = CreateSchema(typeof(GpuOnlyModule)) },
        ];
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref registrationQueryCount) == 1
                ? []
                : capableWorkers);
        coordinator.Setup(c => c.GetWorkerStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // The assignment becomes ready only after the registration window that opened at master start.
        var conditionHandler = new Mock<IModuleConditionHandler>();
        conditionHandler.Setup(handler => handler.PrepareExecutionRoutingAsync(
                It.IsAny<IModule>(),
                It.IsAny<CancellationToken>()))
            .Returns(async () => await Task.Delay(
                options.WorkerRegistrationTimeout + TimeSpan.FromMilliseconds(50),
                cancellationToken));
        var module = new GpuOnlyModule();
        var resultRegistry = new ModuleResultRegistry();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(GpuOnlyModule)));
        var executor = CreateExecutor(
            scheduler,
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: options,
            applicationStopping: cancellationToken,
            conditionHandler: conditionHandler.Object);

        await executor.ExecuteAsync([module]);

        // The expired window fails the route on the first check instead of waiting for a later worker.
        var result = resultRegistry.GetResult(typeof(GpuOnlyModule));
        await Assert.That(result?.Status).IsEqualTo(ModuleStatus.Failed);
        await Assert.That(result?.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
        coordinator.Verify(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()), Times.Once());
        coordinator.Verify(
            c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Test]
    [Timeout(30_000)]
    public async Task Capability_Routing_Shares_The_Expired_Minimum_Worker_Registration_Window(
        CancellationToken cancellationToken)
    {
        var options = new DistributedOptions
        {
            TotalInstances = 2,
            MinimumWorkerCount = 1,
            WorkerRegistrationTimeout = TimeSpan.FromSeconds(1),
        };
        var registrationQueryCount = 0;
        var queriesWhenStartupWaitExpired = -1;
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref registrationQueryCount);
                return [];
            });
        coordinator.Setup(c => c.GetWorkerStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var logger = new Mock<ILogger<DistributedModuleExecutor>>();
        logger.Setup(log => log.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state!.ToString()!.Contains("Worker registration timeout")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(() => Volatile.Write(ref queriesWhenStartupWaitExpired, Volatile.Read(ref registrationQueryCount)));

        var module = new GpuOnlyModule();
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            CreateMockScheduler(new ModuleState(module, typeof(GpuOnlyModule))),
            resultRegistry: resultRegistry,
            coordinator: coordinator.Object,
            distributedOptions: options,
            applicationStopping: cancellationToken,
            executorLogger: logger.Object);

        await executor.ExecuteAsync([module]);

        var result = resultRegistry.GetResult(typeof(GpuOnlyModule));
        await Assert.That(result?.Status).IsEqualTo(ModuleStatus.Failed);
        await Assert.That(result?.ExceptionOrDefault).IsTypeOf<DistributedRoutingException>();
        await Assert.That(queriesWhenStartupWaitExpired).IsGreaterThan(0);

        // After the startup wait expires, the routing check looks once and fails rather than polling
        // through a second full WorkerRegistrationTimeout.
        await Assert.That(registrationQueryCount - queriesWhenStartupWaitExpired).IsEqualTo(1);
        coordinator.Verify(
            c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Test]
    [Timeout(5_000)]
    public async Task Executor_Creates_Ready_Assignments_Concurrently(
        CancellationToken cancellationToken)
    {
        var first = new DistributedModule();
        var second = new AnotherDistributedModule();
        var scheduler = CreateMockScheduler(
            new ModuleState(first, typeof(DistributedModule)),
            new ModuleState(second, typeof(AnotherDistributedModule)));
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conditionHandler = new Mock<IModuleConditionHandler>();
        conditionHandler
            .Setup(handler => handler.PrepareExecutionRoutingAsync(
                It.IsAny<IModule>(),
                It.IsAny<CancellationToken>()))
            .Returns<IModule, CancellationToken>(async (module, token) =>
            {
                if (ReferenceEquals(module, first))
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.WaitAsync(token);
                }
                else
                {
                    secondStarted.TrySetResult();
                }
            });

        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(c => c.EnqueueModuleAsync(It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(c => c.DequeueModuleAsync(It.IsAny<WorkerId>(), It.IsAny<IReadOnlySet<Capability>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleLease?) null);
        coordinator.Setup(c => c.WaitForResultAsync(It.IsAny<ModuleId>(), It.IsAny<CancellationToken>()))
            .Returns<ModuleId, CancellationToken>(async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Unreachable");
            });
        coordinator.Setup(c => c.SignalCompletionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var applicationStopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var executor = CreateExecutor(
            scheduler,
            coordinator: coordinator.Object,
            applicationStopping: applicationStopping.Token,
            conditionHandler: conditionHandler.Object);

        var executionTask = executor.ExecuteAsync([first, second]);
        await firstStarted.Task.WaitAsync(cancellationToken);
        await secondStarted.Task.WaitAsync(cancellationToken);
        releaseFirst.TrySetResult();
        await applicationStopping.CancelAsync();
        await executionTask;

        conditionHandler.Verify(handler => handler.PrepareExecutionRoutingAsync(
            It.IsAny<IModule>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
    [Test]
    [Arguments("")]
    [Arguments("another-build")]
    public async Task Registration_Schema_Mismatch_Fails_Before_Dispatch(string schema)
    {
        var module = new DistributedModule();
        var scheduler = CreateMockScheduler(new ModuleState(module, typeof(DistributedModule)));
        var coordinator = new Mock<IDistributedMasterCoordinator>();
        coordinator.Setup(instance => instance.GetRegisteredWorkersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WorkerRegistration { WorkerId = WorkerId.FromInstanceIndex(1), Capabilities = [], RegisteredAt = DateTimeOffset.UtcNow, PipelineSchemaVersion = schema }]);
        var executor = CreateExecutor(scheduler, coordinator: coordinator.Object,
            distributedOptions: new DistributedOptions { TotalInstances = 2, MinimumWorkerCount = 1 });

        var failure = await Assert.That(async () => { await executor.ExecuteAsync([module]); })
            .Throws<PipelineSchemaMismatchException>();
        await Assert.That(failure!.Message).Contains("worker instance-1 schema");
        coordinator.Verify(instance => instance.EnqueueModuleAsync(
            It.IsAny<ModuleAssignment>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Test]
    public async Task Executor_Does_Not_Count_Finished_Workers_Toward_The_Startup_Barrier()
    {
        var module = new DistributedModule();
        var coordinator = new InMemoryDistributedCoordinator();
        var secondSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryCount = 0;
        var tracking = new ResultTrackingCoordinator(coordinator, afterWorkerSnapshot: async token =>
        {
            if (Interlocked.Increment(ref queryCount) == 2)
            {
                secondSnapshot.TrySetResult();
                await releaseSnapshot.Task.WaitAsync(token);
            }
        });
        tracking.ReleaseWorkerQuery();
        var registry = new ModuleTypeRegistry();
        registry.Register(typeof(DistributedModule));
        var serializer = new ModuleResultSerializer(registry);
        var finished = new WorkerRegistration
        {
            WorkerId = WorkerId.FromInstanceIndex(1),
            Capabilities = [],
            RegisteredAt = DateTimeOffset.UtcNow,
            PipelineSchemaVersion = registry.GetPipelineSchemaVersion(),
        };
        await coordinator.RegisterWorkerAsync(finished, CancellationToken.None);
        await coordinator.SendHeartbeatAsync(new WorkerStatus { WorkerId = finished.WorkerId, IsFinal = true }, CancellationToken.None);
        var resultRegistry = new ModuleResultRegistry();
        var executor = CreateExecutor(
            CreateMockScheduler(new ModuleState(module, typeof(DistributedModule))),
            coordinator: tracking,
            resultRegistry: resultRegistry,
            resultCollector: new DistributedResultCollector(tracking, serializer),
            distributedOptions: new DistributedOptions
            {
                TotalInstances = 3,
                MinimumWorkerCount = 1,
                WorkerRegistrationTimeout = TimeSpan.FromMinutes(1),
            });

        var execution = executor.ExecuteAsync([module]);
        try
        {
            // The barrier must query again instead of distributing work to a departed worker.
            var next = await Task.WhenAny(secondSnapshot.Task, tracking.ResultWaitStarted.Task)
                .WaitAsync(TestHostSettings.DefaultTestTimeout);
            await Assert.That(next).IsSameReferenceAs(secondSnapshot.Task);
        }
        finally
        {
            await coordinator.RegisterWorkerAsync(finished with { WorkerId = WorkerId.FromInstanceIndex(2) }, CancellationToken.None);
            releaseSnapshot.TrySetResult();
            await tracking.ResultWaitStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
            await coordinator.PublishResultAsync(serializer.Serialize(
                CreateSuccessResult(new SimpleResult { Message = "ok" }, nameof(DistributedModule)),
                ModuleId.FromType(typeof(DistributedModule)), WorkerId.FromInstanceIndex(2)), null, CancellationToken.None);
            await execution.WaitAsync(TestHostSettings.DefaultTestTimeout);
        }

        await Assert.That(resultRegistry.GetResult(typeof(DistributedModule))?.Status).IsEqualTo(ModuleStatus.Succeeded);
    }

    private static string CreateSchema(params Type[] moduleTypes)
    {
        var registry = new ModuleTypeRegistry();
        foreach (var moduleType in moduleTypes)
        {
            registry.Register(moduleType);
        }

        return registry.GetPipelineSchemaVersion();
    }
}
