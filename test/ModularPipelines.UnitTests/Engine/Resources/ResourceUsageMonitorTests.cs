using System.Diagnostics.Metrics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Resources;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.Reporting;
using ModularPipelines.TestHelpers;
using ModularPipelines.Tracing;
using ModularPipelines.UnitTests.Logging;
using Moq;

namespace ModularPipelines.UnitTests.Engine.Resources;

// These tests observe process-wide gauges and must exclude other pipeline tests.
[TUnit.Core.NotInParallel]
public class ResourceUsageMonitorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    [Arguments(100L, 90L, true)]
    [Arguments(10_000L, 9_001L, false)]
    public async Task Sample_CpuWarnsAtThresholdButNotBelow(long total, long idle, bool warns)
    {
        var harness = new Harness(options => options with { CpuThreshold = 0.1, SustainedSamples = 1 }, sampleBaseline: false);
        harness.Reader.FixedReading = new MachineResourceReading(0, 0, 100, 100);
        harness.Monitor.Sample();

        harness.Reader.FixedReading = new MachineResourceReading(idle, total, 100, 100);
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        harness.Monitor.Sample();

        await Assert.That(harness.RunningModuleSnapshotCount).IsEqualTo(warns ? 1 : 0);
        await Assert.That(harness.Log.ToString().Contains("Machine CPU usage has been at or above 10%", StringComparison.Ordinal))
            .IsEqualTo(warns);
    }

    [Test]
    [Arguments(100L, 90L, true)]
    [Arguments(10_000L, 9_001L, false)]
    public async Task Sample_MemoryWarnsAtThresholdButNotBelow(long total, long available, bool warns)
    {
        var harness = new Harness(options => options with { MemoryThreshold = 0.1, SustainedSamples = 1 }, sampleBaseline: false);
        harness.Reader.FixedReading = new MachineResourceReading(0, 0, total, available);
        harness.Monitor.Sample();

        await Assert.That(harness.RunningModuleSnapshotCount).IsEqualTo(warns ? 1 : 0);
        await Assert.That(harness.Log.ToString().Contains("Machine memory usage has been at or above 10%", StringComparison.Ordinal))
            .IsEqualTo(warns);
    }

    [Test]
    [Arguments(0.5)]
    [Arguments(4_294_967_295d)]
    public async Task Start_ReportsUnsupportedSampleInterval(double intervalMilliseconds)
    {
        var harness = new Harness(options => options with { SampleInterval = TimeSpan.FromMilliseconds(intervalMilliseconds) });
        var initialReadCount = harness.Reader.ReadCount;

        await using var scope = harness.Monitor.Start();

        await Assert.That(harness.Reader.ReadCount).IsEqualTo(initialReadCount);
        await Assert.That(harness.Log.ToString()).Contains("ResourceMonitoring.SampleInterval");
        await Assert.That(harness.Log.ToString()).Contains("milliseconds");
    }

    [Test]
    [Arguments(0.5)]
    [Arguments(4_294_967_295d)]
    public async Task Start_ReportsUnsupportedSampleIntervalWithoutReader(double intervalMilliseconds)
    {
        var harness = new Harness(options => options with { SampleInterval = TimeSpan.FromMilliseconds(intervalMilliseconds) }, hasReader: false);

        await using var scope = harness.Monitor.Start();

        await Assert.That(harness.Monitor.GetResult()).IsNull();
        await Assert.That(harness.Log.ToString()).Contains("ResourceMonitoring.SampleInterval");
        await Assert.That(harness.Log.ToString()).Contains("no resource reader is available");
    }

    [Test]
    [Arguments(1d)]
    [Arguments(4_294_967_294d)]
    [Arguments(4_294_967_294.5)]
    public async Task Start_SamplesAtSupportedIntervalBounds(double intervalMilliseconds)
    {
        var harness = new Harness(options => options with { SampleInterval = TimeSpan.FromMilliseconds(intervalMilliseconds) });
        var initialReadCount = harness.Reader.ReadCount;

        await using var scope = harness.Monitor.Start();

        await Assert.That(harness.Reader.ReadCount).IsEqualTo(initialReadCount + 1);
        await Assert.That(harness.Log.ToString()).DoesNotContain("ResourceMonitoring.SampleInterval");
    }

    [Test]
    [Arguments(false, 0.5, true)]
    [Arguments(false, 0.5, false)]
    [Arguments(true, 0d, true)]
    [Arguments(true, 0d, false)]
    [Arguments(true, -1d, true)]
    [Arguments(true, -1d, false)]
    public async Task Start_SkipsSamplingQuietlyWhenDisabledOrIntervalIsNonpositive(bool enabled, double intervalMilliseconds, bool hasReader)
    {
        var harness = new Harness(options => options with { Enabled = enabled, SampleInterval = TimeSpan.FromMilliseconds(intervalMilliseconds) }, hasReader);
        var initialReadCount = harness.Reader.ReadCount;

        await using var scope = harness.Monitor.Start();

        await Assert.That(harness.Reader.ReadCount).IsEqualTo(initialReadCount);
        await Assert.That(harness.Log.ToString()).IsEmpty();
    }

    [Test]
    public async Task Gauges_ReportLatestActiveSample_AndStopAfterDisposal()
    {
        var measurements = new Dictionary<string, double>();
        var instruments = new List<Instrument>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.MeterName
                && (instrument.Name == PipelineTelemetry.MachineCpuUtilizationMetric
                    || instrument.Name == PipelineTelemetry.MachineMemoryUtilizationMetric))
            {
                instruments.Add(instrument);
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => measurements[instrument.Name] = value);
        listener.Start();

        // Initialize the meter without publishing a sample.
        _ = ModuleActivityTracing.TelemetryMeter;
        listener.RecordObservableInstruments();
        await Assert.That(measurements).IsEmpty();
        await Assert.That(instruments.Count).IsEqualTo(2);
        await Assert.That(instruments.All(instrument => instrument is ObservableGauge<double> && instrument.Unit == "1")).IsTrue();

        var first = new Harness(options => options with { SampleInterval = TimeSpan.FromHours(1) }, sampleBaseline: false);
        first.Reader.Memory = 0.75;
        await using var firstScope = first.Monitor.Start();
        listener.RecordObservableInstruments();
        await Assert.That(measurements.Count).IsEqualTo(1);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.75);

        first.Reader.AdvanceCpuCounters = false;
        first.Sample(0.25, 0.6);
        measurements.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(measurements.Count).IsEqualTo(1);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.6);

        first.Reader.AdvanceCpuCounters = true;
        first.Sample(0.25, 0.75);
        var readCount = first.Reader.ReadCount;
        listener.RecordObservableInstruments();
        await Assert.That(first.Reader.ReadCount).IsEqualTo(readCount);
        await Assert.That(measurements[PipelineTelemetry.MachineCpuUtilizationMetric]).IsEqualTo(0.25);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.75);

        var second = new Harness(options => options with { SampleInterval = TimeSpan.FromHours(1) }, sampleBaseline: false);
        second.Reader.Memory = 0.6;
        await using var secondScope = second.Monitor.Start();
        measurements.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(measurements[PipelineTelemetry.MachineCpuUtilizationMetric]).IsEqualTo(0.25);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.6);

        second.Sample(0.5, 0.6);
        listener.RecordObservableInstruments();
        await Assert.That(measurements[PipelineTelemetry.MachineCpuUtilizationMetric]).IsEqualTo(0.5);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.6);

        first.Reader.AdvanceCpuCounters = false;
        first.Sample(0.25, 0.8);
        measurements.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(measurements[PipelineTelemetry.MachineCpuUtilizationMetric]).IsEqualTo(0.5);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.8);

        await secondScope.DisposeAsync();
        measurements.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(measurements[PipelineTelemetry.MachineCpuUtilizationMetric]).IsEqualTo(0.25);
        await Assert.That(measurements[PipelineTelemetry.MachineMemoryUtilizationMetric]).IsEqualTo(0.8);

        await firstScope.DisposeAsync();
        measurements.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(measurements).IsEmpty();

        var disabled = new Harness(options => options with { Enabled = false }, sampleBaseline: false);
        await using var disabledScope = disabled.Monitor.Start();
        listener.RecordObservableInstruments();
        await Assert.That(measurements).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task Scope_StopsGaugesAndClosesPeriodsWhenSamplingFails(bool throws, CancellationToken cancellationToken)
    {
        var measurements = new Dictionary<string, double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.MeterName
                && (instrument.Name == PipelineTelemetry.MachineCpuUtilizationMetric
                    || instrument.Name == PipelineTelemetry.MachineMemoryUtilizationMetric))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => measurements[instrument.Name] = value);
        listener.Start();

        var harness = new Harness(options => options with { SustainedSamples = 1 });
        harness.Reader.Cpu = 0.95;
        harness.Reader.Memory = 0.95;
        await using var scope = harness.Monitor.Start();
        listener.RecordObservableInstruments();
        await Assert.That(measurements.Count).IsEqualTo(2);

        harness.Reader.Throw = throws;
        harness.Reader.Available = false;
        harness.Time.Advance(TimeSpan.FromSeconds(1));

        // The timer continuation may run asynchronously; observe cleanup before disposing the scope.
        do
        {
            await Task.Delay(10, cancellationToken);
            measurements.Clear();
            listener.RecordObservableInstruments();
        }
        while (measurements.Count != 0);

        var usageAfterFailure = harness.Monitor.GetResult()!;

        // The reader recovers before shutdown, after several minutes without monitoring.
        harness.Time.Advance(TimeSpan.FromMinutes(5));
        harness.Reader.Throw = false;
        harness.Reader.Available = true;
        await scope.DisposeAsync();

        listener.RecordObservableInstruments();
        var usageAfterDisposal = harness.Monitor.GetResult()!;
        await Assert.That(measurements).IsEmpty();
        await Assert.That(usageAfterDisposal.SaturatedDuration).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(usageAfterFailure.Periods.Select(period => period.Kind))
            .IsEquivalentTo([ResourceKind.Cpu, ResourceKind.Memory]);
        await Assert.That(usageAfterFailure.SaturatedDuration).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(usageAfterDisposal.Periods.Count).IsEqualTo(2);
        await Assert.That(usageAfterDisposal.SampleCount).IsEqualTo(2);
    }

    [Test]
    public async Task Sample_RecordsPeriodOnlyAfterSustainedSamples_AndNamesRunningModules()
    {
        var harness = new Harness { RunningModules = [typeof(BusyModule)] };

        // Two samples over the threshold are not yet sustained.
        harness.Sample(cpu: 0.95);
        harness.Sample(cpu: 0.99);
        await Assert.That(harness.Log.ToString()).DoesNotContain("CPU usage");

        harness.RunningModules = [typeof(BusyModule), typeof(OtherModule)];
        harness.Sample(cpu: 0.97);
        await Assert.That(harness.Log.ToString())
            .Contains("Machine CPU usage has been at or above 90%")
            .And.Contains($"Running modules: {ModuleTypeIdentifier.Get(typeof(BusyModule))}, {ModuleTypeIdentifier.Get(typeof(OtherModule))}");

        harness.Sample(cpu: 0.20);

        var usage = harness.Monitor.GetResult()!;
        var period = usage.Periods.Single();
        using (Assert.Multiple())
        {
            await Assert.That(usage.SampleCount).IsEqualTo(5);
            await Assert.That(usage.PeakCpu).IsEqualTo(0.99).Within(0.001);
            await Assert.That(usage.AverageCpu).IsEqualTo((0.95 + 0.99 + 0.97 + 0.20) / 4).Within(0.001);
            await Assert.That(usage.PeakMemory).IsEqualTo(0.5).Within(0.001);
            await Assert.That(period.Kind).IsEqualTo(ResourceKind.Cpu);
            await Assert.That(period.Start).IsEqualTo(Start.AddSeconds(1));
            await Assert.That(period.End).IsEqualTo(Start.AddSeconds(4));
            await Assert.That(period.Peak).IsEqualTo(0.99).Within(0.001);
            await Assert.That(period.Modules).IsEquivalentTo([ModuleTypeIdentifier.Get(typeof(BusyModule)), ModuleTypeIdentifier.Get(typeof(OtherModule))]);
            await Assert.That(usage.SaturatedDuration).IsEqualTo(TimeSpan.FromSeconds(3));
        }
    }

    [Test]
    public async Task Sample_DistinguishesModulesWithTheSameShortName()
    {
        var backendModule = typeof(Backend.BuildModule);
        var frontendModule = typeof(Frontend.BuildModule);
        var expectedModules = new[]
        {
            $"{backendModule.FullName}, {backendModule.Assembly.GetName().Name}",
            $"{frontendModule.FullName}, {frontendModule.Assembly.GetName().Name}",
        };
        var harness = new Harness(options => options with { SustainedSamples = 1 })
        {
            RunningModules = [frontendModule, backendModule],
        };

        harness.Sample(cpu: 0.99);
        await Assert.That(harness.Log.ToString()).Contains($"Running modules: {string.Join(", ", expectedModules)}");

        harness.Sample(cpu: 0.98);
        harness.Sample(cpu: 0.10);
        await Assert.That(harness.Monitor.GetResult()!.Periods.Single().Modules).IsEquivalentTo(expectedModules);
    }

    [Test]
    public async Task Sample_DistinguishesModulesWithTheSameQualifiedName()
    {
        var first = CreateBuildModuleType();
        var second = CreateBuildModuleType();
        var harness = new Harness(options => options with { SustainedSamples = 1 })
        {
            RunningModules = [first, second],
        };

        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.98);
        harness.Sample(cpu: 0.10);

        var names = harness.Monitor.GetResult()!.Periods.Single().Modules;
        await Assert.That(names.Count).IsEqualTo(2);
        await Assert.That(names[0]).IsNotEqualTo(names[1]);
        await Assert.That(harness.Log.ToString()).Contains($"Running modules: {string.Join(", ", names)}");
    }

    private static Type CreateBuildModuleType()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SaturationModules"),
            AssemblyBuilderAccess.RunAndCollect);
        return assembly
            .DefineDynamicModule("SaturationModules")
            .DefineType("Duplicate.BuildModule", TypeAttributes.Public, typeof(OtherModule))
            .CreateType()!;
    }

    [Test]
    public async Task Sample_ShortSpike_IsNotRecorded()
    {
        var harness = new Harness();

        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.10);
        harness.Sample(cpu: 0.99);

        await Assert.That(harness.Monitor.GetResult()!.Periods).IsEmpty();
        await Assert.That(harness.Log.ToString()).IsEmpty();
    }

    [Test]
    public async Task Sample_InvalidCpuDeltaBreaksCpuStreakWhileMemoryContinues()
    {
        var harness = new Harness();

        harness.Sample(cpu: 0.99, memory: 0.95);
        harness.Sample(cpu: 0.99, memory: 0.95);
        harness.Reader.AdvanceCpuCounters = false;
        harness.Sample(cpu: 0.99, memory: 0.98);
        await Assert.That(harness.Log.ToString()).Contains("Machine memory usage has been at or above 90%");

        harness.Reader.AdvanceCpuCounters = true;
        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.99);
        await Assert.That(harness.Log.ToString()).DoesNotContain("Machine CPU usage");

        harness.Sample(cpu: 0.99);
        await Assert.That(harness.Log.ToString()).Contains("Machine CPU usage has been at or above 90%");

        harness.Reader.AdvanceCpuCounters = false;
        harness.Sample(cpu: 0.99);
        var usage = harness.Monitor.GetResult()!;
        var cpuPeriod = usage.Periods.Single(period => period.Kind == ResourceKind.Cpu);
        await Assert.That(cpuPeriod.Start).IsEqualTo(Start.AddSeconds(4));
        await Assert.That(cpuPeriod.End).IsEqualTo(Start.AddSeconds(7));
        await Assert.That(usage.PeakMemory).IsEqualTo(0.98).Within(0.001);
    }

    [Test]
    public async Task Sample_TracksMemoryIndependently()
    {
        var harness = new Harness(sampleBaseline: false);

        harness.Sample(cpu: 0.10, memory: 0.96);
        harness.Sample(cpu: 0.10, memory: 0.96);
        await Assert.That(harness.Log.ToString()).IsEmpty();

        harness.Sample(cpu: 0.10, memory: 0.96);

        await Assert.That(harness.Log.ToString()).Contains("Machine memory usage has been at or above 90%");
        await Assert.That(harness.Monitor.GetResult()!.PeakMemory).IsEqualTo(0.96).Within(0.001);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Sample_SustainedStallsWarnEvenWithLowUsage_WithoutInflatingUsage(int signal)
    {
        var harness = new Harness { RunningModules = [typeof(BusyModule)] };
        harness.Reader.Pressure = new ResourcePressureCounters("container", 0, 0, 0);
        harness.Sample(cpu: 0.1);
        for (var index = 1; index <= 3; index++)
        {
            harness.Reader.Pressure = new ResourcePressureCounters("container",
                signal == 0 ? index * 100_000 : 0,
                signal == 1 ? index * 100_000 : 0, signal == 2 ? index * 100_000 : 0);
            harness.Sample(cpu: 0.1);
            if (index < 3)
            {
                await Assert.That(harness.Log.ToString()).IsEmpty();
            }
        }

        // Unchanged counters close the period; historical stalls do not keep warning.
        harness.Sample(cpu: 0.1);
        var result = harness.Monitor.GetResult()!;
        await Assert.That(harness.Log.ToString()).Contains(signal == 2 ? "Linux task stalls detected" : "Linux task stalls or CPU throttling detected")
            .And.Contains($"Running modules: {ModuleTypeIdentifier.Get(typeof(BusyModule))}");
        await Assert.That(result.PeakCpu).IsEqualTo(0.1).Within(0.001);
        await Assert.That(result.AverageCpu).IsEqualTo(0.1).Within(0.001);
        await Assert.That(result.PeakMemory).IsEqualTo(0.5);
        await Assert.That(result.Periods.Single().Kind).IsEqualTo(signal == 2 ? ResourceKind.Memory : ResourceKind.Cpu);
        await Assert.That(result.Periods.Single().Start).IsEqualTo(Start.AddSeconds(2));
        await Assert.That(result.Periods.Single().End).IsEqualTo(Start.AddSeconds(5));
    }

    [Test]
    public async Task Sample_SustainedMemoryPressureWarnsBelowThreshold()
    {
        var harness = new Harness();
        harness.Sample(cpu: 0.1, memory: 0.819);
        harness.Reader.HasMemoryPressure = true;
        harness.Sample(cpu: 0.1, memory: 0.819);
        harness.Sample(cpu: 0.1, memory: 0.819);
        await Assert.That(harness.Log.ToString()).IsEmpty();

        harness.Sample(cpu: 0.1, memory: 0.819);
        await Assert.That(harness.Log.ToString()).Contains("OS memory pressure detected (usage 82%)");

        harness.Reader.HasMemoryPressure = false;
        harness.Sample(cpu: 0.1, memory: 0.819);

        var result = harness.Monitor.GetResult()!;
        await Assert.That(result.PeakMemory).IsEqualTo(0.819).Within(0.001);
        var period = result.Periods.Single();
        await Assert.That(period.Kind).IsEqualTo(ResourceKind.Memory);
        await Assert.That(period.Start).IsEqualTo(Start.AddSeconds(2));
        await Assert.That(period.End).IsEqualTo(Start.AddSeconds(5));
    }

    [Test]
    public async Task Sample_MemoryPressureCountsWhenCpuCountersDoNotAdvance()
    {
        var harness = new Harness();
        harness.Sample(cpu: 0.2);
        harness.Reader.AdvanceCpuCounters = false;
        harness.Reader.HasMemoryPressure = true;

        harness.Sample(cpu: 0.99, memory: 0.819);
        harness.Sample(cpu: 0.99, memory: 0.819);
        await Assert.That(harness.Log.ToString()).IsEmpty();

        harness.Sample(cpu: 0.99, memory: 0.819);
        await Assert.That(harness.Log.ToString()).Contains("OS memory pressure detected (usage 82%)");

        harness.Reader.HasMemoryPressure = false;
        harness.Sample(cpu: 0.99);
        harness.Reader.AdvanceCpuCounters = true;
        harness.Sample(cpu: 0.6);

        var result = harness.Monitor.GetResult()!;
        await Assert.That(result.SampleCount).IsEqualTo(7);
        await Assert.That(result.PeakCpu).IsEqualTo(0.6).Within(0.001);
        await Assert.That(result.AverageCpu).IsEqualTo(0.4).Within(0.001);
        await Assert.That(result.PeakMemory).IsEqualTo(0.819).Within(0.001);
        var period = result.Periods.Single();
        await Assert.That(period.Kind).IsEqualTo(ResourceKind.Memory);
        await Assert.That(period.Start).IsEqualTo(Start.AddSeconds(2));
        await Assert.That(period.End).IsEqualTo(Start.AddSeconds(5));
    }

    [Test]
    public async Task Sample_WarningReportsCurrentUsageWhenMemoryPressureClears()
    {
        var harness = new Harness();
        harness.Reader.HasMemoryPressure = true;
        harness.Sample(cpu: 0.1, memory: 0.819);
        harness.Reader.HasMemoryPressure = false;
        harness.Sample(cpu: 0.1, memory: 0.95);
        harness.Sample(cpu: 0.1, memory: 0.95);

        await Assert.That(harness.Log.ToString())
            .Contains("Machine memory saturation since")
            .And.Contains("usage now 95%")
            .And.DoesNotContain("OS memory pressure detected");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Sample_StallsRequireTenPercentOfActualElapsedInterval(int signal)
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });
        harness.Reader.Pressure = new ResourcePressureCounters("container", 0, 0, 0);
        harness.Sample(cpu: 0.1);

        // 100ms is only 5% of this two-second interval, even though configured samples are one second.
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        harness.Reader.Pressure = new ResourcePressureCounters("container",
            signal == 0 ? 100_000 : 0, signal == 1 ? 100_000 : 0, signal == 2 ? 100_000 : 0);
        harness.Sample(cpu: 0.1);
        await Assert.That(harness.Log.ToString()).IsEmpty();

        // 100ms in the next one-second interval reaches the threshold.
        harness.Reader.Pressure = new ResourcePressureCounters("container",
            signal == 0 ? 200_000 : 0, signal == 1 ? 200_000 : 0, signal == 2 ? 200_000 : 0);
        harness.Sample(cpu: 0.1);
        await Assert.That(harness.Log.ToString()).Contains(signal == 2 ? "Linux task stalls detected" : "Linux task stalls or CPU throttling detected");
    }

    [Test]
    public async Task Sample_MissingResetOrChangedSourceCountersRequireNewBaseline()
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });
        foreach (var counters in new ResourcePressureCounters?[]
        {
            new("a", 1_000_000, 1_000_000, 1_000_000),
            new("a", 0, 0, 0),
            null,
            new("a", 2_000_000, 2_000_000, 2_000_000),
            new("b", 3_000_000, 3_000_000, 3_000_000),
            new("b", 3_000_000, 3_000_000, 3_000_000),
        })
        {
            harness.Reader.Pressure = counters;
            harness.Sample(cpu: 0.1);
        }

        await Assert.That(harness.Log.ToString()).IsEmpty();
        await Assert.That(harness.Monitor.GetResult()!.Periods).IsEmpty();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Sample_UnrelatedSourceChangesPreserveStallDetection(int signal)
    {
        var harness = new Harness();
        harness.Reader.Pressure = new ResourcePressureCounters("container", 0, 0, 0, "cpu", "memory");
        harness.Sample(cpu: 0.1);
        for (var index = 1; index <= 3; index++)
        {
            harness.Reader.Pressure = new ResourcePressureCounters("container",
                signal == 0 ? index * 100_000 : 0, signal == 1 ? index * 100_000 : 0, signal == 2 ? index * 100_000 : 0,
                signal == 2 ? $"cpu{index}" : "cpu", signal == 2 ? "memory" : $"memory{index}");
            harness.Sample(cpu: 0.1);
        }

        await Assert.That(harness.Log.ToString()).Contains("Linux task stalls");
    }

    [Test]
    public async Task Sample_AncestorThrottlingWarnsIndependentlyOfLeafAndOtherAncestors()
    {
        var harness = new Harness();
        // Harness.Sample advances one second, so each 100ms increase reaches the 10% threshold.
        for (var index = 0; index <= 3; index++)
        {
            harness.Reader.Pressure = new ResourcePressureCounters($"leaf{index}", 0, null, null,
                AncestorThrottling: [new("parent", index * 100_000), new($"other{index}", 1_000_000)]);
            harness.Sample(cpu: 0.1);
        }

        harness.Sample(cpu: 0.1);
        await Assert.That(harness.Log.ToString()).Contains("Linux task stalls or CPU throttling detected");
        await Assert.That(harness.Monitor.GetResult()!.Periods.Single().Kind).IsEqualTo(ResourceKind.Cpu);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Sample_AncestorThrottlingRequiresTenPercentOfActualElapsedInterval(int intervalSeconds)
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });
        harness.Reader.Pressure = new ResourcePressureCounters("leaf", 0, null, null,
            AncestorThrottling: [new("parent", 0)]);
        harness.Sample(cpu: 0.1);

        var thresholdMicroseconds = intervalSeconds * 100_000;
        // Sample adds one second itself; exercise a longer actual interval than the configured interval too.
        harness.Time.Advance(TimeSpan.FromSeconds(intervalSeconds - 1));
        harness.Reader.Pressure = new ResourcePressureCounters("leaf", 0, null, null,
            AncestorThrottling: [new("parent", thresholdMicroseconds - 1)]);
        harness.Sample(cpu: 0.1);
        await Assert.That(harness.Log.ToString()).IsEmpty();

        harness.Time.Advance(TimeSpan.FromSeconds(intervalSeconds - 1));
        harness.Reader.Pressure = new ResourcePressureCounters("leaf", 0, null, null,
            AncestorThrottling: [new("parent", (2 * thresholdMicroseconds) - 1)]);
        harness.Sample(cpu: 0.1);
        await Assert.That(harness.Log.ToString()).Contains("Linux task stalls or CPU throttling detected");
    }

    [Test]
    public async Task Sample_AncestorThrottlingRequiresMatchingNonResetBaseline()
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });
        foreach (var counters in new IReadOnlyList<CgroupCpuThrottlingCounters>?[]
        {
            [new("parent", 1_000_000)],
            [new("parent", 0)],
            null,
            [new("parent", 2_000_000)],
            [new("different", 3_000_000)],
            [new("different", null)],
            [new("different", 4_000_000)],
        })
        {
            harness.Reader.Pressure = new ResourcePressureCounters("leaf", 0, null, null,
                AncestorThrottling: counters);
            harness.Sample(cpu: 0.1);
        }

        await Assert.That(harness.Log.ToString()).IsEmpty();
    }

    [Test]
    public async Task Sample_OnlySnapshotsModulesForRecordedPeriodsAtTheCap()
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });
        for (var index = 0; index < ResourceUsageMonitor.MaxPeriods - 1; index++)
        {
            harness.Sample(cpu: 0.99);
            harness.Sample(cpu: 0.10);
        }

        var snapshotsBeforeFinalPeriod = harness.RunningModuleSnapshotCount;
        harness.RunningModules = [typeof(BusyModule)];

        // CPU takes the last slot, so memory cannot open a period in the same sample.
        harness.Sample(cpu: 0.99, memory: 0.99);
        harness.RunningModules = [typeof(OtherModule)];
        harness.Sample(cpu: 0.99, memory: 0.99);
        harness.Sample(cpu: 0.10);

        var logAtCap = harness.Log.ToString();
        harness.Sample(cpu: 1, memory: 1);
        harness.Sample(cpu: 1, memory: 1);
        harness.Sample(cpu: 0.10);

        var usage = harness.Monitor.GetResult()!;
        await Assert.That(harness.RunningModuleSnapshotCount - snapshotsBeforeFinalPeriod).IsEqualTo(2);
        await Assert.That(usage.Periods.Count).IsEqualTo(ResourceUsageMonitor.MaxPeriods);
        await Assert.That(usage.Periods[^1].Kind).IsEqualTo(ResourceKind.Cpu);
        await Assert.That(usage.Periods[^1].Modules).IsEquivalentTo([ModuleTypeIdentifier.Get(typeof(BusyModule)), ModuleTypeIdentifier.Get(typeof(OtherModule))]);
        await Assert.That(usage.PeakCpu).IsEqualTo(1);
        await Assert.That(usage.PeakMemory).IsEqualTo(1);
        await Assert.That(harness.Log.ToString()).IsEqualTo(logAtCap);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Scope_SamplesOnEachTick_AndClosesOpenPeriodOnDispose(CancellationToken cancellationToken)
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });
        harness.Reader.Cpu = 0.95;

        var scope = harness.Monitor.Start();
        for (var tick = 1; tick <= 3; tick++)
        {
            var read = harness.Reader.WaitForNextReadAsync();
            harness.Time.Advance(TimeSpan.FromSeconds(1));
            await read.WaitAsync(cancellationToken);
        }

        await scope.DisposeAsync();
        await scope.DisposeAsync();

        var usage = harness.Monitor.GetResult()!;
        await Assert.That(usage.SampleCount).IsEqualTo(6);
        await Assert.That(usage.Periods.Single().End).IsEqualTo(Start.AddSeconds(3));
    }

    [Test]
    public async Task Start_WhenDisabledOrUnsupported_DoesNothing()
    {
        var disabled = new Harness(options => options with { Enabled = false, CpuThreshold = double.NaN }, sampleBaseline: false);
        var unsupported = new Harness(options => options with { MemoryThreshold = double.NaN }, hasReader: false);

        await disabled.Monitor.Start().DisposeAsync();
        await unsupported.Monitor.Start().DisposeAsync();

        await Assert.That(disabled.Reader.ReadCount).IsEqualTo(0);
        await Assert.That(disabled.Monitor.GetResult()).IsNull();
        await Assert.That(unsupported.Monitor.GetResult()).IsNull();
        await Assert.That(disabled.Log.ToString()).IsEmpty();
        await Assert.That(unsupported.Log.ToString()).IsEmpty();
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.NegativeInfinity)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(-0.01)]
    [Arguments(1.01)]
    public async Task Start_ReportsInvalidThresholdsAndSkipsSampling(double threshold)
    {
        var cpu = new Harness(options => options with { CpuThreshold = threshold }, sampleBaseline: false);
        var memory = new Harness(options => options with { MemoryThreshold = threshold }, sampleBaseline: false);
        var both = new Harness(options => options with { CpuThreshold = threshold, MemoryThreshold = threshold }, sampleBaseline: false);

        await cpu.Monitor.Start().DisposeAsync();
        await memory.Monitor.Start().DisposeAsync();
        await both.Monitor.Start().DisposeAsync();

        await Assert.That(cpu.Log.ToString()).Contains("ResourceMonitoring.CpuThreshold").And.DoesNotContain("ResourceMonitoring.MemoryThreshold");
        await Assert.That(memory.Log.ToString()).Contains("ResourceMonitoring.MemoryThreshold").And.DoesNotContain("ResourceMonitoring.CpuThreshold");
        await Assert.That(both.Log.ToString()).Contains("ResourceMonitoring.CpuThreshold").And.Contains("ResourceMonitoring.MemoryThreshold");
        await Assert.That(cpu.Reader.ReadCount).IsEqualTo(0);
        await Assert.That(memory.Reader.ReadCount).IsEqualTo(0);
        await Assert.That(both.Reader.ReadCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(0d)]
    [Arguments(1d)]
    public async Task Start_SamplesAtValidThresholdEndpoints(double threshold)
    {
        var harness = new Harness(options => options with { CpuThreshold = threshold, MemoryThreshold = threshold }, sampleBaseline: false);

        await using var scope = harness.Monitor.Start();

        await Assert.That(harness.Reader.ReadCount).IsEqualTo(1);
        await Assert.That(harness.Log.ToString()).IsEmpty();
    }

    [Test]
    public async Task Start_WhenReaderThrows_DoesNotThrow()
    {
        var harness = new Harness(sampleBaseline: false);
        harness.Reader.Throw = true;

        await harness.Monitor.Start().DisposeAsync();

        await Assert.That(harness.Monitor.GetResult()).IsNull();
    }

    [Test]
    public async Task Sample_IncludesFirstMemoryReadingInPeak()
    {
        var harness = new Harness(sampleBaseline: false);

        harness.Sample(cpu: 0.9, memory: 0.9);
        harness.Sample(cpu: 0.2, memory: 0.4);

        var usage = harness.Monitor.GetResult()!;
        await Assert.That(usage.SampleCount).IsEqualTo(2);
        await Assert.That(usage.PeakMemory).IsEqualTo(0.9).Within(0.001);
        await Assert.That(usage.PeakCpu).IsEqualTo(0.2).Within(0.001);
        await Assert.That(usage.AverageCpu).IsEqualTo(0.2).Within(0.001);
    }

    [Test]
    public async Task Scope_ReportsMemoryWithOnlyOneSuccessfulReading()
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 }, sampleBaseline: false);
        harness.Reader.Cpu = 0.99;
        harness.Reader.Memory = 0.6;
        harness.Reader.Pressure = new ResourcePressureCounters("container", 1_000_000, 1_000_000, 1_000_000);

        await using (harness.Monitor.Start())
        {
            harness.Reader.Available = false;
        }

        var result = harness.Monitor.GetResult();
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.SampleCount).IsEqualTo(1);
        await Assert.That(result.PeakMemory).IsEqualTo(0.6).Within(0.001);
        await Assert.That(result.PeakCpu).IsEqualTo(0);
        await Assert.That(result.AverageCpu).IsEqualTo(0);
        await Assert.That(result.Periods).IsEmpty();
        await Assert.That(harness.Log.ToString()).IsEmpty();
    }

    [Test]
    [Arguments(-60)]
    [Arguments(60)]
    public async Task SaturationDuration_UsesElapsedTimeAcrossUtcJumps(int jumpSeconds)
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });

        harness.Sample(cpu: 0.99);
        harness.Time.UtcOffset = TimeSpan.FromSeconds(jumpSeconds);
        harness.Sample(cpu: 0.99, memory: 0.99);
        harness.Sample(cpu: 0.10, memory: 0.99);
        harness.Sample(cpu: 0.10);

        var usage = harness.Monitor.GetResult()!;
        var cpu = usage.Periods[0];
        var memory = usage.Periods[1];
        using (Assert.Multiple())
        {
            await Assert.That(usage.SaturatedDuration).IsEqualTo(TimeSpan.FromSeconds(3));
            await Assert.That(cpu.Kind).IsEqualTo(ResourceKind.Cpu);
            await Assert.That(memory.Kind).IsEqualTo(ResourceKind.Memory);
            await Assert.That(cpu.Start).IsEqualTo(Start.AddSeconds(1));
            await Assert.That(cpu.End).IsEqualTo(Start.AddSeconds(3 + jumpSeconds));
            await Assert.That(memory.Start).IsEqualTo(Start.AddSeconds(2 + jumpSeconds));
            await Assert.That(memory.End).IsEqualTo(Start.AddSeconds(4 + jumpSeconds));
            await Assert.That(harness.Log.ToString()).Contains("Machine CPU saturation ended after 2s");
            await Assert.That(harness.Log.ToString()).Contains("Machine memory saturation ended after 2s");
        }
    }

    [Test]
    public async Task SaturationDuration_CountsContainedPeriodsOnceAndExcludesGaps()
    {
        var harness = new Harness(options => options with { SustainedSamples = 1 });

        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.99, memory: 0.99);
        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.10);
        harness.Sample(cpu: 0.10);
        harness.Sample(cpu: 0.99);
        harness.Sample(cpu: 0.10);

        var usage = harness.Monitor.GetResult()!;
        await Assert.That(usage.Periods.Count).IsEqualTo(3);
        await Assert.That(usage.SaturatedDuration).IsEqualTo(TimeSpan.FromSeconds(4));
    }

    [Test]
    public async Task LinuxReader_ParsesCpuLine()
    {
        var parsed = LinuxMachineResourceReader.TryParseCpu(
            "cpu  100 20 30 400 50 6 7 8 9 10", out var idle, out var total);

        await Assert.That(parsed).IsTrue();
        await Assert.That(idle).IsEqualTo(450);
        await Assert.That(total).IsEqualTo(621);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("cpu0 1 2 3 4 5")]
    [Arguments("cpu 1 2 x 4 5")]
    public async Task LinuxReader_RejectsUnexpectedCpuLine(string? line)
    {
        await Assert.That(LinuxMachineResourceReader.TryParseCpu(line, out _, out _)).IsFalse();
    }

    [Test]
    public async Task LinuxReader_ParsesMemory()
    {
        var parsed = LinuxMachineResourceReader.TryParseMemory(
            ["MemTotal:       16000000 kB", "MemFree:          100000 kB", "MemAvailable:    4000000 kB", "Buffers: 1 kB"],
            out var total,
            out var available);

        await Assert.That(parsed).IsTrue();
        await Assert.That(total).IsEqualTo(16_000_000L * 1024);
        await Assert.That(available).IsEqualTo(4_000_000L * 1024);
    }

    [Test]
    public async Task LinuxReader_RejectsMemoryWithoutAvailable()
    {
        await Assert.That(LinuxMachineResourceReader.TryParseMemory(["MemTotal: 1 kB"], out _, out _)).IsFalse();
    }

    [Test]
    public async Task PlatformReader_ReturnsPlausibleValues()
    {
        IMachineResourceReader? reader = OperatingSystem.IsLinux() ? new LinuxMachineResourceReader()
            : OperatingSystem.IsWindows() ? new WindowsMachineResourceReader()
            : OperatingSystem.IsMacOS() ? new MacMachineResourceReader()
            : null;
        if (reader is null)
        {
            return;
        }

        using var readerLifetime = reader as IDisposable;
        await Assert.That(reader.TryRead(out var first)).IsTrue();
        await Task.Delay(200);
        await Assert.That(reader.TryRead(out var second)).IsTrue();

        using (Assert.Multiple())
        {
            await Assert.That(second.MemoryTotalBytes).IsGreaterThan(0);
            await Assert.That(second.MemoryAvailableBytes).IsBetween(0, second.MemoryTotalBytes);
            // macOS serves cached counters to frequent callers, so the total may not advance here.
            await Assert.That(second.CpuTotal).IsGreaterThanOrEqualTo(first.CpuTotal);
            await Assert.That(second.CpuIdle).IsGreaterThanOrEqualTo(first.CpuIdle);
            await Assert.That(second.CpuIdle - first.CpuIdle).IsLessThanOrEqualTo(second.CpuTotal - first.CpuTotal);
        }
    }

    [Test]
    public async Task MetricsCollector_GetRunningModules_ReturnsStartedAndNotCompleted()
    {
        var collector = new MetricsCollector();
        collector.RecordModuleQueued(typeof(OtherModule), Start);
        collector.RecordModuleStarted(typeof(BusyModule), Start);
        await Assert.That(collector.GetRunningModules()).IsEquivalentTo([typeof(BusyModule)]);

        collector.RecordModuleCompleted(typeof(BusyModule), Start, success: true, skipped: false, ModuleStatus.Succeeded);
        await Assert.That(collector.GetRunningModules()).IsEmpty();
    }

    [Test]
    public async Task Pipeline_ReportsResourceUsage()
    {
        // A fake reader keeps this deterministic: real counters may not advance during a short run.
        var builder = TestPipelineBuilder.Create();
        builder.Services.AddSingleton<IMachineResourceReader>(new FakeReader { Cpu = 0.5 });

        var summary = await builder
            .AddModule<BusyModule>()
            .RunAsync();

        await Assert.That(summary.ResourceUsage).IsNotNull();
        await Assert.That(summary.ResourceUsage!.PeakCpu).IsEqualTo(0.5).Within(0.001);
    }

    [Test]
    public async Task Pipeline_OmitsResourceUsage_WhenDisabled()
    {
        var summary = await TestPipelineBuilder.Create()
            .ConfigureResourceMonitoring(monitoring => monitoring with { Enabled = false })
            .AddModule<BusyModule>()
            .RunAsync();

        await Assert.That(summary.ResourceUsage).IsNull();
    }

    public class BusyModule : Module<string>
    {
        protected internal override async Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            return "Done";
        }
    }

    public class OtherModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            Task.FromResult("Done");
    }

    private static class Backend
    {
        public sealed class BuildModule : OtherModule;
    }

    private static class Frontend
    {
        public sealed class BuildModule : OtherModule;
    }

    private sealed class Harness
    {
        public Harness(Func<ResourceMonitoringOptions, ResourceMonitoringOptions>? configure = null, bool hasReader = true, bool sampleBaseline = true)
        {
            var metrics = new Mock<IMetricsCollector>();
            metrics.Setup(x => x.GetRunningModules()).Returns(() =>
            {
                RunningModuleSnapshotCount++;
                return RunningModules;
            });
            Monitor = new ResourceUsageMonitor(
                Microsoft.Extensions.Options.Options.Create(new PipelineOptions
                {
                    ResourceMonitoring = (configure ?? (static options => options))(new ResourceMonitoringOptions()),
                }),
                metrics.Object,
                new StringLogger<ResourceUsageMonitor>(Log, Microsoft.Extensions.Logging.LogLevel.Information),
                Time,
                hasReader ? Reader : null);

            // CPU usage needs a baseline reading.
            if (sampleBaseline)
            {
                Monitor.Sample();
            }
        }

        public TestTimeProvider Time { get; } = new();

        public FakeReader Reader { get; } = new();

        public StringBuilder Log { get; } = new();

        public IReadOnlyList<Type> RunningModules { get; set; } = [];

        public int RunningModuleSnapshotCount { get; private set; }

        public ResourceUsageMonitor Monitor { get; }

        public void Sample(double cpu, double memory = 0.5)
        {
            Reader.Cpu = cpu;
            Reader.Memory = memory;
            Time.Advance(TimeSpan.FromSeconds(1));
            Monitor.Sample();
        }
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _clock = new(Start);

        public TimeSpan UtcOffset { get; set; }

        public override long TimestampFrequency => _clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow() + UtcOffset;

        public override long GetTimestamp() => _clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _clock.CreateTimer(callback, state, dueTime, period);

        public void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
    }

    private sealed class FakeReader : IMachineResourceReader
    {
        private long _idle;
        private long _total;
        private TaskCompletionSource? _nextRead;

        public double Cpu { get; set; }

        public bool AdvanceCpuCounters { get; set; } = true;

        public double Memory { get; set; } = 0.5;

        public bool Throw { get; set; }

        public bool Available { get; set; } = true;

        public ResourcePressureCounters? Pressure { get; set; }

        public bool HasMemoryPressure { get; set; }

        public MachineResourceReading? FixedReading { get; set; }

        public int ReadCount { get; private set; }

        public Task WaitForNextReadAsync()
        {
            _nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextRead.Task;
        }

        public bool TryRead(out MachineResourceReading reading)
        {
            if (Throw)
            {
                throw new IOException("counters unavailable");
            }

            if (!Available)
            {
                reading = default;
                return false;
            }

            ReadCount++;
            if (AdvanceCpuCounters)
            {
                _total += 1000;
                _idle += (long) Math.Round(1000 * (1 - Cpu));
            }

            reading = FixedReading ?? new MachineResourceReading(_idle, _total, 1000, (long) Math.Round(1000 * (1 - Memory)), Pressure, HasMemoryPressure);
            _nextRead?.TrySetResult();
            return true;
        }
    }
}
