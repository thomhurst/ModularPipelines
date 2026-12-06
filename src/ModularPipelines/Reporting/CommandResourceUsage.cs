namespace ModularPipelines.Reporting;

/// <summary>
/// Describes resource usage of one completed external command on the reporting machine.
/// </summary>
public sealed record CommandResourceUsage
{
    /// <summary>
    /// Gets the module that ran the command, or null for commands outside a module context.
    /// </summary>
    public ModuleId? ModuleId { get; init; }

    /// <summary>
    /// Gets the direct process's total CPU time, or null when unavailable. Unix values are sampled before exit.
    /// </summary>
    public TimeSpan? TotalProcessorTime { get; init; }

    /// <summary>
    /// Gets the direct process's peak working set in bytes, or null when unavailable. Unix values are sampled before exit.
    /// </summary>
    public long? PeakWorkingSetBytes { get; init; }

    /// <summary>
    /// Gets total CPU time of the completed Windows command job, including descendants,
    /// or null when whole-tree accounting is unavailable.
    /// </summary>
    public TimeSpan? ProcessTreeTotalProcessorTime { get; init; }

    /// <summary>
    /// Gets peak committed memory in bytes for the completed Windows command job,
    /// including descendants, or null when whole-tree accounting is unavailable.
    /// </summary>
    public long? PeakProcessTreeCommittedMemoryBytes { get; init; }
}
