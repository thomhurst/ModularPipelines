using Microsoft.Extensions.Logging;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Attributes;
using ModularPipelines.Engine.Dependencies;
using ModularPipelines.Engine.Scheduling;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using Moq;

namespace ModularPipelines.UnitTests.Engine;

public class ModuleSchedulerCancellationLoggingTests
{
    private sealed class TestModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult<string>(nameof(TestModule));
    }

    [Test]
    [Timeout(30_000)]
    public async Task RunSchedulerAsync_WhenPipelineIsCanceled_DoesNotLogError(CancellationToken testCancellationToken)
    {
        var logger = new Mock<ILogger>();
        logger.Setup(x => x.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var constraintEvaluator = new Mock<IModuleConstraintEvaluator>();
        constraintEvaluator
            .Setup(x => x.CanQueue(It.IsAny<ModuleState>(), It.IsAny<IEnumerable<ModuleState>>()))
            .Returns(true);
        constraintEvaluator
            .Setup(x => x.CanStartExecution(It.IsAny<ModuleState>(), It.IsAny<IEnumerable<ModuleState>>()))
            .Returns(true);
        using var scheduler = new ModuleScheduler(
            logger.Object,
            TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            new ModuleDependencyRegistry(),
            new ModuleMetadataRegistry(new ModuleAttributeEventService()),
            Mock.Of<IMetricsCollector>(),
            constraintEvaluator.Object,
            Mock.Of<ISchedulerStatusReporter>());
        scheduler.InitializeModules([new TestModule()]);
        using var pipelineCancellation = new CancellationTokenSource();

        var schedulerTask = scheduler.RunSchedulerAsync(pipelineCancellation.Token);
        var ready = await scheduler.ReadyModules.ReadAsync(testCancellationToken);
        await Assert.That(scheduler.MarkModuleStarted(ready.ModuleType)).IsTrue();

        // The module stays in flight, so the scheduler is waiting when the pipeline is canceled.
        await pipelineCancellation.CancelAsync();

        await Assert.That(async () => await schedulerTask.WaitAsync(testCancellationToken))
            .Throws<OperationCanceledException>();
        logger.Verify(x => x.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
        logger.Verify(x => x.Log(
            LogLevel.Information,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state!.ToString()!
                .Contains("pipeline was canceled", StringComparison.Ordinal)),
            null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }
}
