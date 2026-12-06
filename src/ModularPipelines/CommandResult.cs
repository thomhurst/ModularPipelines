using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace ModularPipelines;

/// <summary>
/// Represents the outcome of a command execution, including captured output, exit code, timing, and execution context.
/// </summary>
public record CommandResult
{
    private static readonly IReadOnlyDictionary<string, string?> EmptyEnvironmentVariables =
        new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());

    /// <summary>
    /// Creates a successful command result for command interceptors and tests.
    /// </summary>
    /// <param name="standardOutput">The simulated standard output.</param>
    /// <param name="standardError">The simulated standard error.</param>
    /// <returns>A successful command result.</returns>
    public static CommandResult Ok(string standardOutput = "", string standardError = "")
    {
        var completedAt = DateTimeOffset.UtcNow;
        return new CommandResult(
            commandInput: string.Empty,
            workingDirectory: Environment.CurrentDirectory,
            standardOutput: standardOutput,
            standardError: standardError,
            environmentVariables: EmptyEnvironmentVariables,
            startTime: completedAt,
            endTime: completedAt,
            duration: TimeSpan.Zero,
            exitCode: 0);
    }

    /// <summary>Creates a failed command result for command interceptors and tests.</summary>
    /// <param name="exitCode">A nonzero process exit code.</param>
    /// <param name="standardOutput">The simulated standard output.</param>
    /// <param name="standardError">The simulated standard error.</param>
    /// <returns>A failed command result.</returns>
    public static CommandResult Fail(int exitCode = 1, string standardOutput = "", string standardError = "")
    {
        ArgumentOutOfRangeException.ThrowIfZero(exitCode);
        return Ok(standardOutput, standardError) with { ExitCode = exitCode };
    }

    /// <summary>
    /// Gets the command that was executed.
    /// </summary>
    public required string CommandInput { get; init; }

    public required IReadOnlyDictionary<string, string?> EnvironmentVariables { get; init; }

    public required string WorkingDirectory { get; init; }

    [SetsRequiredMembers]
    public CommandResult(
        string commandInput,
        string workingDirectory,
        string standardOutput,
        string standardError,
        IReadOnlyDictionary<string, string?> environmentVariables,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        TimeSpan duration,
        int exitCode
        )
    {
        CommandInput = commandInput;
        WorkingDirectory = workingDirectory;
        StandardOutput = standardOutput;
        StandardError = standardError;
        StandardOutputTruncatedCharacters = 0;
        StandardErrorTruncatedCharacters = 0;
        OutputMayBeIncomplete = false;
        TotalProcessorTime = null;
        PeakWorkingSetBytes = null;
        ProcessTreeTotalProcessorTime = null;
        PeakProcessTreeCommittedMemoryBytes = null;
        EnvironmentVariables = environmentVariables;
        StartTime = startTime;
        EndTime = endTime;
        Duration = duration;
        ExitCode = exitCode;
    }

    [SetsRequiredMembers]
    internal CommandResult(
        string workingDirectory,
        string commandInput,
        IReadOnlyDictionary<string, string?> environmentVariables)
    {
        var completedAt = DateTimeOffset.UtcNow;

        CommandInput = commandInput;
        WorkingDirectory = workingDirectory;
        EnvironmentVariables = environmentVariables;
        StandardOutput = string.Empty;
        StandardError = string.Empty;
        StandardOutputTruncatedCharacters = 0;
        StandardErrorTruncatedCharacters = 0;
        OutputMayBeIncomplete = false;
        TotalProcessorTime = null;
        PeakWorkingSetBytes = null;
        ProcessTreeTotalProcessorTime = null;
        PeakProcessTreeCommittedMemoryBytes = null;
        ExitCode = 0;
        StartTime = completedAt;
        EndTime = completedAt;
        Duration = TimeSpan.Zero;
    }

    /// <summary>
    /// Gets standard output data produced by the underlying process.
    /// </summary>
    public required string StandardOutput { get; init; }

    /// <summary>
    /// Gets standard error data produced by the underlying process.
    /// </summary>
    public required string StandardError { get; init; }

    /// <summary>
    /// Gets the number of standard output characters omitted by the capture limit.
    /// Zero means no captured characters were omitted. The truncation marker is not included in this count.
    /// </summary>
    public required long StandardOutputTruncatedCharacters { get; init; }

    /// <summary>
    /// Gets the number of standard error characters omitted by the capture limit.
    /// Zero means no captured characters were omitted. The truncation marker is not included in this count.
    /// </summary>
    public required long StandardErrorTruncatedCharacters { get; init; }

    /// <summary>
    /// Gets a value indicating whether output reads stopped at the drain deadline after the direct child exited.
    /// A descendant may still hold an output pipe open, so additional output may not have been captured.
    /// This is independent of the character counts omitted by the capture limit.
    /// </summary>
    public required bool OutputMayBeIncomplete { get; init; }

    /// <summary>
    /// Gets the direct process's total CPU time, or null when unavailable. Unix values are sampled before exit.
    /// </summary>
    public required TimeSpan? TotalProcessorTime { get; init; }

    /// <summary>
    /// Gets the direct process's peak working set in bytes, or null when unavailable. Unix values are sampled before exit.
    /// </summary>
    public required long? PeakWorkingSetBytes { get; init; }

    /// <summary>
    /// Gets total CPU time of the completed Windows command job, including descendants,
    /// or null when whole-tree accounting is unavailable.
    /// </summary>
    public required TimeSpan? ProcessTreeTotalProcessorTime { get; init; }

    /// <summary>
    /// Gets peak committed memory in bytes for the completed Windows command job,
    /// including descendants, or null when whole-tree accounting is unavailable.
    /// </summary>
    public required long? PeakProcessTreeCommittedMemoryBytes { get; init; }

    /// <summary>
    /// Gets exit code set by the underlying process.
    /// </summary>
    public required int ExitCode { get; init; }

    /// <summary>
    /// Gets time at which the command started executing.
    /// </summary>
    public required DateTimeOffset StartTime { get; init; }

    /// <summary>
    /// Gets time at which the command finished executing.
    /// </summary>
    public required DateTimeOffset EndTime { get; init; }

    /// <summary>
    /// Gets total duration of the command execution.
    /// </summary>
    public required TimeSpan Duration { get; init; }
}
