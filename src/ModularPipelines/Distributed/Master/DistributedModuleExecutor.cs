using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Caching;
using ModularPipelines.Distributed.Artifacts;
using ModularPipelines.Distributed.Serialization;
using ModularPipelines.Distributed.Worker;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Attributes;
using ModularPipelines.Engine.Dependencies;
using ModularPipelines.Engine.Execution;
using ModularPipelines.Engine.Executors;
using ModularPipelines.Exceptions;
using ModularPipelines.FileSystem;
using ModularPipelines.Helpers;
using ModularPipelines.Logging;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.Validation;

namespace ModularPipelines.Distributed.Master;

internal class DistributedModuleExecutor(
    IHostApplicationLifetime lifetime,
    IModuleSchedulerFactory schedulerFactory,
    IModuleRunner moduleRunner,
    IAlwaysRunHandler alwaysRunHandler,
    IRegistrationEventExecutor registrationEventExecutor,
    IDistributedMasterCoordinator masterCoordinator,
    IDistributedWorkerCoordinator workerCoordinator,
    DistributedWorkPublisher publisher,
    DistributedResultCollector resultCollector,
    ModuleTypeRegistry typeRegistry,
    ModuleResultSerializer serializer,
    IModuleResultRegistry resultRegistry,
    IModuleResultRegistrar resultRegistrar,
    IModuleDependencyRegistry dependencyRegistry,
    IModuleMetadataRegistry metadataRegistry,
    IOptions<DistributedOptions> options,
    IParallelLimitProvider parallelLimitProvider,
    IServiceScopeFactory serviceScopeFactory,
    ArtifactLifecycleManager? artifactLifecycleManager,
    ILogger<DistributedModuleExecutor> logger,
    IModuleCacheResultRepository? cacheResultRepository = null,
    IOptions<PipelineOptions>? pipelineOptions = null,
    DistributedCacheHitTracker? cacheHitTracker = null,
    IEnumerable<IModule>? registeredModules = null,
    LocalCapabilityRegistry? localCapabilities = null,
    IMetricsCollector? metricsCollector = null,
    AcceptedArtifactRegistry? acceptedArtifacts = null,
    IExecutionLocationContext? executionLocationContext = null) : IExecutionBackend
{
    private readonly IReadOnlyList<IModule> _registeredModules = registeredModules?.ToArray() ?? [];

    private static readonly TimeSpan WorkerRegistrationPollInterval = TimeSpan.FromMilliseconds(250);

    // Modules the coordinator is executing itself, mapped to that execution's completion.
    private readonly ConcurrentDictionary<IModule, Task> _localExecutions = new();

    private readonly IHostApplicationLifetime _lifetime = lifetime;
    private readonly IModuleSchedulerFactory _schedulerFactory = schedulerFactory;
    private readonly IAlwaysRunHandler _alwaysRunHandler = alwaysRunHandler;
    private readonly IRegistrationEventExecutor _registrationEventExecutor = registrationEventExecutor;
    private readonly IDistributedMasterCoordinator _masterCoordinator = masterCoordinator;
    private readonly IDistributedWorkerCoordinator _workerCoordinator = workerCoordinator;
    private readonly DistributedWorkPublisher _publisher = publisher;
    private readonly DistributedResultCollector _resultCollector = resultCollector;
    private readonly ModuleTypeRegistry _typeRegistry = typeRegistry;
    private readonly ModuleResultSerializer _serializer = serializer;
    private readonly IModuleResultRegistry _resultRegistry = resultRegistry;
    private readonly IModuleResultRegistrar _resultRegistrar = resultRegistrar;
    private readonly IModuleDependencyRegistry _dependencyRegistry = dependencyRegistry;
    private readonly IModuleMetadataRegistry _metadataRegistry = metadataRegistry;
    private readonly IOptions<DistributedOptions> _options = options;
    private readonly IParallelLimitProvider _parallelLimitProvider = parallelLimitProvider;
    private readonly IServiceScopeFactory _serviceScopeFactory = serviceScopeFactory;
    private readonly ArtifactLifecycleManager? _artifactLifecycleManager = artifactLifecycleManager;
    private readonly ILogger<DistributedModuleExecutor> _logger = logger;
    private readonly IModuleCacheResultRepository? _cacheResultRepository = cacheResultRepository;
    private readonly IOptions<PipelineOptions>? _pipelineOptions = pipelineOptions;
    private readonly DistributedCacheHitTracker _cacheHitTracker = cacheHitTracker ?? new();
    private readonly IMetricsCollector? _metricsCollector = metricsCollector;
    private readonly AcceptedArtifactRegistry? _acceptedArtifacts = acceptedArtifacts;
    private readonly ConcurrentDictionary<ModuleId, ResultDeadline> _resultDeadlines = new();
    private readonly DistributedAssignmentExecutor _assignmentExecutor = new(
        workerCoordinator,
        typeRegistry,
        serializer,
        moduleRunner,
        resultRegistry,
        dependencyRegistry,
        metadataRegistry,
        serviceScopeFactory,
        artifactLifecycleManager,
        acceptedArtifacts,
        executionLocationContext,
        logger);

    public bool OwnsEntirePlan => true;

    private WorkerId MasterWorkerId => _options.Value.LocalWorkerId;

    private bool IsFailFast => (_pipelineOptions?.Value.FailureMode ?? FailureMode.FailFast) == FailureMode.FailFast;

    public Task<IReadOnlyList<IModuleResult>> ExecuteAsync(
        ExecutionBackendRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteAsync(
            request.Modules,
            request.GetEstimatedDurationsByType(),
            request.Context,
            cancellationToken);
    }

    internal async Task<IReadOnlyList<IModuleResult>> ExecuteAsync(
        IReadOnlyList<IModule> modules,
        IReadOnlyDictionary<Type, TimeSpan> estimatedDurations,
        IExecutionBackendContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(estimatedDurations);
        ArgumentNullException.ThrowIfNull(context);

        if (modules.Count == 0)
        {
            return [];
        }

        var workerMaxConcurrency = DistributedWorkerPool.GetMaxConcurrency(
            _parallelLimitProvider,
            _options.Value);

        // Compare the registered pipeline on every process, even when execution selects a subset.
        foreach (var module in _registeredModules.Concat(modules))
        {
            _typeRegistry.Register(module.GetType());
        }

        // Build O(1) lookup for module resolution
        var moduleLookup = DependencyResultApplicator.BuildModuleLookup(modules);

        // Invoke registration events before dependency resolution
        await _registrationEventExecutor.InvokeRegistrationEventsAsync(modules, CancellationToken.None).ConfigureAwait(false);

        // Revalidate the runnable set now that registration-event dependencies are populated, so
        // missing/self/cyclic dependencies (including ones added via AddDependency) fail fast here
        // rather than the master hanging or failing late. Mirrors the standalone ModuleExecutor.
        ModuleDependencyValidator.Validate(
            modules,
            _dependencyRegistry,
            _metadataRegistry,
            UsedHistoryModuleSchedulerInitializer.GetPrecompletedModuleTypes(modules, _resultRegistry));

        using var terminalResults = new TerminalResultPublisher(this);
        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetime.ApplicationStopping,
            cancellationToken,
            terminalResults.FailureToken);
        IModuleScheduler? scheduler = null;
        var failureBroadcast = new FailureBroadcast(this);
        var canceledResultPublications = new ConcurrentBag<Task>();
        try
        {
            // Wait for workers to register before distributing work. Keep this inside the
            // shutdown scope so cancellation or coordinator failure still notifies workers.
            // One registration window covers this startup wait and every later routing check.
            var options = _options.Value;
            var registrationDeadline = GetWorkerRegistrationDeadline(options.WorkerRegistrationTimeout);
            await WaitForMinimumWorkersAsync(registrationDeadline, executionCts.Token)
                .ConfigureAwait(false);
            var masterCapabilities = await LocalCapabilities.GetAsync(
                    localCapabilities,
                    options,
                    executionCts.Token)
                .ConfigureAwait(false);
            var notifyFailureBeforeCleanup = IsFailFast
                && await DistributedFailurePublisher.GetEarlyPublisherAsync(_masterCoordinator, executionCts.Token)
                    .ConfigureAwait(false) is not null;

            scheduler = _schedulerFactory.Create();
            scheduler.InitializeModules(modules, estimatedDurations);
            UsedHistoryModuleSchedulerInitializer.Precomplete(
                modules,
                scheduler,
                _resultRegistry);
            await PublishPrecompletedResultsAsync(modules, executionCts.Token)
                .ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(executionCts.Token);
            using var masterWorkerCts = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetime.ApplicationStopping,
                terminalResults.FailureToken);
            var executionToken = cts.Token;
            using var cancellationRegistration = executionToken.Register(
                () =>
                {
                    var canceledModules = CompleteCanceledModules(scheduler, _resultRegistrar, executionToken);
                    foreach (var module in canceledModules.Where(module => !module.Configuration.AlwaysRun))
                    {
                        var moduleType = module.GetType();
                        // Start publishing in the callback: in-flight AlwaysRun work may already
                        // be waiting for these results while the master waits for that work.
                        canceledResultPublications.Add(terminalResults.TryPublishAsync(
                            _resultRegistry.GetResult(moduleType), moduleType));
                    }
                });

            var schedulerTask = scheduler.RunSchedulerAsync(executionToken);

            // The master participates as a worker, claiming leases from the same queue as external
            // workers, and maintains leases for the whole run.
            var inFlightLeases = new InFlightLeases(_options.Value.WorkerTimeout);
            var masterWorkerTask = RunMasterWorkerLoopAsync(
                moduleLookup,
                masterCapabilities,
                workerMaxConcurrency,
                inFlightLeases,
                executionToken,
                masterWorkerCts.Token);
            var maintenanceTask = RunLeaseMaintenanceAsync(inFlightLeases, masterWorkerCts.Token);

            var plan = new DistributedPlan(
                scheduler, cts, context, failureBroadcast.Request, masterCapabilities, registrationDeadline, modules,
                terminalResults, notifyFailureBeforeCleanup, executionCts.Token);
            var resultTasks = await PublishReadyModulesAsync(plan).ConfigureAwait(false);
            await IgnoreCancellationAsync(Task.WhenAll(resultTasks)).ConfigureAwait(false);
            await FinalizeExecutionAsync(
                    plan,
                    masterWorkerCts,
                    masterWorkerTask,
                    maintenanceTask,
                    schedulerTask,
                    failureBroadcast,
                    executionCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            _lifetime.ApplicationStopping.IsCancellationRequested && !terminalResults.FailureToken.IsCancellationRequested)
        {
            // A host stop during worker registration or capability detection is shutdown,
            // not a pipeline failure. The final notification must retain the Stopped reason.
            terminalResults.ThrowIfFailed();
            throw;
        }
        catch
        {
            failureBroadcast.Request();
            terminalResults.ThrowIfFailed();
            throw;
        }
        finally
        {
            // The registration has been disposed, so its synchronous callback has finished
            // adding publications. Drain them before signaling worker shutdown.
            await Task.WhenAll(canceledResultPublications).ConfigureAwait(false);
            await SignalWorkerShutdownAsync(failureBroadcast).ConfigureAwait(false);
            scheduler?.Dispose();
            foreach (var deadline in _resultDeadlines.Values)
            {
                deadline.Dispose();
            }

            _resultDeadlines.Clear();
        }

        terminalResults.ThrowIfFailed();
        return _resultRegistry.GetCompletedResults(modules);
    }

    internal Task<IReadOnlyList<IModuleResult>> ExecuteAsync(IReadOnlyList<IModule> modules) =>
        ExecuteAsync(modules, new Dictionary<Type, TimeSpan>());

    internal Task<IReadOnlyList<IModuleResult>> ExecuteAsync(
        IReadOnlyList<IModule> modules,
        IReadOnlyDictionary<Type, TimeSpan> estimatedDurations)
    {
        return ExecuteAsync(
            modules,
            estimatedDurations,
            new ExecutionBackendContext(_resultRegistry),
            CancellationToken.None);
    }

    private async Task PublishPrecompletedResultsAsync(
        IReadOnlyList<IModule> modules,
        CancellationToken cancellationToken)
    {
        foreach (var module in modules)
        {
            var moduleType = module.GetType();
            var result = _resultRegistry.GetResult(moduleType);
            if (result?.Status != ModuleStatus.RestoredFromHistory)
            {
                continue;
            }

            await PublishTerminalResultAsync(result, moduleType, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<Task>> PublishReadyModulesAsync(DistributedPlan plan)
    {
        var resultTasks = new List<Task>();
        try
        {
            await foreach (var moduleState in plan.Scheduler.ReadyModules.ReadAllAsync(plan.PipelineCts.Token)
                               .ConfigureAwait(false))
            {
                resultTasks.Add(RestoreOrExecuteDistributedModuleAsync(moduleState, plan));
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }

        return resultTasks;
    }

    private async Task RestoreOrExecuteDistributedModuleAsync(ModuleState moduleState, DistributedPlan plan)
    {
        plan.PipelineCts.Token.ThrowIfCancellationRequested();

        if (GetDependencyFailure(moduleState, plan.Scheduler) is { } dependencyFailure)
        {
            var moduleType = moduleState.ModuleType;
            var result = RegisterFailureResult(
                moduleState.Module, moduleType, dependencyFailure, ModuleStatus.DependencyFailed, plan.Context);
            await CompleteCollectedResultAsync(result, moduleType, plan, dependencyFailure).ConfigureAwait(false);
            await plan.TerminalResults.TryPublishAsync(result, moduleType).ConfigureAwait(false);
            return;
        }

        if (await TryRestoreCachedResultAsync(moduleState, plan.Scheduler, plan.Context, plan.TerminalResults, plan.PipelineCts.Token)
                .ConfigureAwait(false))
        {
            if (IsFailFast && moduleState.Result?.ExceptionOrDefault is not null)
            {
                plan.RequestFailureCancellation();
                await plan.PipelineCts.CancelAsync().ConfigureAwait(false);
            }

            return;
        }

        var collectTask = await TryStartDistributedExecutionAsync(moduleState, plan).ConfigureAwait(false);
        if (collectTask is not null)
        {
            await collectTask.ConfigureAwait(false);
        }
    }

    private DependencyFailedException? GetDependencyFailure(ModuleState moduleState, IModuleScheduler scheduler)
    {
        if (moduleState.Module.Configuration.AlwaysRun)
        {
            return null;
        }

        foreach (var (dependencyType, _) in moduleState.Dependencies)
        {
            if (_resultRegistry.GetResult(dependencyType) is { ExceptionOrDefault: { } exception } result
                && PipelineSummary.IsFailure(result)
                && scheduler.GetModuleState(dependencyType) is { } dependencyState)
            {
                return new DependencyFailedException(exception, dependencyState.Module);
            }
        }

        return null;
    }

    private async Task FinalizeExecutionAsync(
        DistributedPlan plan,
        CancellationTokenSource masterWorkerCts,
        Task masterWorkerTask,
        Task maintenanceTask,
        Task schedulerTask,
        FailureBroadcast failureBroadcast,
        CancellationToken cancellationToken)
    {
        Exception? finalizationException = null;
        try
        {
            var failureCleanup = CompleteFailureCleanupAsync(plan, failureBroadcast, cancellationToken);
            try
            {
                await CompleteAlwaysRunModulesAsync(plan, failureCleanup).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                plan.RequestFailureCancellation();
                finalizationException = exception;
            }

            var cleanupException = await failureCleanup.ConfigureAwait(false);
            if (finalizationException is null)
            {
                finalizationException = cleanupException;
            }
            else if (cleanupException is not null)
            {
                _logger.LogWarning(cleanupException, "Waiting for distributed failure cleanup also failed");
            }

            if (!plan.PendingFailureReservations.IsEmpty && !cancellationToken.IsCancellationRequested)
            {
                await RefreshFailureReportsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            plan.RequestFailureCancellation();
            if (finalizationException is null)
            {
                finalizationException = exception;
            }
            else
            {
                _logger.LogWarning(exception, "Refreshing distributed failure reports also failed");
            }
        }
        finally
        {
            await masterWorkerCts.CancelAsync().ConfigureAwait(false);
        }

        if (!plan.PipelineCts.IsCancellationRequested)
        {
            await plan.PipelineCts.CancelAsync().ConfigureAwait(false);
        }

        await IgnoreCancellationAsync(masterWorkerTask).ConfigureAwait(false);
        await IgnoreCancellationAsync(maintenanceTask).ConfigureAwait(false);
        await IgnoreCancellationAsync(schedulerTask).ConfigureAwait(false);

        if (finalizationException is not null)
        {
            ExceptionDispatchInfo.Capture(finalizationException).Throw();
        }
    }

    private async Task<Exception?> CompleteFailureCleanupAsync(
        DistributedPlan plan,
        FailureBroadcast failureBroadcast,
        CancellationToken cancellationToken)
    {
        try
        {
            if (plan.NotifyFailureBeforeCleanup && plan.PipelineCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await failureBroadcast.WaitAsync().ConfigureAwait(false);
                await WaitForFailureCleanupAsync(cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception exception)
        {
            plan.RequestFailureCancellation();
            return exception;
        }
        finally
        {
            foreach (var (moduleType, result) in plan.PendingFailureReservations)
            {
                plan.Scheduler.MarkModuleCompleted(moduleType, success: false, statusOverride: GetTerminalStatus(result));
                RecordReportedExecutionWindow(moduleType, result);
            }
        }
    }

    private async Task WaitForFailureCleanupAsync(CancellationToken cancellationToken)
    {
        using var cleanupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cleanupCts.CancelAfter(_options.Value.ModuleResultTimeout);
        try
        {
            // Early failures can stop ordinary work immediately. Their leases stay active
            // until the worker finishes cleanup or the existing lease maintenance expires them.
            while ((await _masterCoordinator.GetActiveLeasesAsync(cleanupCts.Token).ConfigureAwait(false))
                .Any(lease => lease.FailureCleanupPending))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cleanupCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cleanupCts.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Timed out waiting for distributed failure cleanup");
            }
        }
    }

    private async Task RefreshFailureReportsAsync(CancellationToken cancellationToken)
    {
        using var reportingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reportingCts.CancelAfter(_options.Value.ModuleResultTimeout);
        try
        {
            await _resultCollector.RefreshFailureReportsAsync(reportingCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (reportingCts.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Timed out refreshing distributed failure reports");
            }
        }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when pipeline or worker shutdown stops background work.
        }
    }

    private async Task SignalWorkerShutdownAsync(FailureBroadcast failureBroadcast)
    {
        // Always signal workers to stop, whether the master succeeded or crashed.
        // Without this, workers wait for work that will never come.
        if (_lifetime.ApplicationStopping.IsCancellationRequested)
        {
            await BroadcastCancellationAsync(DistributedCancellationReason.Stopped).ConfigureAwait(false);
        }

        await failureBroadcast.WaitAsync().ConfigureAwait(false);

        try
        {
            await _masterCoordinator.SignalCompletionAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to signal completion to workers during shutdown");
        }
    }

    private async Task BroadcastCancellationAsync(DistributedCancellationReason reason)
    {
        try
        {
            await _masterCoordinator.BroadcastCancellationAsync(reason, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to broadcast {Reason} cancellation to workers", reason);
        }
    }

    private async Task<Task?> TryStartDistributedExecutionAsync(ModuleState moduleState, DistributedPlan plan)
    {
        var module = moduleState.Module;
        var moduleType = moduleState.ModuleType;
        var cleanupDeferredToResultTask = false;
        try
        {
            var assignment = await _publisher.CreateAssignmentAsync(
                    module,
                    plan.PipelineCts.Token,
                    moduleState.Priority,
                    moduleState.CriticalPathWeight,
                    plan.Modules)
                .ConfigureAwait(false);
            if (!plan.Scheduler.MarkModuleStarted(moduleType))
            {
                return null;
            }

            cleanupDeferredToResultTask = true;
            return PublishAndCollectDistributedResultAsync(assignment, module, moduleType, plan);
        }
        catch (OperationCanceledException) when (plan.PipelineCts.IsCancellationRequested)
        {
            return null;
        }
        catch (UnsatisfiableModuleRequirementException exception)
        {
            await CompleteUnroutableModuleAsync(moduleState, plan.Scheduler, exception, plan.Context, plan.TerminalResults)
                .ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to create a distributed assignment for module {Module}",
                moduleType.Name);
            var result = RegisterFailureResult(module, moduleType, exception, ModuleStatus.Failed, plan.Context);
            await CompleteCollectedResultAsync(result, moduleType, plan, result?.ExceptionOrDefault ?? exception)
                .ConfigureAwait(false);
            await plan.TerminalResults.TryPublishAsync(result, moduleType).ConfigureAwait(false);
            return null;
        }
        finally
        {
            if (!cleanupDeferredToResultTask)
            {
                _cacheResultRepository?.DiscardFingerprint(module);
            }
        }
    }

    private async Task<bool> TryRestoreCachedResultAsync(
        ModuleState moduleState,
        IModuleScheduler scheduler,
        IExecutionBackendContext context,
        TerminalResultPublisher terminalResults,
        CancellationToken cancellationToken)
    {
        var module = moduleState.Module;
        var moduleType = moduleState.ModuleType;
        var cacheResultRepository = _cacheResultRepository;
        if (cacheResultRepository is null || !CanRestoreCachedResult(moduleState))
        {
            return false;
        }

        IModuleResult cachedResult;
        try
        {
            var scope = _serviceScopeFactory.CreateAsyncScope();
            await using var scopeLifetime = scope.ConfigureAwait(false);
            using var outputScope = new ModuleOutputContextScope(
                moduleType, fileSystemProvider: scope.ServiceProvider.GetRequiredService<IFileSystemProvider>());
            var pipelineContext = scope.ServiceProvider.GetRequiredService<IPipelineContext>();
            var candidate = await ModuleCacheResultAccessor.GetResultAsync(
                    cacheResultRepository,
                    module,
                    pipelineContext,
                    cancellationToken)
                .ConfigureAwait(false);
            if (candidate is null)
            {
                return false;
            }

            cachedResult = candidate;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(
                exception,
                "Could not restore module {Module} from cache on the coordinator; dispatching normally",
                moduleType.Name);
            return false;
        }

        await TryUploadCachedArtifactsAsync(moduleType, cancellationToken).ConfigureAwait(false);
        await CompleteCachedResultAsync(moduleState, scheduler, context, cachedResult, terminalResults).ConfigureAwait(false);
        return true;
    }

    private async Task CompleteCachedResultAsync(
        ModuleState moduleState,
        IModuleScheduler scheduler,
        IExecutionBackendContext context,
        IModuleResult cachedResult,
        TerminalResultPublisher terminalResults)
    {
        var module = moduleState.Module;
        var moduleType = moduleState.ModuleType;
        var restoredResult = ModuleResultFactory.WithStatus(
            cachedResult,
            ModuleStatus.RestoredFromCache,
            ModuleId.FromType(moduleType));
        var applied = context.TryApplyResult(module, restoredResult);
        var acceptedResult = (applied ? restoredResult : GetCompletedResult(module)) ?? throw new InvalidOperationException($"Module {moduleType.Name} rejected a cache result without a completed result.");
        moduleState.Result = acceptedResult;
        if (applied)
        {
            _cacheHitTracker.Record(acceptedResult);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Restored module {Module} from cache on the coordinator; distributed dispatch avoided",
                    moduleType.Name);
            }
        }

        await terminalResults.TryPublishAsync(acceptedResult, moduleType).ConfigureAwait(false);
        scheduler.MarkModuleCompleted(
            moduleType,
            success: acceptedResult.ExceptionOrDefault is null,
            exception: acceptedResult.ExceptionOrDefault,
            statusOverride: acceptedResult.Status);
    }

    private async Task TryUploadCachedArtifactsAsync(
        Type moduleType,
        CancellationToken cancellationToken)
    {
        if (_artifactLifecycleManager is null)
        {
            return;
        }

        try
        {
            var artifacts = await _artifactLifecycleManager.UploadProducedArtifactsAsync(moduleType, cancellationToken)
                .ConfigureAwait(false);
            _acceptedArtifacts?.Record(ModuleId.FromType(moduleType), artifacts);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(
                exception,
                "Could not upload artifacts for cached module {Module}; using the cached result without republished artifacts",
                moduleType.Name);
        }
    }

    private bool CanRestoreCachedResult(ModuleState moduleState)
    {
        return _pipelineOptions?.Value.DisableModuleCache != true
               && moduleState.Module.Configuration.CacheEnabled
               && moduleState.Module.Configuration.SkipCondition is null
               && !moduleState.SkipResult.ShouldSkip
               && !moduleState.ModuleType.GetCustomAttributes(true).OfType<RunConditionAttribute>().Any();
    }

    internal static IReadOnlyList<IModule> CompleteCanceledModules(
        IModuleScheduler scheduler,
        IModuleResultRegistrar resultRegistrar,
        CancellationToken cancellationToken)
    {
        var canceledModules = scheduler.CancelPendingModules();
        resultRegistrar.RegisterTerminatedResultsForCanceledModules(
            canceledModules,
            new OperationCanceledException(cancellationToken));
        return canceledModules;
    }

    internal static IModuleResult CreateCollectorFailureResult(
        IModule module,
        Type moduleType,
        Exception exception,
        ModuleStatus status)
    {
        var executionContext = new ModuleExecutionContext(module, moduleType)
        {
            Status = status,
            Exception = exception,
        };
        return ModuleResultFactory.CreateException(
            module.ResultType,
            exception,
            executionContext);
    }

    private async Task CompleteAlwaysRunModulesAsync(DistributedPlan plan, Task failureCleanup)
    {
        if (plan.PipelineCts.IsCancellationRequested
            && !_lifetime.ApplicationStopping.IsCancellationRequested
            && !plan.TerminalResults.FailureToken.IsCancellationRequested)
        {
            await _alwaysRunHandler.WaitForAlwaysRunModulesAsync(
                    plan.Scheduler,
                    plan.Modules,
                    moduleState => PublishAndCollectLateAlwaysRunModuleAsync(moduleState, plan, failureCleanup))
                .WaitAsync(plan.TerminalResults.FailureToken)
                .ConfigureAwait(false);
        }
    }

    private async Task PublishAndCollectLateAlwaysRunModuleAsync(
        ModuleState moduleState,
        DistributedPlan plan,
        Task failureCleanup)
    {
        var module = moduleState.Module;
        var moduleType = moduleState.ModuleType;
        ModuleAssignment assignment;
        try
        {
            assignment = await _publisher.CreateAssignmentAsync(
                    module,
                    _lifetime.ApplicationStopping,
                    moduleState.Priority,
                    moduleState.CriticalPathWeight,
                    plan.Modules)
                .ConfigureAwait(false);
        }
        catch (UnsatisfiableModuleRequirementException exception)
        {
            await CompleteUnroutableModuleAsync(moduleState, plan.Scheduler, exception, plan.Context, plan.TerminalResults)
                .ConfigureAwait(false);
            return;
        }

        if (!plan.Scheduler.MarkModuleStarted(moduleType))
        {
            if (plan.PendingFailureReservations.IsEmpty)
            {
                return;
            }

            // Let unrelated AlwaysRun modules proceed. Retry here if cleanup held a reservation.
            await failureCleanup.ConfigureAwait(false);
            if (!plan.Scheduler.MarkModuleStarted(moduleType))
            {
                return;
            }
        }

        await PublishAndCollectDistributedResultAsync(assignment, module, moduleType, plan).ConfigureAwait(false);
    }

    private async Task WaitForMinimumWorkersAsync(
        DateTimeOffset registrationDeadline,
        CancellationToken cancellationToken)
    {
        var expectedWorkers = Math.Max(0, _options.Value.TotalInstances - 1);
        var minimumWorkers = _options.Value.MinimumWorkerCount;
        if (minimumWorkers < 0 || minimumWorkers > expectedWorkers)
        {
            throw new InvalidOperationException(
                $"{nameof(DistributedOptions.MinimumWorkerCount)} must be between zero and " +
                $"{expectedWorkers} for the configured total instance count.");
        }

        if (minimumWorkers == 0)
        {
            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Waiting for at least {Minimum} of {Expected} worker(s) to register (timeout: {Timeout})...",
                minimumWorkers,
                expectedWorkers,
                _options.Value.WorkerRegistrationTimeout);
        }

        var lastCount = 0;
        while (DateTimeOffset.UtcNow < registrationDeadline)
        {
            var workers = await _masterCoordinator.GetRegisteredWorkersAsync(cancellationToken)
                .ConfigureAwait(false);
            // Final registrations remain visible for reporting after a worker has stopped.
            // Only workers that can still execute work may satisfy the startup barrier.
            var finishedWorkers = (await _masterCoordinator.GetWorkerStatusesAsync(cancellationToken).ConfigureAwait(false))
                .Where(static status => status.IsFinal)
                .Select(static status => status.WorkerId)
                .ToHashSet();
            var availableWorkers = workers.Where(worker => !finishedWorkers.Contains(worker.WorkerId)).ToArray();
            ValidateWorkerSchemas(availableWorkers);
            if (availableWorkers.Length != lastCount)
            {
                lastCount = availableWorkers.Length;
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("{Count}/{Expected} worker(s) registered", availableWorkers.Length, expectedWorkers);
                }
            }

            if (availableWorkers.Length >= minimumWorkers)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Minimum worker count reached — starting work distribution with {Count} worker(s)",
                        availableWorkers.Length);
                }
                return;
            }

            await DelayUntilNextWorkerCheckAsync(registrationDeadline, cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogWarning(
            "Worker registration timeout ({Timeout} expired). {Count}/{Minimum} required worker(s) registered — proceeding with available workers",
            _options.Value.WorkerRegistrationTimeout,
            lastCount,
            minimumWorkers);
    }

    private async Task RunMasterWorkerLoopAsync(
        Dictionary<ModuleId, IModule> moduleLookup,
        IReadOnlySet<Capability> capabilities,
        int maxConcurrency,
        InFlightLeases inFlightLeases,
        CancellationToken pipelineCancellationToken,
        CancellationToken workerCancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Coordinator worker loop started with capabilities: {Capabilities}",
                string.Join(", ", capabilities));
        }

        var dependencyResultCache = new DependencyResultCache(_workerCoordinator, workerCancellationToken);
        using var localOrdinaryWorkCts = CancellationTokenSource.CreateLinkedTokenSource(pipelineCancellationToken);
        var localFailureCancellation = new LocalFailureCancellation(localOrdinaryWorkCts, workerCancellationToken);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Coordinator worker loop starting {MaxConcurrency} concurrent execution slot(s)",
                maxConcurrency);
        }

        await DistributedWorkerPool.RunAsync(
            DequeueForMasterAsync,
            async (lease, claimedAt, leaseToken) =>
            {
                using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(localOrdinaryWorkCts.Token, leaseToken);
                ArmResultDeadline(lease);
                await ExecuteMasterAssignmentAsync(
                    lease,
                    claimedAt,
                    moduleLookup,
                    dependencyResultCache,
                    localFailureCancellation,
                    executionCts.Token,
                    leaseToken,
                    inFlightLeases.GetLossToken(lease)).ConfigureAwait(false);
            },
            maxConcurrency,
            exception => _logger.LogError(exception, "Coordinator worker loop encountered an error"),
            workerCancellationToken,
            inFlightLeases: inFlightLeases,
            beforeExecuteAsync: token => inFlightLeases.SendHeartbeatAsync(
                _workerCoordinator, new WorkerStatus { WorkerId = MasterWorkerId, RunId = _options.Value.RunId }, token))
            .ConfigureAwait(false);

        // Stop waiting for new work as soon as the pipeline is canceled, then keep dequeuing on
        // the worker lifetime: after a failure broadcast the coordinator only returns AlwaysRun
        // leases, which must still run while AlwaysRun teardown completes.
        async Task<ModuleLease?> DequeueForMasterAsync(CancellationToken token)
        {
            while (true)
            {
                var observePipelineCancellation = !pipelineCancellationToken.IsCancellationRequested;
                using var dequeueCts = observePipelineCancellation
                    ? CancellationTokenSource.CreateLinkedTokenSource(pipelineCancellationToken, token)
                    : null;
                try
                {
                    var lease = await _workerCoordinator.DequeueModuleAsync(
                            MasterWorkerId,
                            capabilities,
                            dequeueCts?.Token ?? token)
                        .ConfigureAwait(false);
                    if (lease is null && PipelineCanceledDuringDequeue(observePipelineCancellation, token))
                    {
                        continue;
                    }

                    return lease;
                }
                catch (OperationCanceledException) when (PipelineCanceledDuringDequeue(observePipelineCancellation, token))
                {
                    // Retry on the worker lifetime so late AlwaysRun assignments still run.
                }
            }
        }

        bool PipelineCanceledDuringDequeue(bool observedPipelineCancellation, CancellationToken token) =>
            observedPipelineCancellation
            && pipelineCancellationToken.IsCancellationRequested
            && !token.IsCancellationRequested;
    }

    private async Task ExecuteMasterAssignmentAsync(
        ModuleLease lease,
        DateTimeOffset claimedAt,
        Dictionary<ModuleId, IModule> moduleLookup,
        DependencyResultCache dependencyResultCache,
        LocalFailureCancellation localFailureCancellation,
        CancellationToken pipelineCancellationToken,
        CancellationToken workerCancellationToken,
        CancellationToken leaseLostToken)
    {
        var assignment = lease.Assignment;
        var executionCancellationToken = assignment.AlwaysRun
            ? workerCancellationToken
            : pipelineCancellationToken;
        if (executionCancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Coordinator skipping canceled module {Module}", assignment.ModuleId);
            }
        }
        else
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Coordinator executing module {Module} locally", assignment.ModuleId);
            }
        }

        if (!moduleLookup.TryGetValue(assignment.ModuleId, out var module))
        {
            await _assignmentExecutor.ExecuteAsync(
                    lease,
                    claimedAt,
                    moduleLookup,
                    dependencyResultCache,
                    localFailureCancellation,
                    executionCancellationToken,
                    leaseLostToken)
                .ConfigureAwait(false);
            return;
        }

        // Record the local execution before observing cancellation, so a collector that stops
        // waiting because of that cancellation defers to this execution's own result.
        var localExecution = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _localExecutions[module] = localExecution.Task;
        try
        {
            await _assignmentExecutor.ExecuteAsync(
                    lease,
                    claimedAt,
                    moduleLookup,
                    dependencyResultCache,
                    localFailureCancellation,
                    executionCancellationToken,
                    leaseLostToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _localExecutions.TryRemove(new KeyValuePair<IModule, Task>(module, localExecution.Task));
            localExecution.TrySetResult();
        }
    }

    /// <summary>
    /// Renews the master's own leases, returns expired worker leases to the queue and starts result
    /// deadlines for modules workers have claimed.
    /// </summary>
    private async Task RunLeaseMaintenanceAsync(InFlightLeases inFlightLeases, CancellationToken cancellationToken)
    {
        var options = _options.Value;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.WorkerHeartbeatInterval, cancellationToken).ConfigureAwait(false);
                await inFlightLeases.SendHeartbeatAsync(
                        _masterCoordinator, new WorkerStatus { WorkerId = MasterWorkerId, RunId = options.RunId }, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var moduleId in await _masterCoordinator.RequeueExpiredLeasesAsync(cancellationToken)
                             .ConfigureAwait(false))
                {
                    _logger.LogWarning(
                        "The lease on distributed module {Module} expired without a result; returned it to the queue",
                        moduleId);
                    if (_resultDeadlines.TryGetValue(moduleId, out var deadline))
                    {
                        deadline.MarkRequeued(DateTimeOffset.UtcNow);
                    }
                }

                await FailStrandedAssignmentsAsync(cancellationToken).ConfigureAwait(false);

                foreach (var lease in await _masterCoordinator.GetActiveLeasesAsync(cancellationToken)
                             .ConfigureAwait(false))
                {
                    ArmResultDeadline(lease);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Distributed lease maintenance failed; retrying");
            }
        }
    }

    /// <summary>
    /// Fails requeued assignments that only a lost worker could run. A worker that dies mid-module
    /// leaves its lease to expire; when no live worker can claim the requeued assignment for
    /// <see cref="DistributedOptions.WorkerRegistrationTimeout"/>, waiting for the result backstop
    /// would only hold the pipeline open. Tracking continues until a worker claims the assignment,
    /// so a capable worker that disappears before claiming it restarts the grace period.
    /// </summary>
    private async Task FailStrandedAssignmentsAsync(CancellationToken cancellationToken)
    {
        var requeued = _resultDeadlines
            .Where(static entry => entry.Value.RequeuedAt is not null)
            .ToArray();
        if (requeued.Length == 0)
        {
            return;
        }

        var workers = await _masterCoordinator.GetRegisteredWorkersAsync(cancellationToken).ConfigureAwait(false);
        var finishedWorkers = (await _masterCoordinator.GetWorkerStatusesAsync(cancellationToken).ConfigureAwait(false))
            .Where(static status => status.IsFinal)
            .Select(static status => status.WorkerId)
            .ToHashSet();
        var claimingWorkers = workers.Where(worker => !finishedWorkers.Contains(worker.WorkerId)).ToArray();
        var now = DateTimeOffset.UtcNow;
        foreach (var (moduleId, deadline) in requeued)
        {
            if (claimingWorkers.Any(worker => deadline.RequiredCapabilities.IsSatisfiedBy(worker.Capabilities)))
            {
                deadline.RestartGrace(now);
            }
            else if (now - deadline.RequeuedAt >= _options.Value.WorkerRegistrationTimeout)
            {
                // A worker that registered after the snapshot may already hold the assignment, so
                // only fail it once the queued copy is removed. A claimed copy has a live lease again.
                if (await _masterCoordinator.WithdrawAssignmentAsync(moduleId, cancellationToken).ConfigureAwait(false))
                {
                    deadline.Strand(new DistributedRoutingException(
                        moduleId,
                        deadline.RequiredCapabilities,
                        claimingWorkers.Length));
                }
                else
                {
                    deadline.ClearRequeued();
                }
            }
        }
    }

    private void ArmResultDeadline(ModuleLease lease)
    {
        if (_resultDeadlines.TryGetValue(lease.Assignment.ModuleId, out var deadline))
        {
            deadline.Arm(lease.LeaseId);
        }
    }

    private async Task PublishAndCollectDistributedResultAsync(
        ModuleAssignment assignment,
        IModule module,
        Type moduleType,
        DistributedPlan plan)
    {
        using var cleanupCts = module.Configuration.AlwaysRun
            ? CancellationTokenSource.CreateLinkedTokenSource(
                _lifetime.ApplicationStopping,
                plan.TerminalResults.FailureToken)
            : null;
        var pipelineToken = cleanupCts?.Token ?? plan.PipelineCts.Token;
        var supportedDeadline = TryGetResultDeadline(module, out var backstop);
        // The master claims requeued work it can run itself, so only worker-only assignments can strand.
        using var deadline = new ResultDeadline(
            backstop,
            assignment.RequiredCapabilities.IsSatisfiedBy(plan.MasterCapabilities)
                ? null
                : assignment.RequiredCapabilities);
        using var lifecycleCts = CancellationTokenSource.CreateLinkedTokenSource(pipelineToken, deadline.Token);
        using var publishCts = CancellationTokenSource.CreateLinkedTokenSource(pipelineToken);
        var published = false;

        try
        {
            if (!supportedDeadline)
            {
                throw new InvalidOperationException(
                    $"The combined result deadline for distributed module {moduleType.Name} exceeds "
                    + $"{TimeoutValidation.MaximumTimeout.TotalMilliseconds} milliseconds. Reduce the per-attempt timeout, retry count, "
                    + "or Distributed.ModuleResultTimeout, or set Distributed.ModuleResultTimeout to "
                    + "Timeout.InfiniteTimeSpan to disable the result deadline.");
            }

            _resultDeadlines[assignment.ModuleId] = deadline;
            // A coordinator that never accepts the assignment gets the same backstop.
            if (backstop is { } publishBackstop)
            {
                publishCts.CancelAfter(publishBackstop);
            }

            // Check the route before publishing, so an unroutable module never sits in the queue.
            await EnsureAssignmentHasExecutionRouteAsync(assignment, plan, pipelineToken)
                .ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Distributing module {Module} to workers", moduleType.Name);
            }
            await _publisher.PublishAsync(
                    assignment with
                    {
                        FailFast = IsFailFast,
                        NotifyFailureBeforeCleanup = plan.NotifyFailureBeforeCleanup && !plan.PipelineCts.IsCancellationRequested,
                    },
                    publishCts.Token)
                .ConfigureAwait(false);
            publishCts.CancelAfter(Timeout.InfiniteTimeSpan);
            published = true;
            await CollectResultAsync(module, moduleType, plan, lifecycleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            deadline.StrandReason is not null && !pipelineToken.IsCancellationRequested)
        {
            // The worker holding the module was lost and no live worker can run it.
            await WithdrawAsync(assignment.ModuleId).ConfigureAwait(false);
            _logger.LogError(
                deadline.StrandReason,
                "Distributed module {Module} was requeued after its worker was lost, and no live worker can run it",
                moduleType.Name);
            var failureResult = RegisterFailureResult(
                module,
                moduleType,
                deadline.StrandReason,
                ModuleStatus.Failed,
                plan.Context);
            await CompleteCollectedResultAsync(failureResult, moduleType, plan).ConfigureAwait(false);
            await plan.TerminalResults.TryPublishAsync(failureResult, moduleType).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            (deadline.Token.IsCancellationRequested || publishCts.IsCancellationRequested)
            && !pipelineToken.IsCancellationRequested)
        {
            // The claimed module outlived every configured attempt plus the result timeout.
            await WithdrawAsync(assignment.ModuleId).ConfigureAwait(false);
            _logger.LogError(
                "Distributed module {Module} produced no result within {Timeout} of being claimed; the worker may have stalled",
                moduleType.Name,
                deadline.Backstop);
            var failureResult = RegisterFailureResult(
                module,
                moduleType,
                new TimeoutException(
                    $"Module {moduleType.Name} did not produce a result within {deadline.Backstop} of being claimed."),
                ModuleStatus.TimedOut,
                plan.Context);
            await CompleteCollectedResultAsync(failureResult, moduleType, plan).ConfigureAwait(false);
            await plan.TerminalResults.TryPublishAsync(failureResult, moduleType).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            if (published)
            {
                // Withdraw queued work the pipeline no longer needs; a claimed copy is canceled by
                // the failure broadcast.
                await WithdrawAsync(assignment.ModuleId).ConfigureAwait(false);
            }

            var result = await GetLocalExecutionResultAsync(module).ConfigureAwait(false);
            if (result is null && published && !module.Configuration.AlwaysRun
                && plan.NotifyFailureBeforeCleanup && plan.PipelineCts.IsCancellationRequested
                && !plan.StopToken.IsCancellationRequested)
            {
                await ReconcileCanceledResultAsync(module, moduleType, plan, exception).ConfigureAwait(false);
                return;
            }

            result ??= RegisterFailureResult(module, moduleType, exception, ModuleStatus.Canceled, plan.Context);
            await plan.TerminalResults.TryPublishAsync(result, moduleType).ConfigureAwait(false);
            plan.Scheduler.MarkModuleCompleted(
                moduleType,
                result is not null && result.ExceptionOrDefault is null,
                statusOverride: GetTerminalStatus(result));
        }
        catch (Exception ex)
        {
            if (published)
            {
                await WithdrawAsync(assignment.ModuleId).ConfigureAwait(false);
            }

            _logger.LogError(ex, "Failed to publish or collect distributed module {Module}", moduleType.Name);
            var failureResult = RegisterFailureResult(module, moduleType, ex, ModuleStatus.Failed, plan.Context);
            await CompleteCollectedResultAsync(failureResult, moduleType, plan, failureResult?.ExceptionOrDefault ?? ex)
                .ConfigureAwait(false);
            await plan.TerminalResults.TryPublishAsync(failureResult, moduleType).ConfigureAwait(false);
        }
        finally
        {
            _resultDeadlines.TryRemove(new KeyValuePair<ModuleId, ResultDeadline>(assignment.ModuleId, deadline));
            _cacheResultRepository?.DiscardFingerprint(module);
        }
    }

    private async Task ReconcileCanceledResultAsync(
        IModule module,
        Type moduleType,
        DistributedPlan plan,
        OperationCanceledException exception)
    {
        var canceledResult = CreateCollectorFailureResult(module, moduleType, exception, ModuleStatus.Canceled);
        // A terminal publish fills an empty result slot without replacing an early worker failure.
        // Re-read the winning result with a fresh deadline, since the original collector was canceled.
        await plan.TerminalResults.TryPublishAsync(canceledResult, moduleType).ConfigureAwait(false);
        if (!plan.StopToken.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(plan.StopToken);
            timeout.CancelAfter(_options.Value.WorkerTimeout);
            try
            {
                await CollectResultAsync(module, moduleType, plan, timeout.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception readException)
            {
                _logger.LogWarning(readException, "Failed to reconcile the canceled result for distributed module {Module}", moduleType.Name);
            }
        }

        // If the coordinator could not confirm the result, keep the reservation for the cleanup wait.
        var result = ApplyResult(module, canceledResult, plan.Context);
        plan.PendingFailureReservations.Add((moduleType, result));
    }

    private async Task WithdrawAsync(ModuleId moduleId)
    {
        try
        {
            await _masterCoordinator.WithdrawAssignmentAsync(moduleId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to withdraw queued distributed module {Module}", moduleId);
        }
    }

    /// <summary>
    /// Calculates a supported timer duration for the result wait after a worker claims the module: every
    /// configured attempt at the module's per-attempt timeout plus <see cref="DistributedOptions.ModuleResultTimeout"/>.
    /// The worker enforces the per-attempt timeout itself; this is only a backstop for a stalled worker.
    /// </summary>
    private bool TryGetResultDeadline(IModule module, out TimeSpan? deadline)
    {
        deadline = null;
        var resultTimeout = _options.Value.ModuleResultTimeout;
        if (resultTimeout == Timeout.InfiniteTimeSpan)
        {
            return true;
        }

        var pipelineOptions = _pipelineOptions?.Value;
        var configuration = module.Configuration;
        var perAttempt = configuration.Timeout ?? pipelineOptions?.DefaultModuleTimeout ?? Timeout.InfiniteTimeSpan;
        var attempts = 1L + (configuration.RetryConfiguration?.Count ?? pipelineOptions?.DefaultRetryCount ?? 0);
        var maximum = TimeoutValidation.MaximumTimeout;

        // Check the remaining budget before multiplying so even a very large retry count cannot overflow.
        if (resultTimeout > maximum
            || (perAttempt > TimeSpan.Zero && perAttempt.Ticks > (maximum.Ticks - resultTimeout.Ticks) / attempts))
        {
            return false;
        }

        deadline = perAttempt > TimeSpan.Zero
            ? TimeSpan.FromTicks(perAttempt.Ticks * attempts) + resultTimeout
            : resultTimeout;
        return true;
    }

    private async Task EnsureAssignmentHasExecutionRouteAsync(
        ModuleAssignment assignment,
        DistributedPlan plan,
        CancellationToken cancellationToken)
    {
        if (assignment.RequiredCapabilities.IsSatisfiedBy(plan.MasterCapabilities))
        {
            return;
        }

        // Share the startup deadline: a routing check never opens a second registration window.
        var registrationDeadline = plan.WorkerRegistrationDeadline;
        var expectedWorkers = Math.Max(0, _options.Value.TotalInstances - 1);
        IReadOnlyList<WorkerRegistration> workers;
        do
        {
            workers = await _masterCoordinator.GetRegisteredWorkersAsync(cancellationToken)
                .ConfigureAwait(false);
            var finishedWorkers = (await _masterCoordinator.GetWorkerStatusesAsync(cancellationToken).ConfigureAwait(false))
                .Where(static status => status.IsFinal)
                .Select(static status => status.WorkerId)
                .ToHashSet();
            workers = [.. workers.Where(worker => !finishedWorkers.Contains(worker.WorkerId))];
            ValidateWorkerSchemas(workers);
            if (workers.Any(worker => assignment.RequiredCapabilities.IsSatisfiedBy(worker.Capabilities)))
            {
                return;
            }

            if (workers.Count >= expectedWorkers || DateTimeOffset.UtcNow >= registrationDeadline)
            {
                break;
            }

            await DelayUntilNextWorkerCheckAsync(registrationDeadline, cancellationToken)
                .ConfigureAwait(false);
        }
        while (true);

        throw new DistributedRoutingException(
            assignment.ModuleId,
            assignment.RequiredCapabilities,
            workers.Count);
    }

    private void ValidateWorkerSchemas(IReadOnlyList<WorkerRegistration> workers)
    {
        var schema = _typeRegistry.GetPipelineSchemaVersion();
        foreach (var worker in workers)
        {
            PipelineSchemaVersionValidator.Validate(schema, worker.PipelineSchemaVersion, $"worker {worker.WorkerId}");
        }
    }

    private static DateTimeOffset GetWorkerRegistrationDeadline(TimeSpan timeout)
    {
        var now = DateTimeOffset.UtcNow;
        return timeout > DateTimeOffset.MaxValue - now
            ? DateTimeOffset.MaxValue
            : now + timeout;
    }

    private static async Task DelayUntilNextWorkerCheckAsync(
        DateTimeOffset registrationDeadline,
        CancellationToken cancellationToken)
    {
        var remaining = registrationDeadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(
                remaining < WorkerRegistrationPollInterval
                    ? remaining
                    : WorkerRegistrationPollInterval,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task CollectResultAsync(
        IModule module,
        Type moduleType,
        DistributedPlan plan,
        CancellationToken cancellationToken)
    {
        var scope = _serviceScopeFactory.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(false);
        using var outputScope = new ModuleOutputContextScope(
            moduleType, fileSystemProvider: scope.ServiceProvider.GetRequiredService<IFileSystemProvider>());
        var (result, failureCleanupPending) = await _resultCollector.WaitForResultAsync(ModuleId.FromType(moduleType), cancellationToken)
            .ConfigureAwait(false);
        if (result is not null)
        {
            result = module.AsInternal().ApplyAcceptedDistributedResult(result);
            _resultRegistry.RegisterAcceptedResult(moduleType, result);
            plan.Context.TryApplyResult(module, result);
        }

        if (failureCleanupPending)
        {
            // Keep the scheduler reservation while the worker owns the cleanup lease.
            plan.PendingFailureReservations.Add((moduleType, result));
            await RequestFailFastAsync(moduleType, plan).ConfigureAwait(false);
        }
        else
        {
            await CompleteCollectedResultAsync(result, moduleType, plan).ConfigureAwait(false);
            RecordReportedExecutionWindow(moduleType, result);
        }
    }

    private async Task CompleteCollectedResultAsync(
        IModuleResult? result,
        Type moduleType,
        DistributedPlan plan,
        Exception? schedulerException = null)
    {
        var success = result is not null && !PipelineSummary.IsFailure(result);
        plan.Scheduler.MarkModuleCompleted(
            moduleType,
            success,
            success ? null : schedulerException,
            GetTerminalStatus(result));
        if (!success && IsFailFast)
        {
            await RequestFailFastAsync(moduleType, plan).ConfigureAwait(false);
        }
    }

    private async Task RequestFailFastAsync(Type moduleType, DistributedPlan plan)
    {
        _logger.LogError("Distributed module {Module} failed — cancelling pipeline", moduleType.Name);
        plan.RequestFailureCancellation();
        await plan.PipelineCts.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the collected result's status so the summary reports skipped, ignored, and other
    /// outcomes as they happened; non-terminal statuses fall back to the scheduler's inference.
    /// </summary>
    private static ModuleStatus? GetTerminalStatus(IModuleResult? result) =>
        result?.Status is null
            or ModuleStatus.NotStarted
            or ModuleStatus.Running
            or ModuleStatus.Unknown
                ? null
                : result.Status;

    /// <summary>
    /// Shortens the coordinator's dispatch-to-collection window to the execution time the executing
    /// process reported, so the summary shows module run time rather than queue wait. Only the
    /// reported duration is used; worker timestamps come from another clock.
    /// </summary>
    private void RecordReportedExecutionWindow(Type moduleType, IModuleResult? result)
    {
        if (_metricsCollector is null
            || result is null
            || result.StartTime == default
            || result.EndTime < result.StartTime)
        {
            return;
        }

        _metricsCollector.RecordReportedExecutionDuration(moduleType, result.EndTime - result.StartTime);
    }

    /// <summary>
    /// Waits for the coordinator's own execution of <paramref name="module"/>, if one is running,
    /// and returns the result it produced. That result is authoritative: it may be the failure
    /// that canceled the pipeline, which a synthesised cancellation result must not replace.
    /// </summary>
    private async Task<IModuleResult?> GetLocalExecutionResultAsync(IModule module)
    {
        if (!_localExecutions.TryGetValue(module, out var localExecution))
        {
            return null;
        }

        try
        {
            await localExecution.WaitAsync(_lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return null;
        }

        return GetCompletedResult(module);
    }

    private static IModuleResult? GetCompletedResult(IModule module)
    {
        var task = module.AsInternal().ResultTask;
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    private static IModuleResult? ApplyResult(
        IModule module,
        IModuleResult result,
        IExecutionBackendContext context) =>
        context.TryApplyResult(module, result) ? result : GetCompletedResult(module);

    /// <summary>
    /// Completes a module no worker can run as skipped, both in the result registry and on the scheduler.
    /// </summary>
    private async Task CompleteUnroutableModuleAsync(
        ModuleState moduleState,
        IModuleScheduler scheduler,
        UnsatisfiableModuleRequirementException exception,
        IExecutionBackendContext context,
        TerminalResultPublisher terminalResults)
    {
        var moduleType = moduleState.ModuleType;
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Skipping distributed module {Module}: {Reason}", moduleType.Name, exception.Message);
        }
        var skipped = RegisterSkippedResult(moduleState.Module, moduleType, exception.SkipDecision, context);
        moduleState.Result = skipped;
        await terminalResults.TryPublishAsync(skipped, moduleType).ConfigureAwait(false);
        scheduler.MarkModuleCompleted(
            moduleType,
            success: true,
            statusOverride: skipped?.Status ?? ModuleStatus.Skipped);
    }

    private static IModuleResult? RegisterSkippedResult(
        IModule module,
        Type moduleType,
        SkipDecision skipDecision,
        IExecutionBackendContext context)
    {
        var executionContext = new ModuleExecutionContext(module, moduleType)
        {
            Status = ModuleStatus.Skipped,
            SkipResult = skipDecision,
        };
        return ApplyResult(module, ModuleResultFactory.CreateSkipped(module.ResultType, executionContext), context);
    }

    private IModuleResult? RegisterFailureResult(
        IModule module,
        Type moduleType,
        Exception exception,
        ModuleStatus status,
        IExecutionBackendContext context)
    {
        try
        {
            var failureResult = CreateCollectorFailureResult(
                module,
                moduleType,
                exception,
                status);
            return ApplyResult(module, failureResult, context);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to register failure result for module {Module}", moduleType.Name);
            return null;
        }
    }

    private Task PublishTerminalResultAsync(IModuleResult? result, Type moduleType, CancellationToken cancellationToken)
    {
        if (result is null)
        {
            return Task.CompletedTask;
        }

        var serialized = _serializer.Serialize(result, ModuleId.FromType(moduleType), MasterWorkerId);
        return _masterCoordinator.PublishResultAsync(serialized, lease: null, cancellationToken);
    }

    /// <summary>
    /// Required dependency results must either reach workers or abort the run, including cleanup.
    /// </summary>
    private sealed class TerminalResultPublisher(DistributedModuleExecutor executor) : IDisposable
    {
        private readonly CancellationTokenSource _failureCts = new();
        private Exception? _failure;

        public CancellationToken FailureToken => _failureCts.Token;

        public async Task TryPublishAsync(IModuleResult? result, Type moduleType)
        {
            if (result is null || FailureToken.IsCancellationRequested)
            {
                return;
            }

            // WorkerTimeout bounds both cooperative coordinator calls and calls that ignore cancellation.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(FailureToken);
            timeout.CancelAfter(executor._options.Value.WorkerTimeout);
            try
            {
                await executor.PublishTerminalResultAsync(result, moduleType, timeout.Token)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                var failure = new InvalidOperationException(
                    $"Failed to publish terminal result for module {moduleType.Name}; stopping workers because dependency results are unavailable.",
                    exception);
                if (Interlocked.CompareExchange(ref _failure, failure, null) is not null)
                {
                    return;
                }

                executor._logger.LogCritical(failure, "Terminal result publication failed for module {Module}", moduleType.Name);
                await _failureCts.CancelAsync().ConfigureAwait(false);
            }
        }

        public void ThrowIfFailed()
        {
            if (_failure is { } failure)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        public void Dispose() => _failureCts.Dispose();
    }

    /// <summary>
    /// The per-run state shared by the dispatch paths.
    /// </summary>
    private sealed record DistributedPlan(
        IModuleScheduler Scheduler,
        CancellationTokenSource PipelineCts,
        IExecutionBackendContext Context,
        Action RequestFailureCancellation,
        IReadOnlySet<Capability> MasterCapabilities,
        DateTimeOffset WorkerRegistrationDeadline,
        IReadOnlyList<IModule> Modules,
        TerminalResultPublisher TerminalResults,
        bool NotifyFailureBeforeCleanup,
        CancellationToken StopToken)
    {
        public ConcurrentBag<(Type ModuleType, IModuleResult? Result)> PendingFailureReservations { get; } = [];
    }

    /// <summary>
    /// Broadcasts <see cref="DistributedCancellationReason.PipelineFailed"/> the first time a failure
    /// is requested, so workers stop non-AlwaysRun work immediately rather than at shutdown.
    /// </summary>
    private sealed class FailureBroadcast(DistributedModuleExecutor executor)
    {
        private readonly TaskCompletionSource _broadcast = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requested;

        public void Request()
        {
            if (Interlocked.Exchange(ref _requested, 1) != 0)
            {
                return;
            }

            _ = BroadcastAsync();
        }

        public Task WaitAsync() => Volatile.Read(ref _requested) == 0 ? Task.CompletedTask : _broadcast.Task;

        private async Task BroadcastAsync()
        {
            try
            {
                await executor.BroadcastCancellationAsync(DistributedCancellationReason.PipelineFailed)
                    .ConfigureAwait(false);
            }
            finally
            {
                _broadcast.TrySetResult();
            }
        }
    }

    /// <summary>
    /// The master's backstop deadline for one module's result. Each new lease gets a full deadline;
    /// time spent queued between leases does not consume the next worker's budget.
    /// </summary>
    internal sealed class ResultDeadline(
        TimeSpan? backstop,
        CapabilityRequirement? workerOnlyCapabilities,
        TimeProvider? timeProvider = null) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new(Timeout.InfiniteTimeSpan, timeProvider ?? TimeProvider.System);
        private readonly Lock _lock = new();
        private string? _leaseId;
        private DateTimeOffset? _requeuedAt;
        private Exception? _strandReason;

        public TimeSpan? Backstop { get; } = backstop;

        /// <summary>
        /// Gets the capabilities a worker needs to claim this module; unused when the master can run it.
        /// </summary>
        public CapabilityRequirement RequiredCapabilities { get; } =
            workerOnlyCapabilities ?? CapabilityRequirement.None;

        /// <summary>
        /// Gets when the grace period began for this worker-only module: when an expired lease
        /// returned it to the queue, or when the last live worker able to claim it was last seen.
        /// </summary>
        public DateTimeOffset? RequeuedAt
        {
            get
            {
                lock (_lock)
                {
                    return _requeuedAt;
                }
            }
        }

        /// <summary>Gets why the module was failed without waiting for the backstop.</summary>
        public Exception? StrandReason
        {
            get
            {
                lock (_lock)
                {
                    return _strandReason;
                }
            }
        }

        public void MarkRequeued(DateTimeOffset now)
        {
            lock (_lock)
            {
                // Pause while queued, including assignments the master can reclaim. A replacement may
                // already be running locally, so let the next active-lease observation arm it again.
                _leaseId = null;
                try
                {
                    _cts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    // The result arrived while the expired lease was being observed.
                }

                if (workerOnlyCapabilities is not null)
                {
                    _requeuedAt ??= now;
                }
            }
        }

        public void RestartGrace(DateTimeOffset now)
        {
            lock (_lock)
            {
                if (_requeuedAt is not null)
                {
                    _requeuedAt = now;
                }
            }
        }

        /// <summary>Stops tracking once a worker holds the module's lease again.</summary>
        public void ClearRequeued()
        {
            lock (_lock)
            {
                _requeuedAt = null;
            }
        }

        public void Strand(Exception reason)
        {
            lock (_lock)
            {
                if (_strandReason is not null)
                {
                    return;
                }

                _strandReason = reason;
                _requeuedAt = null;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The result arrived while the workers were being checked.
            }
        }

        public CancellationToken Token => _cts.Token;

        public void Arm(string leaseId)
        {
            lock (_lock)
            {
                if (_leaseId == leaseId)
                {
                    return;
                }

                _leaseId = leaseId;
                _requeuedAt = null;
                if (Backstop is not { } backstop)
                {
                    return;
                }

                try
                {
                    _cts.CancelAfter(backstop);
                }
                catch (ObjectDisposedException)
                {
                    // The result arrived while the lease was being observed.
                }
            }
        }

        public void Dispose() => _cts.Dispose();
    }
}

internal sealed class DistributedRoutingException(
    ModuleId moduleId,
    CapabilityRequirement requiredCapabilities,
    int registeredWorkerCount)
    : InvalidOperationException(
        $"No execution route is available for distributed module {moduleId}. " +
        $"Required capabilities: {requiredCapabilities}. " +
        $"Registered external workers: {registeredWorkerCount}.");
