using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Constants;
using ModularPipelines.Engine;
using ModularPipelines.Helpers;
using ModularPipelines.Options;
using ModularPipelines.Secrets;

namespace ModularPipelines.Logging;

internal class CommandLogger(IModuleLoggerAccessor moduleLoggerAccessor,
    IOptions<PipelineOptions> pipelineOptions,
    ISecretObfuscator secretObfuscator) : ICommandLogger, ICommandOutputLogger
{
    internal const int MaximumInlineOutputLength = 100;

    private const string OutputLinePrefix = "  ↳ ";
    private const string ErrorLinePrefix = "  ✗ ";
    private const string ErrorContinuationIndent = "    ";

    private readonly IModuleLoggerAccessor _moduleLoggerAccessor = moduleLoggerAccessor;
    private readonly IOptions<PipelineOptions> _pipelineOptions = pipelineOptions;
    private readonly ISecretObfuscator _secretObfuscator = secretObfuscator;

    private ILogger Logger => _moduleLoggerAccessor.Logger;

    public void LogWindowsJobAccountingUnavailable(CommandExecutionOptions execOpts, string diagnostic)
    {
        if (GetEffectiveLoggingOptions(execOpts).Verbosity == CommandLogVerbosity.Silent)
        {
            return;
        }

        Logger.LogDebug("Windows command process-tree accounting is unavailable. {Diagnostic}", diagnostic);
    }

    public void LogOutputDrainTimeout(CommandLineToolOptions? options, CommandExecutionOptions execOpts)
    {
        if (GetEffectiveLoggingOptions(execOpts).Verbosity < CommandLogVerbosity.Normal)
        {
            return;
        }

        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning(
                "Command exited, but output streams did not close within {OutputDrainTimeout}. "
                + "A descendant may have kept stdout or stderr open. Captured output may be incomplete. "
                + "Redirect descendant output or increase CommandExecutionOptions.OutputDrainTimeout before parsing complete output.",
                execOpts.OutputDrainTimeout);
        }
    }

    public void LogOutputTruncation(CommandLineToolOptions? options, CommandExecutionOptions? execOpts, long standardOutputCharacters, long standardErrorCharacters, int maximumLength)
    {
        if (GetEffectiveLoggingOptions(execOpts).Verbosity < CommandLogVerbosity.Normal)
        {
            return;
        }

        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning(
                "Command output capture exceeded MaxCapturedOutputLength ({MaxCapturedOutputLength} characters per stream). "
                + "Omitted {StandardOutputTruncatedCharacters} standard output characters and {StandardErrorTruncatedCharacters} standard error characters. "
                + "Increase CommandExecutionOptions.MaxCapturedOutputLength, or set it to 0 for unlimited capture, before parsing complete output.",
                maximumLength, standardOutputCharacters, standardErrorCharacters);
        }
    }

    public void LogCommandStart(
        CommandLineToolOptions? options,
        CommandExecutionOptions? execOpts,
        string? inputToLog,
        string commandWorkingDirPath)
    {
        var effectiveOptions = GetEffectiveLoggingOptions(execOpts);
        if (effectiveOptions.Verbosity == CommandLogVerbosity.Silent
            && !effectiveOptions.IncludesCommandArguments)
        {
            return;
        }

        var obfuscatedInput = effectiveOptions.IncludesCommandArguments
            ? ObfuscateLogValue(inputToLog)
            : new PreObfuscatedLogValue(LoggingConstants.CommandMask);
        var dryRun = execOpts?.InternalDryRun == true ? " [DRY-RUN]" : string.Empty;
        if (effectiveOptions.IncludesWorkingDirectory)
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    "{CommandTimestamp}{WorkingDirectory}> {Input}{DryRun}",
                    GetTimestamp(effectiveOptions),
                    ObfuscateLogValue(commandWorkingDirPath),
                    obfuscatedInput,
                    dryRun);
            }
        }
        else
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("{CommandTimestamp}{Input}{DryRun}", GetTimestamp(effectiveOptions), obfuscatedInput, dryRun);
            }
        }
    }

    public void LogProcessTermination(
        ProcessTerminationTarget target,
        ProcessTerminationReason reason,
        ProcessTerminationMethod method)
    {
        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning(
                "Terminating process {ProcessId} ({ProcessName}) via {TerminationMethod}: {TerminationReason}",
                target.ProcessId,
                target.ProcessName,
                method,
                reason);
        }
    }

    public void LogProcessTerminationFailure(ProcessTerminationTarget target, Exception exception)
    {
        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning(
                exception,
                "Could not terminate process {ProcessId} ({ProcessName})",
                target.ProcessId,
                target.ProcessName);
        }
    }

    public void LogCommandCompletion(
        CommandLineToolOptions? options,
        CommandExecutionOptions? execOpts,
        string? inputToLog,
        int? exitCode,
        TimeSpan? runTime,
        string standardOutput,
        string standardError,
        string commandWorkingDirPath)
    {
        var effectiveOptions = GetEffectiveLoggingOptions(execOpts);
        if (execOpts?.InternalDryRun == true
            || (effectiveOptions.Verbosity < CommandLogVerbosity.Normal
                && !effectiveOptions.IncludesStandardOutput
                && !effectiveOptions.IncludesStandardError
                && !effectiveOptions.IncludesExitCode
                && !effectiveOptions.IncludesExecutionTime))
        {
            return;
        }

        var (outputToLog, errorToLog) = ManipulateOutput(
            execOpts?.OutputLoggingManipulator,
            standardOutput,
            standardError);
        var isSuccess = exitCode is { } code && (execOpts?.SuccessExitCodes.Contains(code) ?? code == 0);

        LogCapturedOutput(effectiveOptions, outputToLog);
        LogCapturedError(effectiveOptions, errorToLog, isSuccess);
        LogCommandStatus(effectiveOptions, inputToLog, isSuccess, exitCode, runTime);
    }

    public void Log(
        CommandLineToolOptions? options,
        CommandExecutionOptions? execOpts,
        string? inputToLog,
        int? exitCode,
        TimeSpan? runTime,
        string standardOutput,
        string standardError,
        string commandWorkingDirPath)
    {
        LogCommandStart(options, execOpts, inputToLog, commandWorkingDirPath);
        LogCommandCompletion(
            options,
            execOpts,
            inputToLog,
            exitCode,
            runTime,
            standardOutput,
            standardError,
            commandWorkingDirPath);
    }

    void ICommandOutputLogger.LogStandardOutputLine(
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions,
        string line)
    {
        LogOutputLine(executionOptions, line, isError: false);
    }

    void ICommandOutputLogger.LogStandardErrorLine(
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions,
        string line)
    {
        LogOutputLine(executionOptions, line, isError: true);
    }

    private CommandLoggingOptions GetEffectiveLoggingOptions(CommandExecutionOptions? execOpts)
    {
        // Priority: execOpts property > pipeline default > system default
        if (execOpts?.Logging is not null)
        {
            return execOpts.Logging;
        }

        return _pipelineOptions.Value.Commands.Logging ?? CommandLoggingOptions.Default;
    }

    private void LogOutputLine(
        CommandExecutionOptions executionOptions,
        string line,
        bool isError)
    {
        var effectiveOptions = GetEffectiveLoggingOptions(executionOptions);
        var shouldLog = isError
            ? effectiveOptions.IncludesStandardError
            : effectiveOptions.IncludesStandardOutput;
        if (!shouldLog)
        {
            return;
        }

        // Blank lines (for example MSBuild's section spacing) would only render as a bare marker.
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var obfuscatedOutput = ObfuscateLogValue(line.TrimEnd());
        if (isError)
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    "{CommandTimestamp}" + OutputLinePrefix + "{CommandError}",
                    GetTimestamp(effectiveOptions),
                    obfuscatedOutput);
            }
        }
        else
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    "{CommandTimestamp}" + OutputLinePrefix + "{CommandOutput}",
                    GetTimestamp(effectiveOptions),
                    obfuscatedOutput);
            }
        }
    }

    /// <summary>
    /// Splits captured output into non-blank lines so each one carries the same marker as
    /// streamed output.
    /// </summary>
    internal static IEnumerable<string> GetOutputLines(string output) =>
        output
            .Split('\n')
            .Select(static line => line.TrimEnd())
            .Where(static line => !string.IsNullOrWhiteSpace(line));

    private static (string Output, string Error) ManipulateOutput(
        Func<string, string>? manipulator,
        string standardOutput,
        string standardError)
    {
        if (manipulator is null)
        {
            return (standardOutput, standardError);
        }

        return (manipulator(standardOutput), manipulator(standardError));
    }

    private static string BuildCommandStatus(
        CommandLoggingOptions options,
        bool isSuccess,
        int? exitCode,
        TimeSpan? runTime)
    {
        var showExecutionTime = options.IncludesExecutionTime;
        var showExitCode = options.IncludesExitCode;
        if (!showExecutionTime && !showExitCode)
        {
            return !isSuccess
                   && options.Verbosity >= CommandLogVerbosity.Normal
                   && options.IncludesStandardError
                       ? " ✗"
                       : string.Empty;
        }

        var status = new StringBuilder()
            .Append(' ')
            .Append(isSuccess ? '✓' : '✗');

        if (showExecutionTime)
        {
            status.Append(" [").Append(runTime?.ToDisplayString() ?? "?");
        }

        if (showExitCode)
        {
            status.Append(showExecutionTime ? ", " : " [").Append("exit ").Append(exitCode);
        }

        return status.Append(']').ToString();
    }

    private void LogCapturedOutput(
        CommandLoggingOptions options,
        string output)
    {
        if (string.IsNullOrWhiteSpace(output)
            || !options.IncludesStandardOutput)
        {
            return;
        }

        // Obfuscate before splitting so secrets that span lines are still masked.
        var obfuscatedOutput = _secretObfuscator.Obfuscate(output, null);
        foreach (var line in GetOutputLines(obfuscatedOutput))
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    "{CommandTimestamp}" + OutputLinePrefix + "{CommandOutput}",
                    GetTimestamp(options),
                    new PreObfuscatedLogValue(line));
            }
        }
    }

    private void LogCapturedError(
        CommandLoggingOptions options,
        string error,
        bool isSuccess)
    {
        if (string.IsNullOrWhiteSpace(error)
            || !options.IncludesStandardError
            || (isSuccess && options.ShowStandardError is null))
        {
            return;
        }

        // Successful tools often write progress to stderr. Keep it visible without failure annotations.
        var obfuscatedError = _secretObfuscator.Obfuscate(error, null);
        if (isSuccess)
        {
            foreach (var line in GetOutputLines(obfuscatedError))
            {
                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation(
                        "{CommandTimestamp}" + OutputLinePrefix + "{CommandError}",
                        GetTimestamp(options),
                        new PreObfuscatedLogValue(line));
                }
            }

            return;
        }

        // Standard error stays one warning so build systems raise a single annotation for it;
        // continuation lines are indented to align under the first.
        var errorText = string.Join(
            Environment.NewLine + ErrorContinuationIndent,
            GetOutputLines(obfuscatedError));
        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning("{CommandTimestamp}" + ErrorLinePrefix + "{CommandError}", GetTimestamp(options), new PreObfuscatedLogValue(errorText));
        }
    }

    private void LogCommandStatus(
        CommandLoggingOptions options,
        string? inputToLog,
        bool isSuccess,
        int? exitCode,
        TimeSpan? runTime)
    {
        var commandStatus = BuildCommandStatus(options, isSuccess, exitCode, runTime);
        if (string.IsNullOrEmpty(commandStatus)
            && options.Verbosity >= CommandLogVerbosity.Normal)
        {
            commandStatus = isSuccess ? "✓" : "✗";
        }

        if (!string.IsNullOrEmpty(commandStatus))
        {
            var obfuscatedInput = options.IncludesCommandArguments
                ? ObfuscateLogValue(inputToLog)
                : new PreObfuscatedLogValue(LoggingConstants.CommandMask);
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    "{CommandTimestamp}{CommandStatus} {Input}",
                    GetTimestamp(options),
                    commandStatus.TrimStart(),
                    obfuscatedInput);
            }
        }
    }

    private PreObfuscatedLogValue ObfuscateLogValue(string? value) =>
        new(_secretObfuscator.Obfuscate(value, null));

    private static string GetTimestamp(CommandLoggingOptions options) =>
        options.IncludesTimestamps ? $"[{DateTimeOffset.UtcNow:O}] " : string.Empty;
}
