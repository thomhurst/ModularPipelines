using ModularPipelines.Reporting;
using Microsoft.Extensions.Logging;
using ModularPipelines.Context;
using ModularPipelines.Caching;
using ModularPipelines.Configuration;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Execution;
using ModularPipelines.Enums;
using ModularPipelines.Exceptions;
using ModularPipelines.Helpers;
using ModularPipelines.Logging;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using Moq;
using OptionsFactory = Microsoft.Extensions.Options.Options;
using PipelineEngineCancellationToken = ModularPipelines.Engine.EngineCancellationToken;

namespace ModularPipelines.UnitTests.Engine;

public class ModuleExecutionPipelineTests
{
    private sealed class TrackingCacheRepository : IModuleCacheResultRepository
    {
        public int DiscardCount { get; private set; }

        public CancellationToken ReadCancellationToken { get; private set; }

        public CancellationToken WriteCancellationToken { get; private set; }

        public Task SaveResultAsync<T>(
            Module<T> module,
            ModuleResult<T> moduleResult,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            WriteCancellationToken = cancellationToken;
            return Task.CompletedTask;
        }

        public Task<ModuleResult<T>?> GetResultAsync<T>(
            Module<T> module,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            ReadCancellationToken = cancellationToken;
            return Task.FromResult<ModuleResult<T>?>(null);
        }

        public void DiscardFingerprint(IModule module)
        {
            DiscardCount++;
        }
    }

