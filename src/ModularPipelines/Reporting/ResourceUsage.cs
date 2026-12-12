namespace ModularPipelines.Reporting;

/// <summary>
/// Summarizes CPU and memory usage sampled during a pipeline run.
/// </summary>
/// <remarks>
/// CPU usage covers the whole machine, including processes unrelated to the pipeline.
/// Memory usage covers the whole machine by default. On Linux, each memory sample comes
/// from whichever source has the highest fraction of memory in use. The candidates are the host,
/// the process's cgroup v2, and its ancestors up to and including the cgroup v2 mount point.
/// A cgroup is considered only if it has a readable usage value and a finite, positive memory limit at or below host memory.
/// Fractions range from 0 to 1.
/// </remarks>
public sealed record ResourceUsage
{
    /// <summary>
    /// Gets the highest sampled fraction of machine CPU in use.
    /// CPU utilization requires a valid interval between counter readings.
    /// This value is zero when no such interval was available, even if memory was sampled.
    /// </summary>
    public double PeakCpu { get; init; }

    /// <summary>
    /// Gets the mean fraction of machine CPU in use across valid counter intervals.
    /// Each valid interval has equal weight, regardless of its length.
    /// This value is zero when no valid interval was available, even if memory was sampled.
    /// </summary>
    public double AverageCpu { get; init; }

    /// <summary>
    /// Gets the highest sampled fraction of memory in use across the sources selected for each sample.
    /// </summary>
    public double PeakMemory { get; init; }

    /// <summary>
    /// Gets the number of samples taken.
    /// </summary>
    public int SampleCount { get; init; }

    /// <summary>
    /// Gets the total time covered by <see cref="Periods"/>, counting overlapping periods once.
    /// </summary>
    public TimeSpan SaturatedDuration { get; init; }

    /// <summary>
    /// Gets the recorded saturation periods in the order they started. At most 50 are recorded per run.
    /// </summary>
    public IReadOnlyList<ResourceSaturationPeriod> Periods { get; init; } = [];
}
