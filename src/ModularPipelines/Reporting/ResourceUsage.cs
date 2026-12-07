namespace ModularPipelines.Reporting;

/// <summary>
/// Summarizes machine-wide CPU and memory usage sampled during a pipeline run.
/// </summary>
/// <remarks>
/// Values cover the whole machine, including processes unrelated to the pipeline.
/// On Linux, memory uses a visible cgroup v2 limit when it is lower than host memory.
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
    /// Gets the highest sampled fraction of machine memory in use.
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