    private class SuccessfulModule : Module<int>
    {
        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(42);
        }
    }

    private class TimeoutExceptionModule : Module<int>
    {
        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            return Task.FromException<int>(new ModuleTimeoutException(
                GetType(),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),
                wasCancellationTokenRespected: false));
        }
    }

    private class FailingModule : Module<int>
    {
        public Exception Failure { get; } = new InvalidOperationException("Original execution failure");

        protected internal override Task<int> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
            => Task.FromException<int>(Failure);
    }

    private sealed class IgnoredFailingModule : FailingModule
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module.WithIgnoreFailures();
    }

    [Test]
    [Arguments(ModuleStatus.Succeeded)]
    [Arguments(ModuleStatus.Failed)]
    [Arguments(ModuleStatus.FailureIgnored)]
    public async Task ExecuteAsync_ThrowingSkipInvokerPreservesOriginalResultAndContext(ModuleStatus originalStatus)
    {
        Module<int> module = originalStatus switch
        {
            ModuleStatus.Failed => new FailingModule(),
            ModuleStatus.FailureIgnored => new IgnoredFailingModule(),
            _ => new SuccessfulModule(),
        };
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        var originalException = (module as FailingModule)?.Failure;
        var logger = new Mock<IInternalModuleLogger>();
        var services = new Mock<IServicesContext>();
        services.SetupGet(x => x.Options).Returns(new PipelineOptions());
        var moduleContext = new Mock<IModuleContext>();
        moduleContext.SetupGet(x => x.Logger).Returns(logger.Object);
        moduleContext.SetupGet(x => x.Services).Returns(services.Object);
        var hooks = new Mock<IDirectHookInvoker>();
        ModuleResult<int>? originalResult = null;
        hooks.Setup(x => x.InvokeAfterExecuteAsync(
                module, moduleContext.Object, It.IsAny<ModuleResult<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Module<int> _, IModuleContext _, ModuleResult<int> result, CancellationToken _) =>
            {
                originalResult = result;
                return new ModuleResult<int>.Skipped(SkipDecision.Skip("Replacement skip"))
                {
                    Name = result.Name,
                    Duration = result.Duration,
                    StartTime = result.StartTime,
                    EndTime = result.EndTime,
                    Status = ModuleStatus.Skipped,
                };
            });
        hooks.Setup(x => x.InvokeSkippedAsync(
                module, moduleContext.Object, It.IsAny<SkipDecision>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Skip invoker failed"));
        var conditions = new Mock<IModuleConditionHandler>();
        conditions.Setup(x => x.ShouldIgnore(module, It.IsAny<CancellationToken>())).ReturnsAsync((false, null));
        using var engineCancellation = new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        var pipeline = new ModuleExecutionPipeline(
            Mock.Of<IModuleResultRepository>(), engineCancellation, hooks.Object, conditions.Object,
            OptionsFactory.Create(new PipelineOptions()));

        var execution = pipeline.ExecuteAsync(module, executionContext, moduleContext.Object, CancellationToken.None);
        if (originalStatus == ModuleStatus.Failed)
        {
            await Assert.ThrowsAsync<ModuleFailedException>(() => execution);
        }
        else
        {
            await execution;
        }

        var publishedResult = await module;
        using (Assert.Multiple())
        {
            await Assert.That(publishedResult).IsSameReferenceAs(originalResult);
            await Assert.That(publishedResult.Status).IsEqualTo(originalStatus);
            await Assert.That(publishedResult.ExceptionOrDefault).IsSameReferenceAs(originalException);
            await Assert.That(executionContext.Status).IsEqualTo(originalStatus);
            await Assert.That(executionContext.Exception).IsSameReferenceAs(originalException);
            await Assert.That(executionContext.SkipResult).IsSameReferenceAs(SkipDecision.DoNotSkip);
            await Assert.That(engineCancellation.IsCancellationRequested).IsEqualTo(originalStatus == ModuleStatus.Failed);
            await Assert.That(engineCancellation.OriginalException?.InnerException)
                .IsSameReferenceAs(originalStatus == ModuleStatus.Failed ? originalException : null);
        }

        logger.Verify(x => x.SetStatus(originalStatus), Times.Once);
        hooks.Verify(x => x.InvokeSkippedAsync(
            module, moduleContext.Object, It.IsAny<SkipDecision>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class IgnoredTimeoutExceptionModule : TimeoutExceptionModule
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithIgnoreFailures();
    }

    private class CancellationModule : Module<int>
    {
        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            return Task.FromException<int>(new OperationCanceledException());
        }
    }

    private sealed class ElapsedCancellationModule : CancellationModule
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithTimeout(TimeSpan.FromMilliseconds(5));
    }

    private sealed class CancelablePredicateModule : CancellationModule
    {
        public Exception? OriginalFailure { get; private set; }

        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithIgnoreFailuresWhen((_, exception, token) =>
            {
                OriginalFailure = exception;
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(true);
            });
    }

    private sealed class IgnoredCancellationModule : CancellationModule
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithIgnoreFailures();
    }

    private sealed class AlwaysRunTimeoutExceptionModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithAlwaysRun();

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            return Task.FromException<int>(new ModuleTimeoutException(
                GetType(),
                TimeSpan.FromSeconds(1)));
        }
    }

    private sealed class AlwaysRunElapsedCancellationModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithAlwaysRun();

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            return Task.FromException<int>(new OperationCanceledException());
        }
    }

    [Test]
    public async Task ExecuteAsync_ClassifiesLateTimeoutAsCanceled()
    {
        var module = new TimeoutExceptionModule();
        var logger = new Mock<IInternalModuleLogger>();
        var result = await ExecuteAfterPipelineCancellation(
            module,
            cancelPipelineInFailureHook: true,
            logger: logger);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.Canceled);
        logger.Verify(x => x.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString()!
                .Contains("did not complete within the cancellation grace period", StringComparison.Ordinal)),
            null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_ClassifiesPipelineCancellationAsCanceled()
    {
        var module = new ElapsedCancellationModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());

        var result = await ExecuteAfterPipelineCancellation(module, executionContext);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.Canceled);
    }

    [Test]
    public async Task ExecuteAsync_LogsTimeoutAtErrorWhenPipelineIsCanceledMeanwhile()
    {
        var module = new TimeoutExceptionModule();
        var logger = new Mock<IInternalModuleLogger>();

        var result = await ExecuteAfterPipelineCancellation(
            module,
            cancelPipelineInFailureHook: true,
            logger: logger);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.Canceled);
        logger.Verify(x => x.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString()!
                .StartsWith("Module failed after", StringComparison.Ordinal)),
            It.IsAny<ModuleTimeoutException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_LogsPipelineCancellationAtInformationNotError()
    {
        var module = new ElapsedCancellationModule();
        var logger = new Mock<IInternalModuleLogger>();

        var result = await ExecuteAfterPipelineCancellation(module, logger: logger);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.Canceled);
        // Status lines are excluded from build-system annotations; any other error would be annotated.
        logger.Verify(x => x.Log(
            LogLevel.Error,
            It.Is<EventId>(eventId => !ModuleLogEvents.IsBuildIssueSuppressed(eventId)),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
        logger.Verify(x => x.Log(
            LogLevel.Information,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString()!
                .StartsWith("Module canceled after", StringComparison.Ordinal)),
            null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_DoesNotIgnorePipelineCancellationWithoutTimeout()
    {
        var module = new IgnoredCancellationModule();

        var result = await ExecuteAfterPipelineCancellation(module);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.Canceled);
    }

    [Test]
    public async Task ExecuteAsync_HonorsIgnoredTimeoutAfterPipelineCancellation()
    {
        var module = new IgnoredTimeoutExceptionModule();
        var logger = new Mock<IInternalModuleLogger>();

        var result = await ExecuteAfterPipelineCancellation(
            module,
            cancelPipelineInFailureHook: true,
            logger: logger);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.FailureIgnored);
        logger.Verify(x => x.SetStatus(ModuleStatus.FailureIgnored), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_ClassifiesAlwaysRunTimeoutIndependentlyOfPipelineCancellation()
    {
        var module = new AlwaysRunTimeoutExceptionModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());

        await Assert.That(async () => await ExecuteAfterPipelineCancellation(module, executionContext))
            .Throws<ModuleFailedException>();

        await Assert.That(executionContext.Status).IsEqualTo(ModuleStatus.TimedOut);
    }

    [Test]
    public async Task ExecuteAsync_ReportsUnrelatedCancellationAsFailureWhenPipelineCancelsInFailureHook()
    {
        var module = new CancellationModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        var logger = new Mock<IInternalModuleLogger>();

        await Assert.That(async () => await ExecuteAfterPipelineCancellation(
                module, executionContext, cancelPipelineInFailureHook: true, logger: logger))
            .Throws<ModuleFailedException>();

        await Assert.That(executionContext.Status).IsEqualTo(ModuleStatus.Failed);
        logger.Verify(x => x.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.Is<Exception>(ex => ex is OperationCanceledException),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_PreservesFailureThroughRecoveryWhenIgnorePredicateObservesCancellation()
    {
        var module = new CancelablePredicateModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        ModuleResult<int>? afterResult = null;

        await Assert.That(async () => await ExecuteAfterPipelineCancellation(
                module, executionContext, cancelPipelineInFailureHook: true, onAfter: result => afterResult = result))
            .Throws<ModuleFailedException>();

        var failure = await Assert.That(afterResult).IsTypeOf<ModuleResult<int>.Failure>();
        await Assert.That(failure!.Exception).IsSameReferenceAs(module.OriginalFailure);
        await Assert.That(executionContext.TypedExecutionTask.IsCompletedSuccessfully).IsTrue();
        await Assert.That(await executionContext.TypedExecutionTask).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task ExecuteAsync_HonorsIgnoreDecisionWhenPipelineCancelsInFailureHook()
    {
        var result = await ExecuteAfterPipelineCancellation(
            new IgnoredCancellationModule(), cancelPipelineInFailureHook: true);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.FailureIgnored);
    }

    [Test]
    public async Task ExecuteAsync_DoesNotClassifyAlwaysRunElapsedCancellationAsTimeout()
    {
        // The status comes from the cancellation source, not from how long the attempt took.
        var module = new AlwaysRunElapsedCancellationModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());

        await Assert.That(async () => await ExecuteAfterPipelineCancellation(module, executionContext))
            .Throws<ModuleFailedException>();

        await Assert.That(executionContext.Status).IsEqualTo(ModuleStatus.Failed);
    }

    private sealed class AlwaysRunTinyTimeoutModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithAlwaysRun()
            .WithTimeout(TimeSpan.FromMilliseconds(5));

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(42);
        }
    }

    [Test]
    public async Task ClassifyException_UsesTheExceptionNotTheAttemptDuration()
    {
        // The module never executes here, so its 5 ms deadline cannot race the classifier.
        // Any real attempt would outlive that timeout; the status still follows the exception:
        // a pipeline cancellation stays Failed for an always-run module and only a genuine
        // ModuleTimeoutException becomes TimedOut.
        var module = new AlwaysRunTinyTimeoutModule();
        var configuration = ((IModule) module).Configuration;
        using var engineCancellationToken =
            new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        engineCancellationToken.CancelWithException(new InvalidOperationException("Prior module failure"));
        var pipeline = new ModuleExecutionPipeline(
            Mock.Of<IModuleResultRepository>(),
            engineCancellationToken,
            Mock.Of<IDirectHookInvoker>(),
            Mock.Of<IModuleConditionHandler>(),
            OptionsFactory.Create(new PipelineOptions()));

        using (Assert.Multiple())
        {
            await Assert.That(configuration.Timeout).IsEqualTo(TimeSpan.FromMilliseconds(5));
            await Assert.That(pipeline.ClassifyException(configuration, new OperationCanceledException()))
                .IsEqualTo(ModuleStatus.Failed);
            await Assert.That(pipeline.ClassifyException(
                    configuration,
                    new ModuleTimeoutException(module.GetType(), configuration.Timeout!.Value)))
                .IsEqualTo(ModuleStatus.TimedOut);
        }
    }

    [Test]
    public async Task ExecuteAsync_DisposesOriginalAndLinkedCancellationTokenSources()
    {
        var module = new SuccessfulModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        var originalCancellationTokenSource = executionContext.ModuleCancellationTokenSource;
        var logger = new Mock<IModuleLogger>();
        logger.Setup(x => x.IsEnabled(LogLevel.Trace)).Returns(true);
        var services = new Mock<IServicesContext>();
        services.SetupGet(x => x.Options).Returns(new PipelineOptions());
        var moduleContext = new Mock<IModuleContext>();
        moduleContext.SetupGet(x => x.Logger).Returns(logger.Object);
        moduleContext.SetupGet(x => x.Services).Returns(services.Object);

        var resultRepository = new Mock<IModuleResultRepository>();
        resultRepository.SetupGet(x => x.IsEnabled).Returns(false);
        var directHookInvoker = new Mock<IDirectHookInvoker>();
        directHookInvoker
            .Setup(x => x.InvokeBeforeExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        directHookInvoker
            .Setup(x => x.InvokeAfterExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<ModuleResult<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleResult<int>?) null);
        using var engineCancellationToken =
            new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        var moduleConditionHandler = new Mock<IModuleConditionHandler>();
        moduleConditionHandler
            .Setup(x => x.ShouldIgnore(module, It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, null));
        var pipeline = new ModuleExecutionPipeline(
            resultRepository.Object,
            engineCancellationToken,
            directHookInvoker.Object,
            moduleConditionHandler.Object,
            OptionsFactory.Create(new PipelineOptions()));

        await pipeline.ExecuteAsync(
            module,
            executionContext,
            moduleContext.Object,
            CancellationToken.None);

        var linkedCancellationTokenSource = executionContext.ModuleCancellationTokenSource;
        Assert.Throws<ObjectDisposedException>(() => _ = originalCancellationTokenSource.Token);
        Assert.Throws<ObjectDisposedException>(() => _ = linkedCancellationTokenSource.Token);
        logger.Verify(x => x.Log(
            LogLevel.Trace,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString()!.StartsWith("No module timeout configured.")),
            null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        logger.Verify(x => x.Log(
            LogLevel.Debug,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString()!.StartsWith("No module timeout configured.")),
            null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    private sealed class CachedSuccessfulModule : SuccessfulModule
    {
        protected override void Configure(ModularPipelines.ModuleConfigurationBuilder module) => module
                .WithCacheKeyPart("v1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExecuteAsync_LogsExpectedSkipStatusAsInformation(bool historyReadFails)
    {
        var module = new SuccessfulModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        var logger = new Mock<IInternalModuleLogger>();
        var services = new Mock<IServicesContext>();
        services.SetupGet(x => x.Options).Returns(new PipelineOptions());
        var moduleContext = new Mock<IModuleContext>();
        moduleContext.SetupGet(x => x.Logger).Returns(logger.Object);
        moduleContext.SetupGet(x => x.Services).Returns(services.Object);

        var resultRepository = new Mock<IModuleResultRepository>();
        resultRepository.SetupGet(x => x.IsEnabled).Returns(historyReadFails);
        var readError = new IOException("Could not read module history");
        if (historyReadFails)
        {
            resultRepository.Setup(x => x.GetResultAsync(module, moduleContext.Object, It.IsAny<CancellationToken>()))
                .ThrowsAsync(readError);
        }

        var skipDecision = SkipDecision.Skip("Configured skip");
        var directHookInvoker = new Mock<IDirectHookInvoker>();
        directHookInvoker
            .Setup(x => x.InvokeSkippedAsync(
                module,
                moduleContext.Object,
                skipDecision,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var engineCancellationToken =
            new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        var moduleConditionHandler = new Mock<IModuleConditionHandler>();
        moduleConditionHandler
            .Setup(x => x.ShouldIgnore(module, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, skipDecision));
        var pipeline = new ModuleExecutionPipeline(
            resultRepository.Object,
            engineCancellationToken,
            directHookInvoker.Object,
            moduleConditionHandler.Object,
            OptionsFactory.Create(new PipelineOptions()));

        var result = await pipeline.ExecuteAsync(
            module,
            executionContext,
            moduleContext.Object,
            CancellationToken.None);

        await Assert.That(result.Status).IsEqualTo(ModuleStatus.Skipped);
        if (historyReadFails)
        {
            logger.Verify(x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state!.ToString() ==
                    $"Could not read a stored result for module {nameof(SuccessfulModule)}. The module remains skipped."),
                readError,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        }

        var expectedMessage = StatusDisplayProvider.FormatStatusMessage(
            nameof(SuccessfulModule),
            ModuleStatus.Skipped);
        logger.Verify(x => x.Log(
            LogLevel.Information,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString() == expectedMessage),
            null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        logger.Verify(x => x.SetStatus(ModuleStatus.Skipped), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_DiscardsPendingCacheFingerprint()
    {
        var module = new SuccessfulModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        var logger = new Mock<IModuleLogger>();
        var services = new Mock<IServicesContext>();
        services.SetupGet(x => x.Options).Returns(new PipelineOptions());
        var moduleContext = new Mock<IModuleContext>();
        moduleContext.SetupGet(x => x.Logger).Returns(logger.Object);
        moduleContext.SetupGet(x => x.Services).Returns(services.Object);

        var repository = new TrackingCacheRepository();
        var resultRepository = new Mock<IModuleResultRepository>();
        resultRepository.SetupGet(x => x.IsEnabled).Returns(false);
        var directHookInvoker = new Mock<IDirectHookInvoker>();
        directHookInvoker
            .Setup(x => x.InvokeBeforeExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        directHookInvoker
            .Setup(x => x.InvokeAfterExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<ModuleResult<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleResult<int>?) null);
        using var engineCancellationToken =
            new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        var moduleConditionHandler = new Mock<IModuleConditionHandler>();
        moduleConditionHandler
            .Setup(x => x.ShouldIgnore(module, It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, null));
        var pipeline = new ModuleExecutionPipeline(
            resultRepository.Object,
            engineCancellationToken,
            directHookInvoker.Object,
            moduleConditionHandler.Object,
            OptionsFactory.Create(new PipelineOptions()),
            repository);

        await pipeline.ExecuteAsync(
            module,
            executionContext,
            moduleContext.Object,
            CancellationToken.None);

        await Assert.That(repository.DiscardCount).IsEqualTo(1);
    }

    [Test]
    public async Task ExecuteAsync_PassesModuleCancellationToCacheOperations()
    {
        var module = new CachedSuccessfulModule();
        var executionContext = new ModuleExecutionContext<int>(module, module.GetType());
        var logger = new Mock<IModuleLogger>();
        var services = new Mock<IServicesContext>();
        services.SetupGet(x => x.Options).Returns(new PipelineOptions());
        var moduleContext = new Mock<IModuleContext>();
        moduleContext.SetupGet(x => x.Logger).Returns(logger.Object);
        moduleContext.SetupGet(x => x.Services).Returns(services.Object);

        var resultRepository = new Mock<IModuleResultRepository>();
        resultRepository.SetupGet(x => x.IsEnabled).Returns(false);
        var cacheRepository = new TrackingCacheRepository();
        var directHookInvoker = new Mock<IDirectHookInvoker>();
        directHookInvoker
            .Setup(x => x.InvokeBeforeExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        directHookInvoker
            .Setup(x => x.InvokeAfterExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<ModuleResult<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModuleResult<int>?) null);
        using var engineCancellationToken =
            new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        var moduleConditionHandler = new Mock<IModuleConditionHandler>();
        moduleConditionHandler
            .Setup(x => x.ShouldIgnore(module, It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, null));
        var pipeline = new ModuleExecutionPipeline(
            resultRepository.Object,
            engineCancellationToken,
            directHookInvoker.Object,
            moduleConditionHandler.Object,
            OptionsFactory.Create(new PipelineOptions()),
            cacheRepository);

        await pipeline.ExecuteAsync(
            module,
            executionContext,
            moduleContext.Object,
            CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(cacheRepository.ReadCancellationToken.CanBeCanceled).IsTrue();
            await Assert.That(cacheRepository.WriteCancellationToken)
                .IsEqualTo(cacheRepository.ReadCancellationToken);
        }
    }

    private static async Task<ModuleResult<int>> ExecuteAfterPipelineCancellation(
        Module<int> module,
        ModuleExecutionContext<int>? executionContext = null,
        bool cancelPipelineInFailureHook = false,
        Mock<IInternalModuleLogger>? logger = null,
        Action<ModuleResult<int>>? onAfter = null)
    {
        executionContext ??= new ModuleExecutionContext<int>(module, module.GetType());

        logger ??= new Mock<IInternalModuleLogger>();
        var services = new Mock<IServicesContext>();
        services.SetupGet(x => x.Options).Returns(new PipelineOptions());
        var moduleContext = new Mock<IModuleContext>();
        moduleContext.SetupGet(x => x.Logger).Returns(logger.Object);
        moduleContext.SetupGet(x => x.Services).Returns(services.Object);

        var resultRepository = new Mock<IModuleResultRepository>();
        resultRepository.SetupGet(x => x.IsEnabled).Returns(false);
        using var engineCancellationToken =
            new PipelineEngineCancellationToken(new PrimaryExceptionContainer());
        var directHookInvoker = new Mock<IDirectHookInvoker>();
        directHookInvoker
            .Setup(x => x.InvokeBeforeExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        directHookInvoker
            .Setup(x => x.InvokeFailedAsync(
                module,
                moduleContext.Object,
                It.IsAny<Exception>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (cancelPipelineInFailureHook)
                {
                    engineCancellationToken.CancelWithException(
                        new InvalidOperationException("Prior module failure"));
                }

                return Task.CompletedTask;
            });
        directHookInvoker
            .Setup(x => x.InvokeAfterExecuteAsync(
                module,
                moduleContext.Object,
                It.IsAny<ModuleResult<int>>(),
                It.IsAny<CancellationToken>()))
            .Callback<Module<int>, IModuleContext, ModuleResult<int>, CancellationToken>(
                (_, _, result, _) => onAfter?.Invoke(result))
            .ReturnsAsync((ModuleResult<int>?) null);

        var moduleConditionHandler = new Mock<IModuleConditionHandler>();
        moduleConditionHandler
            .Setup(x => x.ShouldIgnore(module, It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, null));
        var pipeline = new ModuleExecutionPipeline(
            resultRepository.Object,
            engineCancellationToken,
            directHookInvoker.Object,
            moduleConditionHandler.Object,
            OptionsFactory.Create(new PipelineOptions()));

        if (!cancelPipelineInFailureHook)
        {
            engineCancellationToken.CancelWithException(new InvalidOperationException("Prior module failure"));
        }

        var executionTask = pipeline.ExecuteAsync(
            module,
            executionContext,
            moduleContext.Object,
            CancellationToken.None);

        return await executionTask;
    }

    [Test]
    [Arguments(ModuleStatus.Succeeded, true, LogLevel.Information, true)]
    [Arguments(ModuleStatus.Skipped, true, LogLevel.Information, true)]
    [Arguments(ModuleStatus.RestoredFromCache, true, LogLevel.Information, true)]
    [Arguments(ModuleStatus.Succeeded, false, LogLevel.Information, false)]
    [Arguments(ModuleStatus.Skipped, false, LogLevel.Information, false)]
    [Arguments(ModuleStatus.Failed, true, LogLevel.Error, false)]
    [Arguments(ModuleStatus.FailureIgnored, true, LogLevel.Warning, false)]
    public async Task ModuleStatus_IsMarkedShownInGroupHeader_OnlyWhenHeaderShowsIt(
        ModuleStatus status,
        bool groupHeadersShowStatus,
        LogLevel expectedLevel,
        bool expectShownInGroupHeader)
    {
        var module = new SuccessfulModule();
        var executionContext = new ModuleExecutionContext(module, module.GetType())
        {
            Status = status,
        };
        var logger = new Mock<ILogger>();

        ModuleExecutionPipeline.LogModuleStatus(executionContext, logger.Object, groupHeadersShowStatus);

        var expectedEventId = expectShownInGroupHeader
            ? ModuleLogEvents.StatusShownInGroupHeader
            : ModuleLogEvents.Status;
        logger.Verify(
            x => x.Log(
                expectedLevel,
                expectedEventId,
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
        await Assert.That(logger.Invocations.Count(invocation => invocation.Method.Name == nameof(ILogger.Log)))
            .IsEqualTo(1);
    }
}
