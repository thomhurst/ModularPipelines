using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ModularPipelines.Console;
using ModularPipelines.Context;
using ModularPipelines.Engine.Executors;
using ModularPipelines.Helpers;
using ModularPipelines.Logging;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.Secrets;
using ModularPipelines.TestHelpers;
using Moq;

namespace ModularPipelines.UnitTests.Engine;

public class PipelineOutputCoordinatorTests
{
    private sealed class OptionsTestModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) => Task.FromResult(string.Empty);
    }

    [Test]
    public async Task PipelineBuilder_CopiesModuleOutputFlushSettings()
    {
        var builder = TestPipelineBuilder.Create()
            .AddModule<OptionsTestModule>();
        var expectedInterval = TimeSpan.FromSeconds(17);
        const int expectedThreshold = 23;
        builder.ConfigureOptions(options => options with
        {
            Console = options.Console with
            {
                ModuleOutputFlushInterval = expectedInterval,
                ModuleOutputFlushThreshold = expectedThreshold,
            },
        });

        await using var pipeline = await builder.BuildAsync();
        var runtimeOptions = pipeline.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<PipelineOptions>>()
            .Value;

        await Assert.That(runtimeOptions.Console.ModuleOutputFlushInterval).IsEqualTo(expectedInterval);
        await Assert.That(runtimeOptions.Console.ModuleOutputFlushThreshold).IsEqualTo(expectedThreshold);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FlushWriters_FlushesErrorAfterOutputFailure(bool synchronized)
    {
        var outputException = new IOException("output flush failed");
        var output = new FlushTrackingWriter(outputException);
        var error = new FlushTrackingWriter();

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            PipelineOutputCoordinator.FlushWritersAsync(
                synchronized ? CreateCoordinatedWriter(output).CreateSynchronizedWriter() : output,
                synchronized ? CreateCoordinatedWriter(error).CreateSynchronizedWriter() : error));

        using (Assert.Multiple())
        {
            await Assert.That(exception).IsSameReferenceAs(outputException);
            await Assert.That(output.FlushCount).IsEqualTo(1);
            await Assert.That(error.FlushCount).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FlushWriters_DoesNotHoldConsoleWrapperWhileFlushingCapturedWriter(bool nested)
    {
        using var reporterReady = new ManualResetEventSlim();
        using var flushEntered = new ManualResetEventSlim();
        var capturedWriterLock = new object();
        var capturedWriter = new LockingFlushWriter(capturedWriterLock, flushEntered);
        var coordinated = CreateCoordinatedWriter(capturedWriter);
        var consoleWriter = coordinated.CreateSynchronizedWriter();
        var flushWriter = nested
            ? CreateCoordinatedWriter(consoleWriter).CreateSynchronizedWriter()
            : consoleWriter;

        var reporter = Task.Factory.StartNew(() =>
        {
            lock (capturedWriterLock)
            {
                reporterReady.Set();
                if (!flushEntered.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Pipeline flush did not reach the captured writer.");
                }

                // ConsolePal on Unix takes the current Console.Out monitor while a host
                // reporter can already hold the monitor of its captured original writer.
                var acquired = Monitor.TryEnter(consoleWriter, TimeSpan.FromSeconds(2));
                if (acquired)
                {
                    Monitor.Exit(consoleWriter);
                }

                return acquired;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Assert.That(await Task.Run(() => reporterReady.Wait(TimeSpan.FromSeconds(10)))).IsTrue();
        var flush = Task.Run(() => PipelineOutputCoordinator.FlushWritersAsync(flushWriter, TextWriter.Null));
        await Task.WhenAll(reporter, flush).WaitAsync(TimeSpan.FromSeconds(15));

        await Assert.That(await reporter).IsTrue();
        await Assert.That(capturedWriter.FlushCount).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_SchedulesBuffersCreatedByRetainedWriteFlush()
    {
        var events = new List<string>();
        var retainedBuffer = new Mock<IModuleOutputBuffer>();
        retainedBuffer.SetupGet(x => x.ModuleType).Returns(typeof(PipelineOutputCoordinatorTests));
        retainedBuffer.SetupGet(x => x.IsComplete).Returns(true);
        var consoleCoordinator = new Mock<IConsoleCoordinator>();
        consoleCoordinator.Setup(x => x.FlushPendingWritesAsync())
            .Callback(() => events.Add("retained"))
            .ReturnsAsync([retainedBuffer.Object]);
        consoleCoordinator.Setup(x => x.FlushUnattributedOutputAsync())
            .Callback(() => events.Add("unattributed"))
            .Returns(Task.CompletedTask);

        var outputCoordinator = new Mock<IOutputCoordinator>();
        outputCoordinator
            .Setup(x => x.OnModuleCompletedAsync(
                retainedBuffer.Object,
                typeof(PipelineOutputCoordinatorTests),
                It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("scheduled"))
            .Returns(Task.CompletedTask);
        outputCoordinator.Setup(x => x.FlushDeferredAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("deferred"))
            .Returns(Task.CompletedTask);
        outputCoordinator.Setup(x => x.WaitForPendingFlushesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("quiesced"))
            .Returns(Task.CompletedTask);

        var coordinator = new PipelineOutputCoordinator(
            new RecordingProgressExecutor(events),
            Mock.Of<IConsolePrinter>(),
            Mock.Of<IInternalSummaryLogger>(),
            Mock.Of<IExceptionBuffer>(),
            consoleCoordinator.Object,
            outputCoordinator.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Console = new PipelineConsoleOptions { ModuleOutputFlushInterval = TimeSpan.Zero },
            }),
            Mock.Of<ILogger<PipelineOutputCoordinator>>(),
            TimeProvider.System);
        var scope = await coordinator.InitializeAsync();

        await scope.DisposeAsync();

        await Assert.That(string.Join(",", events))
            .IsEqualTo("quiesced,retained,scheduled,progress,deferred,unattributed");
        outputCoordinator.VerifyAll();
    }

    [Test]
    public async Task Dispose_FlushesDeferredOutputWhenEarlierTeardownFails()
    {
        var events = new List<string>();
        var consoleCoordinator = new Mock<IConsoleCoordinator>();
        consoleCoordinator
            .Setup(x => x.FlushPendingWritesAsync())
            .Callback(() => events.Add("retained"))
            .ThrowsAsync(new InvalidOperationException("retained flush failed"));
        consoleCoordinator
            .Setup(x => x.FlushUnattributedOutputAsync())
            .Callback(() => events.Add("unattributed"))
            .Returns(Task.CompletedTask);
        var outputCoordinator = new Mock<IOutputCoordinator>();
        outputCoordinator
            .Setup(x => x.WaitForPendingFlushesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("quiesced"))
            .Returns(Task.CompletedTask);
        outputCoordinator
            .Setup(x => x.FlushDeferredAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("deferred"))
            .Returns(Task.CompletedTask);
        var coordinator = new PipelineOutputCoordinator(
            new RecordingProgressExecutor(events),
            Mock.Of<IConsolePrinter>(),
            Mock.Of<IInternalSummaryLogger>(),
            Mock.Of<IExceptionBuffer>(),
            consoleCoordinator.Object,
            outputCoordinator.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Console = new PipelineConsoleOptions { ModuleOutputFlushInterval = TimeSpan.Zero },
            }),
            Mock.Of<ILogger<PipelineOutputCoordinator>>(),
            TimeProvider.System);
        var scope = await coordinator.InitializeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await scope.DisposeAsync());

        await Assert.That(string.Join(",", events))
            .IsEqualTo("quiesced,retained,progress,deferred,unattributed");
    }

    [Test]
    public async Task Dispose_AggregatesTeardownFailuresInExecutionOrder()
    {
        var events = new List<string>();
        var consoleCoordinator = new Mock<IConsoleCoordinator>();
        consoleCoordinator
            .Setup(x => x.FlushPendingWritesAsync())
            .Callback(() => events.Add("retained"))
            .ThrowsAsync(new InvalidOperationException("retained flush failed"));
        consoleCoordinator
            .Setup(x => x.FlushUnattributedOutputAsync())
            .Callback(() => events.Add("unattributed"))
            .ThrowsAsync(new IOException("unattributed flush failed"));
        var outputCoordinator = new Mock<IOutputCoordinator>();
        outputCoordinator
            .Setup(x => x.WaitForPendingFlushesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("quiesced"))
            .Returns(Task.CompletedTask);
        outputCoordinator
            .Setup(x => x.FlushDeferredAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("deferred"))
            .ThrowsAsync(new ApplicationException("deferred flush failed"));
        var coordinator = new PipelineOutputCoordinator(
            new RecordingProgressExecutor(events),
            Mock.Of<IConsolePrinter>(),
            Mock.Of<IInternalSummaryLogger>(),
            Mock.Of<IExceptionBuffer>(),
            consoleCoordinator.Object,
            outputCoordinator.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Console = new PipelineConsoleOptions { ModuleOutputFlushInterval = TimeSpan.Zero },
            }),
            Mock.Of<ILogger<PipelineOutputCoordinator>>(),
            TimeProvider.System);
        var scope = await coordinator.InitializeAsync();

        var exception = await Assert.ThrowsAsync<AggregateException>(async () =>
            await scope.DisposeAsync());

        await Assert.That(string.Join(",", events))
            .IsEqualTo("quiesced,retained,progress,deferred,unattributed");
        await Assert.That(exception!.InnerExceptions.Select(inner => inner.Message))
            .IsEquivalentTo([
                "retained flush failed",
                "deferred flush failed",
                "unattributed flush failed",
            ]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task RunningScope_PeriodicallyFlushesInProgressOutput(CancellationToken cancellationToken)
    {
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var timeProvider = new FakeTimeProvider();
            var flushObserved = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var consoleCoordinator = new Mock<IConsoleCoordinator>();
            consoleCoordinator
                .Setup(x => x.FlushInProgressModuleOutputAsync(It.IsAny<CancellationToken>()))
                .Callback(() => flushObserved.TrySetResult())
                .Returns(Task.CompletedTask);
            consoleCoordinator
                .Setup(x => x.FlushPendingWritesAsync())
                .ReturnsAsync([]);
            consoleCoordinator
                .Setup(x => x.FlushUnattributedOutputAsync())
                .Returns(Task.CompletedTask);
            var outputCoordinator = new Mock<IOutputCoordinator>();
            outputCoordinator
                .Setup(x => x.FlushDeferredAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            outputCoordinator
                .Setup(x => x.WaitForPendingFlushesAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var coordinator = new PipelineOutputCoordinator(
                new RecordingProgressExecutor([]),
                Mock.Of<IConsolePrinter>(),
                Mock.Of<IInternalSummaryLogger>(),
                Mock.Of<IExceptionBuffer>(),
                consoleCoordinator.Object,
                outputCoordinator.Object,
                Microsoft.Extensions.Options.Options.Create(new PipelineOptions
                {
                    Console = new PipelineConsoleOptions
                    {
                        ModuleOutputFlushInterval = TimeSpan.FromSeconds(1),
                    },
                }),
                Mock.Of<ILogger<PipelineOutputCoordinator>>(),
                timeProvider);

            var scope = await coordinator.InitializeAsync();
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await flushObserved.Task.WaitAsync(cancellationToken);
            await scope.DisposeAsync();

            consoleCoordinator.Verify(
                x => x.FlushInProgressModuleOutputAsync(It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    [Arguments(-1d)]
    [Arguments(0.5d)]
    [Arguments((double) uint.MaxValue)]
    public async Task Initialize_InvalidLiveFlushIntervalThrowsImmediately(double milliseconds)
    {
        var events = new List<string>();
        var progressExecutor = new Mock<IPrintProgressExecutor>();
        progressExecutor
            .Setup(x => x.InitializeAsync())
            .Callback(() => events.Add("progress"))
            .ReturnsAsync(progressExecutor.Object);
        var consoleCoordinator = new Mock<IConsoleCoordinator>();
        consoleCoordinator
            .Setup(x => x.Install())
            .Callback(() => events.Add("install"));
        consoleCoordinator
            .Setup(x => x.EnableOutputBuffering())
            .Callback(() => events.Add("buffer"));
        var coordinator = new PipelineOutputCoordinator(
            progressExecutor.Object,
            Mock.Of<IConsolePrinter>(),
            Mock.Of<IInternalSummaryLogger>(),
            Mock.Of<IExceptionBuffer>(),
            consoleCoordinator.Object,
            Mock.Of<IOutputCoordinator>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Console = new PipelineConsoleOptions
                {
                    ModuleOutputFlushInterval = TimeSpan.FromMilliseconds(milliseconds),
                },
            }),
            Mock.Of<ILogger<PipelineOutputCoordinator>>(),
            TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await coordinator.InitializeAsync());
        await Assert.That(events).IsEmpty();
    }

    private sealed class RecordingProgressExecutor(List<string> events) : IPrintProgressExecutor
    {
        public Task<IPrintProgressExecutor> InitializeAsync() => Task.FromResult<IPrintProgressExecutor>(this);

        public ValueTask DisposeAsync()
        {
            events.Add("progress");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FlushTrackingWriter(Exception? exception = null) : StringWriter
    {
        public int FlushCount { get; private set; }

        public override Task FlushAsync()
        {
            FlushCount++;
            return exception is null
                ? Task.CompletedTask
                : Task.FromException(exception);
        }
    }

    private sealed class LockingFlushWriter(object capturedWriterLock, ManualResetEventSlim flushEntered) : StringWriter
    {
        public int FlushCount { get; private set; }

        public override void Flush()
        {
            flushEntered.Set();
            lock (capturedWriterLock)
            {
                FlushCount++;
            }
        }

        public override Task FlushAsync()
        {
            Flush();
            return Task.CompletedTask;
        }
    }

    private static CoordinatedTextWriter CreateCoordinatedWriter(TextWriter capturedWriter) => new(
        Mock.Of<IConsoleCoordinator>(), capturedWriter, () => true,
        Mock.Of<ISecretObfuscator>(), Mock.Of<ISecretProvider>());
}
