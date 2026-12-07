namespace ModularPipelines.Reporting;

/// <summary>
/// Describes utilization for one distributed worker.
/// </summary>
public sealed record DistributedWorkerRunReport
{
    /// <summary>Gets the reported worker.</summary>
    public Distributed.WorkerId WorkerId { get; init; }

    /// <summary>
    /// Gets CPU and memory usage sampled by this worker, when available.
    /// On Linux, memory usage can be relative to a cgroup v2 limit. See the <see cref="Reporting.ResourceUsage"/> remarks.
    /// </summary>
    public ResourceUsage? ResourceUsage { get; init; }

    /// <summary>Gets the number of modules executed by the worker.</summary>
    public int ModuleCount { get; init; }

    /// <summary>Gets the time occupied processing assignments.</summary>
    public TimeSpan BusyDuration { get; init; }

    /// <summary>Gets the pipeline duration not spent processing assignments.</summary>
    public TimeSpan IdleDuration { get; init; }

    /// <summary>Gets worker utilization as a percentage.</summary>
    public double UtilizationPercentage { get; init; }
}
