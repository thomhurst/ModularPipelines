namespace ModularPipelines.Options;

/// <summary>
/// Configures machine-wide CPU and memory monitoring during a pipeline run.
/// </summary>
/// <remarks>
/// Monitoring is supported on Linux, Windows, and macOS. On other platforms it does nothing.
/// </remarks>
public sealed record ResourceMonitoringOptions
{
    /// <summary>
    /// Gets a value indicating whether machine CPU and memory are sampled during the run.
    /// Default: <see langword="true"/>.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Gets the time between samples. Default: one second.
    /// Positive values must be at least 1 millisecond and less than 4,294,967,295 milliseconds.
    /// An out-of-range positive value logs a warning and skips monitoring for the run.
    /// Zero or negative values disable monitoring.
    /// </summary>
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets the fraction of machine CPU in use, from 0 to 1, at or above which the machine counts as saturated.
    /// Default: 0.9.
    /// </summary>
    public double CpuThreshold { get; init; } = 0.9;

    /// <summary>
    /// Gets the fraction of machine memory in use, from 0 to 1, at or above which the machine counts as saturated.
    /// Default: 0.9.
    /// </summary>
    public double MemoryThreshold { get; init; } = 0.9;

    /// <summary>
    /// Gets the number of consecutive saturated samples of the same resource before a warning and
    /// saturation period are recorded. A sample counts as saturated when utilization meets or exceeds
    /// its threshold or a platform signal indicates saturation, such as Linux task stalls or CPU
    /// throttling, or a macOS kernel memory pressure warning or critical state.
    /// Values below 1 act as 1, so the first saturated sample can trigger a warning. Default: 3.
    /// </summary>
    public int SustainedSamples { get; init; } = 3;
}
