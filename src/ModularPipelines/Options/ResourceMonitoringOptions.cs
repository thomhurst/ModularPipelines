namespace ModularPipelines.Options;

/// <summary>
/// Configures CPU and memory monitoring during a pipeline run.
/// </summary>
/// <remarks>
/// Monitoring is supported on Linux, Windows, and macOS. On other platforms it does nothing.
/// CPU utilization is machine-wide. Memory utilization is machine-wide except on Linux with cgroup v2,
/// where it can be relative to a cgroup's memory limit; see <see cref="MemoryThreshold"/>.
/// An invalid CPU or memory threshold logs a warning and skips monitoring for the run.
/// </remarks>
public sealed record ResourceMonitoringOptions
{
    /// <summary>
    /// Gets a value indicating whether CPU and memory are sampled during the run.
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
    /// Gets the fraction of machine CPU in use at or above which the machine counts as saturated.
    /// Must be finite and between 0 and 1 inclusive.
    /// Default: 0.9.
    /// </summary>
    public double CpuThreshold { get; init; } = 0.9;

    /// <summary>
    /// Gets the fraction of memory in use at or above which memory counts as saturated.
    /// Must be finite and between 0 and 1 inclusive.
    /// On Linux with cgroup v2 the fraction can be relative to a cgroup's memory limit rather than host memory.
    /// Default: 0.9.
    /// </summary>
    /// <remarks>
    /// On Windows and macOS, and on Linux without an eligible cgroup, the threshold applies to machine memory.
    /// On Linux with cgroup v2, the monitor compares host memory with the process cgroup and each visible
    /// ancestor that has a finite <c>memory.max</c> at or below host memory, and applies the threshold to
    /// whichever has the highest fraction in use. Cgroup usage includes other processes in that cgroup.
    /// A cgroup at 95% of its limit therefore meets the default threshold even while host memory is at 25%.
    /// </remarks>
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
