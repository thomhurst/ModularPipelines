using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Options;
using ModularPipelines.Reporting;
using ModularPipelines.Tracing;

namespace ModularPipelines.Engine.Resources;

internal sealed class ResourceUsageMonitor(
    IOptions<PipelineOptions> options,
    IMetricsCollector metricsCollector,
    ILogger<ResourceUsageMonitor> logger,
    TimeProvider timeProvider,
    IMachineResourceReader? reader = null) : IResourceUsageMonitor
{
    // Usage that hovers around a threshold must not flood the log or the run report.
    internal const int MaxPeriods = 50;

    private readonly ResourceMonitoringOptions _options = options.Value.ResourceMonitoring;
    private readonly Lock _lock = new();
    private readonly List<CompletedPeriod> _periods = [];
    private readonly SaturationTracker _cpu = new(ResourceKind.Cpu, "CPU");
    private readonly SaturationTracker _memory = new(ResourceKind.Memory, "memory");

    private MachineResourceReading? _previous;
    private bool _monitoring;
    private long _previousTimestamp;
    private int _sampleCount;
    private int _cpuSampleCount;
    private double _cpuSum;
    private double _peakCpu;
    private double _peakMemory;

    public IAsyncDisposable Start()
    {
        if (!_options.Enabled || _options.SampleInterval <= TimeSpan.Zero)
        {
            return NoopScope.Instance;
        }

        // PeriodicTimer accepts periods from 1 ms up to (but excluding) uint.MaxValue ms.
        if (_options.SampleInterval.TotalMilliseconds is < 1 or >= uint.MaxValue)
        {
            var monitoringStatus = reader is null
                ? "Resource monitoring is off for this run because no resource reader is available."
                : "Resource monitoring is off for this run.";
            logger.LogWarning(
                "{MonitoringStatus} ResourceMonitoring.SampleInterval is {SampleInterval}, outside the supported range. Set it to at least 1 millisecond and less than {ExclusiveMaximumMilliseconds} milliseconds",
                monitoringStatus,
                _options.SampleInterval,
                uint.MaxValue);
            return NoopScope.Instance;
        }

        if (reader is null || !ValidateThresholds())
        {
            return NoopScope.Instance;
        }

        lock (_lock)
        {
            _monitoring = true;
        }

        return new Scope(this);
    }

    public ResourceUsage? GetResult()
    {
        lock (_lock)
        {
            if (_sampleCount == 0)
            {
                return null;
            }

            var periods = _periods.OrderBy(static period => period.StartTimestamp).ToArray();
            return new ResourceUsage
            {
                PeakCpu = _peakCpu,
                AverageCpu = _cpuSampleCount == 0 ? 0 : _cpuSum / _cpuSampleCount,
                PeakMemory = _peakMemory,
                SampleCount = _sampleCount,
                SaturatedDuration = GetSaturatedDuration(periods),
                Periods = [.. periods.Select(static period => period.Observation)],
            };
        }
    }

    private TimeSpan GetSaturatedDuration(CompletedPeriod[] periodsInStartOrder)
    {
        var total = TimeSpan.Zero;
        long? coveredUntil = null;
        foreach (var period in periodsInStartOrder)
        {
            var start = coveredUntil is { } covered ? Math.Max(covered, period.StartTimestamp) : period.StartTimestamp;
            if (period.EndTimestamp > start)
            {
                total += timeProvider.GetElapsedTime(start, period.EndTimestamp);
                coveredUntil = period.EndTimestamp;
            }
        }

        return total;
    }

    /// <summary>
    /// Takes one sample. Returns <see langword="false"/> when the machine counters cannot be read.
    /// </summary>
    internal bool Sample()
    {
        if (reader is null || !reader.TryRead(out var reading))
        {
            return false;
        }

        var previous = _previous;
        var timestamp = timeProvider.GetTimestamp();
        var elapsed = previous.HasValue ? timeProvider.GetElapsedTime(_previousTimestamp, timestamp) : TimeSpan.Zero;
        _previousTimestamp = timestamp;
        _previous = reading;

        if (reading.MemoryTotalBytes <= 0)
        {
            return true;
        }

        var availableBytes = Math.Clamp(reading.MemoryAvailableBytes, 0, reading.MemoryTotalBytes);
        var usedBytes = reading.MemoryTotalBytes - availableBytes;
        var memory = (double) usedBytes / reading.MemoryTotalBytes;
        var now = new SampleTime(timeProvider.GetUtcNow(), timestamp);

        lock (_lock)
        {
            double? cpu = null;
            if (previous is { } last)
            {
                var totalDelta = reading.CpuTotal - last.CpuTotal;
                var idleDelta = reading.CpuIdle - last.CpuIdle;
                if (totalDelta > 0 && idleDelta >= 0)
                {
                    var busyDelta = Math.Max(0, totalDelta - idleDelta);
                    var cpuUsage = (double) busyDelta / totalDelta;
                    cpu = cpuUsage;
                    _cpuSampleCount++;
                    _cpuSum += cpuUsage;
                    _peakCpu = Math.Max(_peakCpu, cpuUsage);
                    var cpuSignal = HasCpuStalls(reading.Pressure, last.Pressure, elapsed)
                        ? "Linux task stalls or CPU throttling"
                        : null;
                    Track(_cpu, cpuUsage, _options.CpuThreshold, now, cpuSignal);
                }
                else
                {
                    Close(_cpu, now);
                }
            }

            if (_monitoring)
            {
                ModuleActivityTracing.RecordMachineUsage(this, cpu, memory);
            }

            _sampleCount++;
            _peakMemory = Math.Max(_peakMemory, memory);
            var pressure = reading.Pressure;
            var baseline = previous?.Pressure;
            var memoryStalled = pressure is not null && baseline is not null
                && (pressure.MemoryPressureSource ?? pressure.Source) == (baseline.MemoryPressureSource ?? baseline.Source)
                && SignificantStall(pressure.MemoryStallMicroseconds, baseline.MemoryStallMicroseconds, elapsed);
            var memorySignal = memoryStalled ? "Linux task stalls" : null;
            if (reading.HasMemoryPressure)
            {
                memorySignal = "OS memory pressure";
            }

            Track(_memory, memory, _options.MemoryThreshold, now, memorySignal);
        }

        return true;
    }

    private bool ValidateThresholds()
    {
        var cpuValid = ValidateThreshold(nameof(ResourceMonitoringOptions.CpuThreshold), _options.CpuThreshold);
        var memoryValid = ValidateThreshold(nameof(ResourceMonitoringOptions.MemoryThreshold), _options.MemoryThreshold);
        return cpuValid && memoryValid;
    }

    private bool ValidateThreshold(string name, double threshold)
    {
        if (threshold is >= 0 and <= 1)
        {
            return true;
        }

        logger.LogWarning(
            "Resource monitoring is off for this run because ResourceMonitoring.{ThresholdName} is {Threshold}. Set it to a finite value from 0 to 1 inclusive",
            name,
            threshold);
        return false;
    }

    private static bool HasCpuStalls(
        ResourcePressureCounters? current,
        ResourcePressureCounters? previous,
        TimeSpan elapsed)
    {
        if (current is null || previous is null)
        {
            return false;
        }

        return (current.Source == previous.Source
                && SignificantStall(current.ThrottledMicroseconds, previous.ThrottledMicroseconds, elapsed))
            || AncestorThrottled(current.AncestorThrottling, previous.AncestorThrottling, elapsed)
            || ((current.CpuPressureSource ?? current.Source) == (previous.CpuPressureSource ?? previous.Source)
                && SignificantStall(current.CpuStallMicroseconds, previous.CpuStallMicroseconds, elapsed));
    }

    private static bool AncestorThrottled(
        IReadOnlyList<CgroupCpuThrottlingCounters>? current,
        IReadOnlyList<CgroupCpuThrottlingCounters>? previous,
        TimeSpan elapsed)
    {
        if (current is null || previous is null)
        {
            return false;
        }

        var baselines = previous.ToDictionary(counter => counter.Source, StringComparer.Ordinal);
        return current.Any(counter => baselines.TryGetValue(counter.Source, out var baseline)
            && SignificantStall(counter.ThrottledMicroseconds, baseline.ThrottledMicroseconds, elapsed));
    }

    // Brief contention and quota hits are routine; require at least 10% of the actual sample interval.
    private static bool SignificantStall(long? current, long? previous, TimeSpan elapsed) =>
        elapsed > TimeSpan.Zero && current is { } value && previous is { } baseline
        && value > baseline && (double) value - baseline >= elapsed.TotalMicroseconds * 0.1;

    private int OpenPeriodCount => (_cpu.IsOpen ? 1 : 0) + (_memory.IsOpen ? 1 : 0);

    private static int ToPercent(double fraction) => (int) Math.Round(fraction * 100);

    private void Track(SaturationTracker tracker, double value, double threshold, SampleTime now, string? signal)
    {
        var belowThreshold = value < threshold;
        if (belowThreshold && signal is null)
        {
            Close(tracker, now);
            return;
        }

        if (!tracker.IsOpen && _periods.Count + OpenPeriodCount >= MaxPeriods)
        {
            return;
        }

        if (tracker.Consecutive == 0)
        {
            tracker.Start = now;
            tracker.Peak = 0;
            tracker.HadBelowThresholdSample = false;
            tracker.Modules.Clear();
        }

        tracker.HadBelowThresholdSample |= belowThreshold;
        tracker.Consecutive++;
        tracker.Peak = Math.Max(tracker.Peak, value);
        tracker.Modules.UnionWith(metricsCollector.GetRunningModules());

        if (tracker.IsOpen
            || tracker.Consecutive < Math.Max(1, _options.SustainedSamples))
        {
            return;
        }

        tracker.IsOpen = true;
        var modules = tracker.Modules.Count == 0 ? "none" : string.Join(", ", tracker.GetModuleNames());
        if (signal is not null)
        {
            logger.LogWarning(
                "Machine {Resource} saturation since {Start:HH:mm:ss}: {Signal} detected (usage {Usage}%). Running modules: {Modules}",
                tracker.DisplayName,
                tracker.Start.Utc.ToLocalTime(),
                signal,
                ToPercent(value),
                modules);
            return;
        }

        if (tracker.HadBelowThresholdSample)
        {
            logger.LogWarning(
                "Machine {Resource} saturation since {Start:HH:mm:ss} (usage now {Usage}%). Running modules: {Modules}",
                tracker.DisplayName,
                tracker.Start.Utc.ToLocalTime(),
                ToPercent(value),
                modules);
            return;
        }

        logger.LogWarning(
            "Machine {Resource} usage has been at or above {Threshold}% since {Start:HH:mm:ss} (now {Usage}%). Running modules: {Modules}",
            tracker.DisplayName,
            ToPercent(threshold),
            tracker.Start.Utc.ToLocalTime(),
            ToPercent(value),
            modules);
    }

    private void Close(SaturationTracker tracker, SampleTime now)
    {
        if (tracker.IsOpen)
        {
            var observation = new ResourceSaturationPeriod
            {
                Kind = tracker.Kind,
                Start = tracker.Start.Utc,
                End = now.Utc,
                Peak = tracker.Peak,
                Modules = tracker.GetModuleNames(),
            };
            _periods.Add(new CompletedPeriod(observation, tracker.Start.Timestamp, now.Timestamp));
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Machine {Resource} saturation ended after {Seconds:F0}s (peak usage {Peak}%)",
                    tracker.DisplayName,
                    timeProvider.GetElapsedTime(tracker.Start.Timestamp, now.Timestamp).TotalSeconds,
                    ToPercent(tracker.Peak));
            }
        }

        tracker.IsOpen = false;
        tracker.Consecutive = 0;
    }

    private void SampleAndClosePeriods()
    {
        try
        {
            // A final sample covers runs shorter than the sample interval.
            Sample();
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Final resource sample failed");
        }

        ClosePeriods();
    }

    private void ClosePeriods()
    {
        var now = new SampleTime(timeProvider.GetUtcNow(), timeProvider.GetTimestamp());
        lock (_lock)
        {
            Close(_cpu, now);
            Close(_memory, now);
        }
    }

    private async Task<bool> SamplePeriodicallyAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_options.SampleInterval, timeProvider);
            do
            {
                if (!Sample())
                {
                    logger.LogDebug("Machine resource counters are unavailable; resource monitoring is off for this run");
                    ClosePeriods();
                    return false;
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));

            return true;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested && exception.CancellationToken == cancellationToken)
        {
            // Normal scope teardown.
            return true;
        }
        catch (Exception exception)
        {
            // Monitoring is diagnostic only and must never fail the run.
            logger.LogDebug(exception, "Resource monitoring stopped after an error");
            ClosePeriods();
            return false;
        }
        finally
        {
            lock (_lock)
            {
                _monitoring = false;
                ModuleActivityTracing.RemoveMachineUsage(this);
            }
        }
    }

    private readonly record struct SampleTime(DateTimeOffset Utc, long Timestamp);

    private readonly record struct CompletedPeriod(ResourceSaturationPeriod Observation, long StartTimestamp, long EndTimestamp);

    private sealed class SaturationTracker(ResourceKind kind, string displayName)
    {
        public ResourceKind Kind { get; } = kind;

        public string DisplayName { get; } = displayName;

        public HashSet<Type> Modules { get; } = [];

        public int Consecutive { get; set; }

        public bool IsOpen { get; set; }

        public bool HadBelowThresholdSample { get; set; }

        public SampleTime Start { get; set; }

        public double Peak { get; set; }

        public string[] GetModuleNames() =>
            [
                .. Modules
                .GroupBy(ModuleTypeIdentifier.Get, StringComparer.Ordinal)
                .SelectMany(static group => group.Count() == 1
                    ? [group.Key]
                    : group.Select(static type => ModuleTypeIdentifier.GetRuntime(type)
                        .Replace('\0', ' ')
                        .Replace('\u001F', ' ')))
                .Order(StringComparer.Ordinal)
            ];
    }

    private sealed class NoopScope : IAsyncDisposable
    {
        public static readonly NoopScope Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Scope : IAsyncDisposable
    {
        private readonly ResourceUsageMonitor _monitor;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task<bool> _task;
        private int _disposed;

        public Scope(ResourceUsageMonitor monitor)
        {
            _monitor = monitor;
            _task = monitor.SamplePeriodicallyAsync(_cancellation.Token);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _cancellation.CancelAsync().ConfigureAwait(false);
            var samplingEndedNormally = await _task.ConfigureAwait(false);
            _cancellation.Dispose();
            if (samplingEndedNormally)
            {
                _monitor.SampleAndClosePeriods();
            }
        }
    }
}
