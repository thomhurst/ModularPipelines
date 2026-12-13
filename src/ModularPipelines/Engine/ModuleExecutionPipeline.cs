using Kevlar;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Caching;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Distributed;
using ModularPipelines.Engine.Execution;
using ModularPipelines.Exceptions;
using ModularPipelines.Helpers;
using ModularPipelines.Logging;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.Reporting;
using ModularPipelines.Tracing;

namespace ModularPipelines.Engine;

/// <summary>
/// Orchestrates module execution by applying behaviors based on module configuration.
/// </summary>
/// <remarks>
/// This pipeline reads the module's <see cref="ModuleConfiguration"/> and applies:
/// <list type="bullet">
/// <item>Before/after execution hooks</item>
/// <item>Skip conditions</item>
/// <item>Execution timeout</item>
/// <item>Retry policy</item>
/// <item>Failure handling</item>
/// <item>AlwaysRun behavior (run even on pipeline failure)</item>
/// </list>
/// </remarks>
internal class ModuleExecutionPipeline(
    IModuleResultRepository resultRepository,
    EngineCancellationToken engineCancellationToken,
    IDirectHookInvoker directHookInvoker,
    IModuleConditionHandler moduleConditionHandler,
    IOptions<PipelineOptions> pipelineOptions,
    IModuleCacheResultRepository? cacheResultRepository = null,
    IBuildSystemFormatterProvider? buildSystemFormatterProvider = null,
    RerunFailedPlan? rerunFailedPlan = null,
    TimeProvider? timeProvider = null) : IModuleExecutionPipeline
{
    private readonly IModuleResultRepository _resultRepository = resultRepository;
    private readonly IModuleCacheResultRepository? _cacheResultRepository = cacheResultRepository;
    private readonly EngineCancellationToken _engineCancellationToken = engineCancellationToken;
    private readonly IDirectHookInvoker _directHookInvoker = directHookInvoker;
    private readonly IModuleConditionHandler _moduleConditionHandler = moduleConditionHandler;
    private readonly IOptions<PipelineOptions> _pipelineOptions = pipelineOptions;

    // Module output groups are headed "<Module> ✓ (<duration>)" when the build system supports
    // collapsible blocks, so a trailing "completed successfully" line would only repeat it.
    private readonly bool _groupHeadersShowStatus = buildSystemFormatterProvider?.GetFormatter()
        .GetStartBlockCommand(nameof(ModuleExecutionPipeline)) is not null;

    public async Task<ModuleResult<T>> ExecuteAsync<T>(
        Module<T> module,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        CancellationToken engineCancellationToken,
        Func<CancellationToken, Task>? prepareExecutionAsync = null,
        Func<ModuleResult<T>, CancellationToken, Task>? finalizeExecutionAsync = null,
        bool completeModule = true)
    {
        var logger = moduleContext.Logger;
        var originalCancellationTokenSource = executionContext.ModuleCancellationTokenSource;
        try
        {
            return await ExecuteAndFinalizeAsync(
                    module, executionContext, moduleContext,
                    prepareExecutionAsync, finalizeExecutionAsync, completeModule, engineCancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (logger is IInternalModuleLogger internalLogger)
            {
                internalLogger.SetStatus(executionContext.Status);
            }

            try
            {
                // A module without other output gets no group header, so the results table is then
                // the only other place its outcome appears.
                LogModuleStatus(
                    executionContext,
                    logger,
                    _groupHeadersShowStatus && _pipelineOptions.Value.Console.PrintResults);
            }
            finally
            {
                _cacheResultRepository?.DiscardFingerprint(module);
                DisposeCancellationTokenSources(executionContext, originalCancellationTokenSource);
            }
        }
    }

    private async Task<ModuleResult<T>> ExecuteAndFinalizeAsync<T>(
        Module<T> module,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        Func<CancellationToken, Task>? prepareExecutionAsync,
        Func<ModuleResult<T>, CancellationToken, Task>? finalizeExecutionAsync,
        bool completeModule,
        CancellationToken engineCancellationToken)
    {
        var logger = moduleContext.Logger;
        var moduleName = executionContext.ModuleType.Name;
        var beforeHooksExecuted = false;
        var afterHookInvoked = false;
        ModuleResult<T>.Failure? replacementFailure = null;
        var finalizer = new ModuleExecutionFinalizer<T>(
            module,
            executionContext,
            finalizeExecutionAsync,
            completeModule);

        // Get configuration once at the start
        var config = ((IModule) module).Configuration;
        ModuleCancellationScope? cancellationScope = null;

        try
        {
            // Setup cancellation based on AlwaysRun behavior
            SetupCancellation(config, executionContext, engineCancellationToken);
            cancellationScope = new ModuleCancellationScope(executionContext.ModuleCancellationTokenSource.Token);
            executionContext.ModuleCancellationTokenSource.Token.ThrowIfCancellationRequested();

            var skipDecision = await GetSkipDecisionAsync(
                    module,
                    config,
                    executionContext,
                    moduleContext)
                .ConfigureAwait(false);
            if (skipDecision.ShouldSkip)
            {
                // Call direct skip hook first
                await _directHookInvoker.InvokeSkippedAsync(module, moduleContext, skipDecision, executionContext.ModuleCancellationTokenSource.Token).ConfigureAwait(false);

                var skippedResult = await HandleSkipped(
                        module,
                        executionContext,
                        moduleContext,
                        skipDecision,
                        logger)
                    .ConfigureAwait(false);
                await finalizer.FinalizeAsync(skippedResult).ConfigureAwait(false);
                executionContext.SetTypedResult(skippedResult);
                finalizer.Complete(skippedResult);

                return skippedResult;
            }

            // Check for cancellation after skip check
            executionContext.ModuleCancellationTokenSource.Token.ThrowIfCancellationRequested();
            if (prepareExecutionAsync is not null)
            {
                await prepareExecutionAsync(executionContext.ModuleCancellationTokenSource.Token)
                    .ConfigureAwait(false);
            }

            var reusableResult = await TryUseReusableResultAsync(
                    module,
                    config,
                    executionContext,
                    moduleContext,
                    logger)
                .ConfigureAwait(false);
            if (reusableResult is not null)
            {
                await finalizer.FinalizeAsync(reusableResult).ConfigureAwait(false);
                executionContext.SetTypedResult(reusableResult);
                finalizer.Complete(reusableResult);

                return reusableResult;
            }

            // Execute direct before hook first (virtual override)
            await _directHookInvoker.InvokeBeforeExecuteAsync(module, moduleContext, executionContext.ModuleCancellationTokenSource.Token).ConfigureAwait(false);

            // Only invoke the after hook once execution has started.
            beforeHooksExecuted = true;

            // Mark as processing
            executionContext.Status = ModuleStatus.Running;
            executionContext.StartTime = DateTimeOffset.UtcNow;
            executionContext.Stopwatch.Start();

            LogExecutionStarted(logger, moduleName, executionContext.StartTime);

            // Execute with timeout and retry
            var result = await ExecuteWithPolicies(module, config, executionContext, moduleContext).ConfigureAwait(false);

            // Record successful completion
            executionContext.RecordEndTime();
            executionContext.Status = ModuleStatus.Succeeded;

            ModuleResult<T> moduleResult = ModuleResult<T>.CreateSuccess(result, executionContext);

            afterHookInvoked = true;
            moduleResult = await InvokeAfterExecuteAsync(
                    module,
                    moduleContext,
                    moduleResult,
                    executionContext,
                    executionContext.ModuleCancellationTokenSource.Token)
                .ConfigureAwait(false);

            if (moduleResult is ModuleResult<T>.Failure failure)
            {
                replacementFailure = failure;
                ThrowPreservingStack<T>(failure.Exception);
            }

            await finalizer.FinalizeAsync(moduleResult).ConfigureAwait(false);

            executionContext.SetTypedResult(moduleResult);
            finalizer.Complete(moduleResult);

            // Save to history if applicable
            await SaveResults(
                    module,
                    moduleResult,
                    moduleContext,
                    executionContext.ModuleCancellationTokenSource.Token)
                .ConfigureAwait(false);

            return moduleResult;
        }
        catch (Exception exception) when (!finalizer.HasCompleted)
        {
            var moduleResult = await HandleExecutionFailureAsync(
                    module, config, executionContext, moduleContext, exception,
                    beforeHooksExecuted && !afterHookInvoked, completeModule, replacementFailure)
                .ConfigureAwait(false);
            moduleResult = await FinalizeRecoveredResultAsync(
                    module, config, executionContext, moduleContext, moduleResult, finalizer, completeModule)
                .ConfigureAwait(false);
            executionContext.SetTypedResult(moduleResult);
            finalizer.Complete(moduleResult);

            if (moduleResult.Status != ModuleStatus.Canceled)
            {
                await SaveResults(
                        module,
                        moduleResult,
                        moduleContext,
                        executionContext.ModuleCancellationTokenSource.Token)
                    .ConfigureAwait(false);
            }

            return moduleResult;
        }
        finally
        {
            cancellationScope?.Dispose();
        }
    }

    private static void LogExecutionStarted(ILogger logger, string moduleName, DateTimeOffset startTime)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Module {ModuleName} execution started at {StartTime:O}",
                moduleName,
                startTime);
        }
    }

    private async Task<ModuleResult<T>> HandleExecutionFailureAsync<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        Exception exception,
        bool invokeAfterHook,
        bool completeModule,
        ModuleResult<T>.Failure? replacementFailure = null)
    {
        if (replacementFailure is null)
        {
            executionContext.RecordEndTime();
        }

        // A sibling can cancel the pipeline during OnFailed. Capture cancellation exceptions
        // now, while timeouts still use the pipeline state after the hook.
        ModuleStatus? cancellationStatus = exception is OperationCanceledException
            ? ClassifyExecutionException(config, executionContext, exception)
            : null;

        // Report each failure before recovery or failure-policy handling.
        await _directHookInvoker.InvokeFailedAsync(
                module, moduleContext, exception, executionContext.ModuleCancellationTokenSource.Token)
            .ConfigureAwait(false);
        return await HandleException(
                module, config, executionContext, moduleContext, exception, moduleContext.Logger,
                cancellationStatus, invokeAfterHook, completeModule, replacementFailure)
            .ConfigureAwait(false);
    }

    private async Task<ModuleResult<T>> FinalizeRecoveredResultAsync<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        ModuleResult<T> moduleResult,
        ModuleExecutionFinalizer<T> finalizer,
        bool completeModule)
    {
        try
        {
            await finalizer.FinalizeAsync(moduleResult).ConfigureAwait(false);
        }
        catch (Exception exception) when (!finalizer.HasCompleted)
        {
            // Recovery has already run the after hook. A finalization failure must not run it again.
            moduleResult = await HandleExecutionFailureAsync(
                    module, config, executionContext, moduleContext, exception,
                    invokeAfterHook: false, completeModule)
                .ConfigureAwait(false);
            await finalizer.FinalizeAsync(moduleResult).ConfigureAwait(false);
        }

        return moduleResult;
    }

    private static void DisposeCancellationTokenSources(
        ModuleExecutionContext executionContext,
        CancellationTokenSource originalCancellationTokenSource)
    {
        var activeCancellationTokenSource = executionContext.ModuleCancellationTokenSource;
        activeCancellationTokenSource.Dispose();

        if (!ReferenceEquals(activeCancellationTokenSource, originalCancellationTokenSource))
        {
            originalCancellationTokenSource.Dispose();
        }
    }

    private async Task<SkipDecision> GetSkipDecisionAsync<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext executionContext,
        IModuleContext moduleContext)
    {
        // A required dependency can skip before this module reaches its own conditions.
        var skipDecision = executionContext.SkipResult;
        if (!skipDecision.ShouldSkip)
        {
            var (shouldIgnore, attributeSkipDecision) = await _moduleConditionHandler
                .ShouldIgnore(module, executionContext.ModuleCancellationTokenSource.Token)
                .ConfigureAwait(false);
            if (shouldIgnore)
            {
                skipDecision = attributeSkipDecision ?? SkipDecision.Skip("Module was ignored");
            }
        }

        if (!skipDecision.ShouldSkip && config.SkipCondition is not null)
        {
            skipDecision = await config.SkipCondition(
                    moduleContext,
                    executionContext.ModuleCancellationTokenSource.Token)
                .ConfigureAwait(false);
        }

        return skipDecision;
    }

    private async Task<ModuleResult<T>?> TryUseReusableResultAsync<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        ILogger logger)
    {
        var restoredResult = rerunFailedPlan?.GetResult<T>(module);
        if (restoredResult is not null)
        {
            return UseHistoricalResult(executionContext, restoredResult, SkipDecision.DoNotSkip,
                logger, "Reusing successful result from previous compatible run");
        }

        return await TryUseCachedResultAsync(module, config, executionContext, moduleContext, logger)
            .ConfigureAwait(false);
    }

    private async Task<ModuleResult<T>?> TryUseCachedResultAsync<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        ILogger logger)
    {
        if (_pipelineOptions.Value.RerunFailed
            || _pipelineOptions.Value.DisableModuleCache
            || !config.CacheEnabled
            || _cacheResultRepository is null)
        {
            ModuleActivityTracing.RecordCacheDisabled(executionContext.ModuleActivity);
            return null;
        }

        var cancellationToken = executionContext.ModuleCancellationTokenSource.Token;
        var cachedResult = await TryGetCachedResult(
                module,
                moduleContext,
                logger,
                cancellationToken)
            .ConfigureAwait(false);
        if (cachedResult is null)
        {
            ModuleActivityTracing.RecordCacheMiss(executionContext.ModuleActivity, module.GetType());
            return null;
        }

        var result = UseCachedResult(
            executionContext,
            cachedResult,
            logger);
        ModuleActivityTracing.RecordCacheHit(executionContext.ModuleActivity, module.GetType());
        await _directHookInvoker.InvokeCachedResultAsync(
                module,
                moduleContext,
                result,
                cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    private void SetupCancellation(
        ModuleConfiguration config,
        ModuleExecutionContext executionContext,
        CancellationToken engineCancellationToken)
    {
        // Backend requests already filter failure cancellation for AlwaysRun modules.
        // Standalone AlwaysRun execution retains its independent cancellation source.
        var isAlwaysRun = config.AlwaysRun;
        if (!isAlwaysRun || executionContext.HonorCallerCancellation)
        {
            // Combine caller and original module cancellation with the applicable pipeline token.
            // AlwaysRun requests observe user cancellation but exclude pipeline failure cancellation.
            var originalToken = executionContext.ModuleCancellationTokenSource.Token;
            var pipelineToken = isAlwaysRun
                ? _engineCancellationToken.NonFailureCancellationToken
                : _engineCancellationToken.Token;
            executionContext.ModuleCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                pipelineToken,
                engineCancellationToken,
                originalToken);
        }
    }

    private async Task<ModuleResult<T>> HandleSkipped<T>(
        Module<T> module,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        SkipDecision skipDecision,
        ILogger logger)
    {
        executionContext.Status = ModuleStatus.Skipped;
        executionContext.SkipResult = skipDecision;

        // Check if we should use historical data BEFORE setting completion source
        // For skipped modules with a history repository configured, check for cached results
        if (_resultRepository.IsEnabled
            && executionContext.AllowHistoricalResultWhenSkipped)
        {
            var historicalResult = await TryGetHistoricalResult(module, moduleContext, logger).ConfigureAwait(false);
            if (historicalResult != null)
            {
                return UseHistoricalResult(
                    executionContext,
                    historicalResult,
                    skipDecision,
                    logger,
                    "Using historical result for skipped module");
            }
        }

        var skippedResult = ModuleResult<T>.CreateSkipped(skipDecision, executionContext);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Module {ModuleName} skipped: {Reason}",
                executionContext.ModuleType.Name,
                skipDecision.Reason ?? "No reason provided");
        }

        return skippedResult;
    }

    private async Task<ModuleResult<T>?> TryGetHistoricalResult<T>(
        Module<T> module,
        IModuleContext moduleContext,
        ILogger logger)
    {
        try
        {
            return await _resultRepository.GetResultAsync<T>(module, moduleContext).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            logger.LogWarning(
                exception,
                "Could not read a stored result for module {ModuleName}. The module remains skipped.",
                module.GetType().Name);
            return null;
        }
    }

    private async Task<ModuleResult<T>?> TryGetCachedResult<T>(
        Module<T> module,
        IModuleContext moduleContext,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _cacheResultRepository!
                .GetResultAsync(module, moduleContext, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            logger.LogWarning(
                exception,
                "Could not read a cached result for module {ModuleName}; executing normally",
                module.GetType().Name);
            return null;
        }
    }

    private static ModuleResult<T> UseHistoricalResult<T>(
        ModuleExecutionContext<T> executionContext,
        ModuleResult<T> historicalResult,
        SkipDecision skipDecision,
        ILogger logger,
        string message)
    {
        executionContext.Status = ModuleStatus.RestoredFromHistory;
        executionContext.SkipResult = skipDecision;
        var usedHistoryResult = historicalResult with
        {
            Status = ModuleStatus.RestoredFromHistory,
            ModuleId = ModuleId.FromType(executionContext.ModuleType),
        };
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("{Message}", message);
        }

        return usedHistoryResult;
    }

    private static ModuleResult<T> UseCachedResult<T>(
        ModuleExecutionContext<T> executionContext,
        ModuleResult<T> cachedResult,
        ILogger logger)
    {
        executionContext.Status = ModuleStatus.RestoredFromCache;
        var result = cachedResult with
        {
            Status = ModuleStatus.RestoredFromCache,
            ModuleId = ModuleId.FromType(executionContext.ModuleType),
        };
        logger.LogDebug("Using cached module result");
        return result;
    }

    private async Task<T> ExecuteWithPolicies<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext)
    {
        var timeout = GetTimeout(config);
        LogTimeoutConfiguration(config, timeout, moduleContext.Logger);

        var cancellationToken = executionContext.ModuleCancellationTokenSource.Token;

        // Get resilience shield if applicable
        var shouldRetryAsync = config.RetryConfiguration?.ShouldRetryAsync;
        var policyExecutionState = new PolicyExecutionState();
        var resilienceShield = GetResilienceShield(
            config,
            moduleContext,
            shouldRetryAsync is null ? null : _ => policyExecutionState.RetryAllowed);
        using var retryCancellationTokenSource = resilienceShield is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Keep timeout enforcement inside the resilience shield so each attempt gets a fresh budget
        // and shield-owned backoff delays are not mistaken for unresponsive module execution.
        Task<T> ExecuteModuleAttempt(CancellationToken ct) => ExecuteModuleAttemptWithRetryAsync(
            module,
            config.RetryConfiguration,
            executionContext,
            moduleContext,
            timeout,
            retryCancellationTokenSource,
            policyExecutionState,
            ct);

        T result;
        try
        {
            result = resilienceShield != null
                ? await resilienceShield.ExecuteAsync(
                    async shieldToken => await ExecuteModuleAttempt(shieldToken).ConfigureAwait(false),
                    retryCancellationTokenSource!.Token).ConfigureAwait(false)
                : await ExecuteModuleAttempt(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (policyExecutionState.AbandonedAttemptTimeout is not null
                                                 && !cancellationToken.IsCancellationRequested)
        {
            return ThrowPreservingStack<T>(policyExecutionState.AbandonedAttemptTimeout);
        }
        finally
        {
            ModuleActivityTracing.RecordModuleRetries(
                executionContext.ModuleType,
                Math.Max(0, executionContext.AttemptCount - 1));
        }

        if (policyExecutionState.AbandonedAttemptTimeout is { } abandonedAttemptTimeout)
        {
            return ThrowPreservingStack<T>(abandonedAttemptTimeout);
        }

        return result;
    }

    private async Task<T> ExecuteModuleAttemptWithRetryAsync<T>(
        Module<T> module,
        ModuleRetryConfiguration? retryConfiguration,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        TimeSpan timeout,
        CancellationTokenSource? retryCancellationTokenSource,
        PolicyExecutionState policyExecutionState,
        CancellationToken cancellationToken)
    {
        if (policyExecutionState.AbandonedAttemptTimeout is { } abandonedAttemptTimeout)
        {
            return ThrowPreservingStack<T>(abandonedAttemptTimeout);
        }

        executionContext.RecordAttempt();
        var shouldRetryAsync = retryConfiguration?.ShouldRetryAsync;
        try
        {
            return await ExecuteModuleAttemptAsync(
                module,
                executionContext,
                moduleContext,
                timeout,
                retryCancellationTokenSource,
                policyExecutionState,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (shouldRetryAsync is not null)
        {
            // Keep predicate failures out of the retry policy. Kevlar's handling predicates
            // are synchronous, so await the decision before passing the failure to its shield.
            policyExecutionState.RetryAllowed = false;
            if (!cancellationToken.IsCancellationRequested
                && policyExecutionState.AbandonedAttemptTimeout is null
                && executionContext.Attempt <= retryConfiguration!.Count)
            {
                policyExecutionState.RetryAllowed = await shouldRetryAsync(
                    moduleContext, exception, executionContext.Attempt, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
    }

    private static void LogTimeoutConfiguration(
        ModuleConfiguration config,
        TimeSpan timeout,
        ILogger logger)
    {
        if (config.Timeout is not null)
        {
            return;
        }

        if (timeout == Timeout.InfiniteTimeSpan)
        {
            logger.LogTrace("No module timeout configured. The pipeline default timeout is disabled");
            return;
        }

        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("No module timeout configured. Using pipeline default timeout {Timeout}", timeout);
        }
    }

    private async Task<T> ExecuteModuleAttemptAsync<T>(
        Module<T> module,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        TimeSpan timeout,
        CancellationTokenSource? retryCancellationTokenSource,
        PolicyExecutionState policyExecutionState,
        CancellationToken cancellationToken)
    {
        var timeoutResult = await TimeoutHelper.ExecuteWithTimeoutAndDetailsAsync(
            async attemptToken =>
            {
                // The async invocation scopes this token to the attempt and its children.
                executionContext.CurrentCancellationToken = attemptToken;
                using var attemptScope = new ModuleCancellationScope(attemptToken);
                return await module.ExecuteAsync(moduleContext, attemptToken).ConfigureAwait(false);
            },
            timeout == Timeout.InfiniteTimeSpan ? null : timeout,
            cancellationToken,
            _pipelineOptions.Value.ModuleCancellationGracePeriod,
            timeProvider).ConfigureAwait(false);

        if (!timeoutResult.TimedOut)
        {
            return timeoutResult.Value!;
        }

        var timeoutException = new ModuleTimeoutException(
            executionContext.ModuleType,
            timeout,
            timeoutResult.ElapsedTime,
            timeoutResult.WasCancellationTokenRespected);

        if (!timeoutResult.WasCancellationTokenRespected)
        {
            policyExecutionState.AbandonedAttemptTimeout = timeoutException;
            // Cancel the shield before its retry delay because re-entering this module while
            // the abandoned attempt is active is unsafe.
            retryCancellationTokenSource?.Cancel();
        }

        throw timeoutException;
    }

    private static T ThrowPreservingStack<T>(Exception exception)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo
            .Capture(exception)
            .Throw();
        throw new System.Diagnostics.UnreachableException();
    }

    private TimeSpan GetTimeout(ModuleConfiguration config)
    {
        return config.Timeout ?? _pipelineOptions.Value.DefaultModuleTimeout;
    }

    private static Shield? GetResilienceShield(
        ModuleConfiguration config,
        IModuleContext moduleContext,
        Func<Exception, bool>? shouldRetry)
    {
        if (config.ResilienceShieldFactory != null)
        {
            return config.ResilienceShieldFactory(moduleContext);
        }

        if (config.RetryConfiguration != null)
        {
            return ModuleRetryShieldFactory.Create(config.RetryConfiguration, shouldRetry);
        }

        // Check if default retry count is configured
        var defaultRetryCount = moduleContext.Services.Options.DefaultRetryCount;
        if (defaultRetryCount > 0)
        {
            return ModuleRetryShieldFactory.Create(new ModuleRetryConfiguration(
                defaultRetryCount,
                ModuleRetryConfiguration.DefaultBaseDelay,
                ModuleRetryConfiguration.DefaultMaxDelay,
                ShouldRetry: null));
        }

        return null;
    }

    private async Task SaveResults<T>(
        Module<T> module,
        ModuleResult<T> result,
        IModuleContext moduleContext,
        CancellationToken cancellationToken)
    {
        await SaveToResultRepository(module, result, moduleContext, cancellationToken).ConfigureAwait(false);
        await SaveToModuleCache(module, result, moduleContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveToResultRepository<T>(
        Module<T> module,
        ModuleResult<T> result,
        IModuleContext moduleContext,
        CancellationToken cancellationToken)
    {
        if (!_resultRepository.IsEnabled)
        {
            return;
        }

        try
        {
            await _resultRepository.SaveResultAsync(module, result, moduleContext, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            moduleContext.Logger.LogError(e, "Error saving module result to repository");
        }
    }

    private async Task SaveToModuleCache<T>(
        Module<T> module,
        ModuleResult<T> result,
        IModuleContext moduleContext,
        CancellationToken cancellationToken)
    {
        if (_pipelineOptions.Value.RerunFailed
            || _pipelineOptions.Value.DisableModuleCache
            || !((IModule) module).Configuration.CacheEnabled
            || _cacheResultRepository is null)
        {
            return;
        }

        try
        {
            await _cacheResultRepository
                .SaveResultAsync(module, result, moduleContext, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (moduleContext.Logger.IsEnabled(LogLevel.Debug))
            {
                moduleContext.Logger.LogDebug(
                    "Module cache save canceled for module {ModuleName}",
                    module.GetType().Name);
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            moduleContext.Logger.LogError(e, "Error saving module result to module cache");
        }
    }

    private async Task<ModuleResult<T>> InvokeAfterExecuteAsync<T>(
        Module<T> module,
        IModuleContext moduleContext,
        ModuleResult<T> moduleResult,
        ModuleExecutionContext<T> executionContext,
        CancellationToken cancellationToken)
    {
        // Commands must use the hook's token, including uncanceled failure cleanup.
        using var cancellationScope = new ModuleCancellationScope(cancellationToken);
        var previousProvisionalResult = module.SetProvisionalResult(moduleResult);
        try
        {
            var replacement = await _directHookInvoker
                .InvokeAfterExecuteAsync(module, moduleContext, moduleResult, cancellationToken)
                .ConfigureAwait(false);
            if (replacement is null)
            {
                return moduleResult;
            }

            var status = replacement switch
            {
                ModuleResult<T>.Success => ModuleStatus.Succeeded,
                ModuleResult<T>.Skipped => ModuleStatus.Skipped,
                ModuleResult<T>.Failure when moduleResult is ModuleResult<T>.Failure => moduleResult.Status,
                _ => ModuleStatus.Failed,
            };
            var normalized = replacement with
            {
                Name = moduleResult.Name,
                TypeName = moduleResult.TypeName,
                ModuleId = moduleResult.ModuleId,
                ModuleType = moduleResult.ModuleType,
                WorkerId = moduleResult.WorkerId,
                StartTime = moduleResult.StartTime,
                EndTime = moduleResult.EndTime,
                Duration = moduleResult.Duration,
                Status = status,
            };
            if (normalized is ModuleResult<T>.Skipped skipped)
            {
                await _directHookInvoker.InvokeSkippedAsync(module, moduleContext, skipped.Decision, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Commit replacement state only after its hooks have completed successfully.
            executionContext.Status = normalized.Status;
            executionContext.Exception = normalized.ExceptionOrDefault;
            executionContext.SkipResult = normalized.SkipDecisionOrDefault ?? SkipDecision.DoNotSkip;

            return normalized;
        }
        catch (Exception afterHookException)
        {
            moduleContext.Logger.LogError(afterHookException, "Error in OnAfterExecuteAsync hook");
            return moduleResult;
        }
        finally
        {
            module.RestoreProvisionalResult(previousProvisionalResult);
        }
    }

    private async Task<ModuleResult<T>> HandleException<T>(
        Module<T> module,
        ModuleConfiguration config,
        ModuleExecutionContext<T> executionContext,
        IModuleContext moduleContext,
        Exception exception,
        ILogger logger,
        ModuleStatus? cancellationStatus,
        bool invokeAfterHook,
        bool completeModule = true,
        ModuleResult<T>.Failure? replacementFailure = null)
    {
        executionContext.Exception = exception;

        executionContext.Status = cancellationStatus ?? ClassifyExecutionException(config, executionContext, exception);

        // Expected cancellations (for example FailFast stopping in-flight siblings) are not failures:
        // logging them as errors would surface spurious build-system error annotations. A module's
        // own timeout stays an error even when the pipeline was canceled meanwhile.
        if (executionContext.Status == ModuleStatus.Canceled
            && exception is not ModuleTimeoutException)
        {
            logger.LogInformation(
                "Module canceled after {Duration}: {Reason}",
                executionContext.Duration.ToDisplayString(),
                exception.Message);
        }
        else
        {
            logger.LogError(exception, "Module failed after {Duration}", executionContext.Duration.ToDisplayString());
        }

        // Use the enhanced exception type for detailed timeout logging.
        if (exception is ModuleTimeoutException timeoutException)
        {
            if (!timeoutException.WasCancellationTokenRespected)
            {
                logger.LogWarning(
                    "Module {ModuleName} did not complete within the cancellation grace period; timeout enforcement stopped waiting after {ElapsedTime}",
                    executionContext.ModuleType.Name,
                    timeoutException.ElapsedTime.ToDisplayString());
            }
        }
        // Check if we should ignore failures
        if (config.IgnoreFailuresCondition != null
            && (executionContext.Status != ModuleStatus.Canceled
                || exception is ModuleTimeoutException))
        {
            var moduleToken = executionContext.ModuleCancellationTokenSource.Token;
            try
            {
                if (await config.IgnoreFailuresCondition(moduleContext, exception, moduleToken).ConfigureAwait(false))
                {
                    logger.LogDebug("Ignoring failures in this module and continuing...");
                    // Keep the failure variant so the after hook can still recover its value.
                    executionContext.Status = ModuleStatus.FailureIgnored;
                }
            }
            catch (OperationCanceledException cancellation) when (
                moduleToken.IsCancellationRequested && cancellation.CancellationToken == moduleToken)
            {
                // A canceled predicate made no ignore decision. Recover or publish the original failure.
            }
        }

        var result = CreateFailureResult(exception, executionContext, replacementFailure);
        if (invokeAfterHook)
        {
            // Let recovery finish before publishing a failure or canceling dependent modules.
            result = await InvokeAfterExecuteAsync(
                    module,
                    moduleContext,
                    result,
                    executionContext,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (result.Status == ModuleStatus.Canceled)
        {
            logger.LogInformation("Pipeline has been canceled");
            return result;
        }

        if (result is not ModuleResult<T>.Failure failure
            || result.Status == ModuleStatus.FailureIgnored)
        {
            return result;
        }

        // Publish the final failure before cancelling and throwing.
        executionContext.SetTypedResult(result);
        if (completeModule)
        {
            module.CompletionSource.TrySetResult(result);
        }

        // Cancel the pipeline and propagate
        CancelPipelineAndThrow(executionContext, moduleContext, failure.Exception, logger);

        // This won't be reached, but compiler needs it
        throw exception;
    }

    private static ModuleResult<T> CreateFailureResult<T>(
        Exception exception,
        ModuleExecutionContext<T> executionContext,
        ModuleResult<T>.Failure? replacementFailure)
    {
        return replacementFailure is null
            ? ModuleResult<T>.CreateFailure(exception, executionContext)
            : replacementFailure with { Status = executionContext.Status };
    }

    private ModuleStatus ClassifyExecutionException(
        ModuleConfiguration config,
        ModuleExecutionContext executionContext,
        Exception exception)
    {
        if (executionContext.HonorCallerCancellation
            && WorkerCancellationClassifier.IsExpected(exception, executionContext.ModuleCancellationTokenSource.Token))
        {
            return ModuleStatus.Canceled;
        }

        return ClassifyException(config, exception);
    }

    // Internal so tests can pin that classification depends only on the exception and the
    // module configuration, never on how long the attempt took.
    internal ModuleStatus ClassifyException(
        ModuleConfiguration config,
        Exception exception)
    {
        if (!config.AlwaysRun
            && IsPipelineCanceled(exception))
        {
            return ModuleStatus.Canceled;
        }

        return exception is ModuleTimeoutException
            ? ModuleStatus.TimedOut
            : ModuleStatus.Failed;
    }

    private bool IsPipelineCanceled(Exception exception)
    {
        return exception is OperationCanceledException or ModuleTimeoutException
               && _engineCancellationToken.IsCanceled;
    }

    private void CancelPipelineAndThrow(
        ModuleExecutionContext executionContext,
        IModuleContext moduleContext,
        Exception exception,
        ILogger logger)
    {
        ((IInternalModuleLogger) logger).SetException(exception);

        var moduleFailedException = new ModuleFailedException(
            executionContext.ModuleType,
            exception,
            wasLogged: true);

        // The distributed master decides when to cancel after collecting the published result.
        if (DistributedAssignmentExecutionScope.Owns(executionContext.Module))
        {
            _engineCancellationToken.RecordException(moduleFailedException);
        }
        else if (moduleContext.Services.Options.FailureMode == FailureMode.FailFast)
        {
            logger.LogDebug("Module failed. Cancelling the pipeline");
            _engineCancellationToken.CancelWithException(moduleFailedException);
        }
        else
        {
            logger.LogDebug("Module failed. Waiting for all modules to complete");
            _engineCancellationToken.RecordException(moduleFailedException);
        }

        executionContext.SetException(moduleFailedException);
        throw moduleFailedException;
    }

    private sealed class ModuleExecutionFinalizer<T>(
        Module<T> module,
        ModuleExecutionContext executionContext,
        Func<ModuleResult<T>, CancellationToken, Task>? finalizeExecutionAsync,
        bool completeModule)
    {
        public bool HasCompleted { get; private set; }

        public async Task FinalizeAsync(ModuleResult<T> result)
        {
            if (finalizeExecutionAsync is null)
            {
                return;
            }

            var previousProvisionalResult = module.SetProvisionalResult(result);
            try
            {
                await finalizeExecutionAsync(
                        result,
                        executionContext.ModuleCancellationTokenSource.Token)
                    .ConfigureAwait(false);
                // A throwing finalizer must still pass through normal module failure handling.
                HasCompleted = true;
            }
            finally
            {
                module.RestoreProvisionalResult(previousProvisionalResult);
            }
        }

        public void Complete(ModuleResult<T> result)
        {
            if (completeModule)
            {
                module.CompletionSource.TrySetResult(result);
            }
        }
    }

    private sealed class PolicyExecutionState
    {
        public bool RetryAllowed { get; set; } = true;

        public ModuleTimeoutException? AbandonedAttemptTimeout { get; set; }
    }

    internal static void LogModuleStatus(
        ModuleExecutionContext executionContext,
        ILogger logger,
        bool groupHeadersShowStatus)
    {
        var moduleName = executionContext.ModuleType.Name;
        var message = StatusDisplayProvider.FormatStatusMessage(moduleName, executionContext.Status);

        var logLevel = executionContext.Status switch
        {
            ModuleStatus.NotStarted => LogLevel.Warning,
            ModuleStatus.Running => LogLevel.Error,
            ModuleStatus.Succeeded => LogLevel.Information,
            ModuleStatus.Failed => LogLevel.Error,
            ModuleStatus.TimedOut => LogLevel.Error,
            ModuleStatus.Skipped => LogLevel.Information,
            ModuleStatus.Unknown => LogLevel.Error,
            ModuleStatus.FailureIgnored => LogLevel.Warning,
            ModuleStatus.Canceled => LogLevel.Error,
            ModuleStatus.DependencyFailed => LogLevel.Error,
            ModuleStatus.RestoredFromHistory => LogLevel.Information,
            ModuleStatus.RestoredFromCache => LogLevel.Information,
            _ => LogLevel.Error,
        };

        // The group header already shows these outcomes, so the console skips them while other
        // logging providers still receive them at their normal level.
        var shownInGroupHeader = groupHeadersShowStatus
            && executionContext.Status is ModuleStatus.Succeeded
                or ModuleStatus.Skipped
                or ModuleStatus.RestoredFromHistory
                or ModuleStatus.RestoredFromCache;
        logger.LogStatus(logLevel, message, shownInGroupHeader);
    }
}
