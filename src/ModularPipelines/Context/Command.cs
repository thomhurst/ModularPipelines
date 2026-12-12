using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using ModularPipelines.Constants;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Exceptions;
using ModularPipelines.Helpers.Internal;
using ModularPipelines.Logging;
using ModularPipelines.Options;
using ModularPipelines.Secrets;
using ModularPipelines.Tracing;
using ModularPipelines.Validation;
using CommandResult = ModularPipelines.CommandResult;

namespace ModularPipelines.Context;

/// <summary>
/// Orchestrates command-line tool execution by coordinating argument building,
/// placeholder replacement, and command execution.
/// </summary>
internal sealed partial class Command(
    ICommandLogger commandLogger,
    ICommandLineBuilder commandLineBuilder,
    IEnumerable<ICommandInterceptor> commandInterceptors,
    ISecretProvider secretProvider,
    ISecretRegistry secretRegistry,
    ISecretObfuscator secretObfuscator,
    ICommandExecutionCounter commandExecutionCounter,
    IOptions<PipelineOptions> pipelineOptions,
    PipelineWorkingDirectory pipelineWorkingDirectory,
    WindowsJobLifetime windowsJobLifetime) : ICommandContext
{
    // Win32 ERROR_FILE_NOT_FOUND and Unix ENOENT both use native error code 2.
    private const int FileNotFoundNativeErrorCode = 2;

    private sealed record PreparedCommandInvocation(
        CommandLine CommandLine,
        CommandLineToolOptions ToolOptions,
        CommandExecutionOptions ExecutionOptions,
        string RawCommandInput,
        string WorkingDirectory,
        IReadOnlyDictionary<string, string?> RawEnvironmentVariables,
        int SudoPrefixLength,
        ProcessCommand Command,
        Lazy<string> InputToLog);

    private readonly ICommandLogger _commandLogger = commandLogger;
    private readonly WindowsJobLifetime _windowsJobLifetime = windowsJobLifetime;
    private readonly ICommandLineBuilder _commandLineBuilder = commandLineBuilder;
    private readonly IEnumerable<ICommandInterceptor> _commandInterceptors = commandInterceptors;
    private readonly ISecretProvider _secretProvider = secretProvider;
    private readonly ISecretRegistry _secretRegistry = secretRegistry;
    private readonly ISecretObfuscator _secretObfuscator = secretObfuscator;
    private readonly ICommandExecutionCounter _commandExecutionCounter = commandExecutionCounter;
    private readonly IOptions<PipelineOptions> _pipelineOptions = pipelineOptions;
    private readonly PipelineWorkingDirectory _pipelineWorkingDirectory = pipelineWorkingDirectory;

    public Task<CommandResult> ExecuteCommandLineToolAsync(
        CommandLineToolOptions options,
        CommandExecutionOptions? executionOptions = null,
        CancellationToken cancellationToken = default)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            cancellationToken = ModuleCancellationScope.CurrentToken;
        }

        return ExecuteCommandAsync(options, executionOptions, interceptCommands: true, cancellationToken);
    }

    private Task<CommandResult> ExecuteCommandAsync(
        CommandLineToolOptions options,
        CommandExecutionOptions? executionOptions,
        bool interceptCommands,
        CancellationToken cancellationToken)
    {
        executionOptions ??= new CommandExecutionOptions();
        ValidateTimeouts(executionOptions);
        return ExecuteValidatedCommandAsync(options, executionOptions, interceptCommands, cancellationToken);
    }

    private static void ValidateTimeouts(CommandExecutionOptions options)
    {
        if (options.ExecutionTimeout is { } timeout)
        {
            TimeoutValidation.ThrowIfInvalid(timeout, nameof(CommandExecutionOptions.ExecutionTimeout));
        }

        TimeoutValidation.ThrowIfInvalid(options.GracefulShutdownTimeout,
            nameof(CommandExecutionOptions.GracefulShutdownTimeout), allowZero: true);
        TimeoutValidation.ThrowIfInvalid(options.OutputDrainTimeout,
            nameof(CommandExecutionOptions.OutputDrainTimeout), allowZero: true);
    }

    private async Task<CommandResult> ExecuteValidatedCommandAsync(
        CommandLineToolOptions options,
        CommandExecutionOptions? executionOptions,
        bool interceptCommands,
        CancellationToken cancellationToken)
    {
        var execOpts = (executionOptions ?? new CommandExecutionOptions()) with
        {
            WorkingDirectory = executionOptions?.WorkingDirectory is { } workingDirectory
                ? _pipelineWorkingDirectory.ResolvePath(workingDirectory)
                : _pipelineWorkingDirectory.Path,
        };
        RegisterSecrets(options, execOpts);
        (ProcessCommand Command, string CommandInput, string Tool, List<string> ParsedArgs, int SudoPrefixLength) commandDetails;
        try
        {
            commandDetails = CreateCommand(options, execOpts);
        }
        catch (Exception exception)
        {
            using var creationActivity = ModuleActivityTracing.StartCommandActivity(options.GetType().Name);
            ModuleActivityTracing.RecordCommandFailure(
                creationActivity,
                exception,
                _secretObfuscator.Obfuscate(exception.Message, execOpts));
            throw;
        }

        _commandExecutionCounter.Record(AmbientModuleContext.CurrentModuleType);
        var (command, commandInput, tool, parsedArgs, sudoPrefixLength) = commandDetails;

        cancellationToken.ThrowIfCancellationRequested();

        using var timeoutCancellationToken = CreateTimeoutCancellationToken(execOpts);
        using var linkedCancellationToken =
            CreateLinkedCancellationToken(timeoutCancellationToken, cancellationToken);
        var obfuscatedTool = _secretObfuscator.Obfuscate(tool, execOpts);
        using var activity = ModuleActivityTracing.StartCommandActivity(obfuscatedTool);
        var invocation = new PreparedCommandInvocation(
            new CommandLine(tool, parsedArgs),
            options,
            execOpts,
            commandInput,
            command.WorkingDirPath,
            GetRawEnvironmentVariables(command),
            sudoPrefixLength,
            command,
            CreateInputToLog(commandInput, execOpts, activity));

        try
        {
            return await ExecuteCommandCoreAsync(
                    invocation,
                    activity,
                    interceptCommands,
                    timeoutCancellationToken,
                    linkedCancellationToken.Token,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested
                  && timeoutCancellationToken?.IsCancellationRequested is true)
        {
            var timeoutException = CreateTimeoutException(execOpts, exception);
            ModuleActivityTracing.RecordCommandFailure(
                activity,
                timeoutException,
                _secretObfuscator.Obfuscate(timeoutException.Message, execOpts));
            throw timeoutException;
        }
        catch (Exception exception)
        {
            ModuleActivityTracing.RecordCommandFailure(
                activity,
                exception,
                _secretObfuscator.Obfuscate(exception.Message, execOpts));
            throw;
        }
    }

    private void RegisterSecrets(
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions)
    {
        _secretRegistry.AddSecrets(_secretProvider.GetSecretsInObject(options));
        _secretRegistry.AddSecrets(_secretProvider.GetSecretsInObject(executionOptions));
        _secretRegistry.AddSecrets(_secretProvider.GetSecretsInObject(executionOptions.CommandLineCredentials));
        if (executionOptions.StandardInputIsSecret)
        {
            _secretRegistry.AddSecret(executionOptions.StandardInput);
        }
    }

    private (ProcessCommand Command, string CommandInput, string Tool, List<string> Arguments, int SudoPrefixLength) CreateCommand(
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions)
    {
        var commandLine = _commandLineBuilder.Build(options);
        var tool = commandLine.Tool;
        var arguments = commandLine.Arguments.ToList();
        var sudoPrefixLength = 0;
        if (executionOptions.Sudo)
        {
            var sudoArguments = CreateSudoPrefix(executionOptions);
            sudoPrefixLength = sudoArguments.Count;
            sudoArguments.Add(tool);
            arguments.InsertRange(0, sudoArguments);
            tool = "sudo";
        }

        var (command, input) = CreateCliCommand(tool, arguments, executionOptions);
        return (command, input, tool, arguments, sudoPrefixLength);
    }

    private static List<string> CreateSudoPrefix(CommandExecutionOptions executionOptions)
    {
        var sudoArguments = new List<string> { "-n" };
        var preservedVariables = executionOptions.EnvironmentVariables?
            .Where(pair => pair.Value is not null)
            .Select(pair => pair.Key)
            .ToArray() ?? [];
        if (preservedVariables.Any(name => name.Contains(',')))
        {
            throw new ArgumentException(
                "Environment variable names cannot contain commas when Sudo is enabled.",
                nameof(executionOptions));
        }

        if (preservedVariables.Length > 0)
        {
            sudoArguments.Add($"--preserve-env={string.Join(',', preservedVariables)}");
        }

        sudoArguments.Add("--");
        return sudoArguments;
    }

    private static (ProcessCommand Command, string Input) CreateCliCommand(
        string tool,
        IEnumerable<string> arguments,
        CommandExecutionOptions executionOptions)
    {
        var preparedCommand = CliCommandFactory.Create(tool, arguments, executionOptions);
        return (preparedCommand.Command, preparedCommand.Input);
    }

    private Lazy<string> CreateInputToLog(
        string commandInput,
        CommandExecutionOptions executionOptions,
        Activity? activity)
    {
        return new Lazy<string>(() =>
        {
            var input = GetInputToLog(commandInput, executionOptions);
            RecordTelemetryCommandInput(activity, input, executionOptions);
            return input;
        });
    }

    /// <summary>
    /// Prepares a command that an interceptor changed before passing it on. The command line is used
    /// as given, except that a retained framework-generated sudo prefix is refreshed for environment changes.
    /// </summary>
    private PreparedCommandInvocation PrepareChangedInvocation(
        CommandInvocation invocation,
        PreparedCommandInvocation received,
        Activity? activity)
    {
        var toolOptions = invocation.ToolOptions ?? received.ToolOptions;
        ValidateTimeouts(invocation.ExecutionOptions);
        var usesReceivedWorkingDirectory = string.Equals(
            invocation.WorkingDirectory,
            received.WorkingDirectory,
            StringComparison.Ordinal);
        var workingDirectory = usesReceivedWorkingDirectory
            ? invocation.ExecutionOptions.WorkingDirectory
            : invocation.WorkingDirectory;
        var executionOptions = invocation.ExecutionOptions with
        {
            WorkingDirectory = workingDirectory is null
                ? _pipelineWorkingDirectory.Path
                : _pipelineWorkingDirectory.ResolvePath(workingDirectory),
        };
        RegisterSecrets(toolOptions, executionOptions);
        var commandLine = invocation.CommandLine;
        var sudoPrefixLength = 0;
        if (received.SudoPrefixLength > 0
            && string.Equals(commandLine.Tool, received.CommandLine.Tool, StringComparison.Ordinal)
            && commandLine.Arguments.Take(received.SudoPrefixLength)
                .SequenceEqual(received.CommandLine.Arguments.Take(received.SudoPrefixLength), StringComparer.Ordinal))
        {
            var sudoArguments = CreateSudoPrefix(executionOptions);
            sudoPrefixLength = sudoArguments.Count;
            sudoArguments.AddRange(commandLine.Arguments.Skip(received.SudoPrefixLength));
            commandLine = new CommandLine(commandLine.Tool, sudoArguments);
        }

        var (command, commandInput) = CreateCliCommand(
            commandLine.Tool,
            commandLine.Arguments,
            executionOptions);
        return new PreparedCommandInvocation(
            commandLine,
            toolOptions,
            executionOptions,
            commandInput,
            command.WorkingDirPath,
            GetRawEnvironmentVariables(command),
            sudoPrefixLength,
            command,
            CreateInputToLog(commandInput, executionOptions, activity));
    }

    private async Task<CommandResult> ExecuteCommandCoreAsync(
        PreparedCommandInvocation invocation,
        Activity? activity,
        bool interceptCommands,
        CancellationTokenSource? timeoutCancellationToken,
        CancellationToken executionCancellationToken,
        CancellationToken callerCancellationToken)
    {
        executionCancellationToken.ThrowIfCancellationRequested();

        var interceptors = interceptCommands
            ? _commandInterceptors as ICommandInterceptor[] ?? [.. _commandInterceptors]
            : [];
        if (interceptors.Length == 0)
        {
            var result = await ExecuteInvocationAsync(
                    invocation,
                    timeoutCancellationToken,
                    executionCancellationToken,
                    callerCancellationToken)
                .ConfigureAwait(false);
            ModuleActivityTracing.RecordCommandResult(activity, result, invocation.ExecutionOptions.SuccessExitCodes.Contains(result.ExitCode));
            return result;
        }

        var pipeline = new InterceptionPipeline(this, invocation, activity, timeoutCancellationToken, callerCancellationToken);
        var interceptedResult = await pipeline.ExecuteAsync(interceptors, executionCancellationToken).ConfigureAwait(false);
        ModuleActivityTracing.RecordCommandResult(activity, interceptedResult, pipeline.ExecutionOptions.SuccessExitCodes.Contains(interceptedResult.ExitCode));
        return interceptedResult;
    }

    private async ValueTask<CommandResult> ExecuteInvocationAsync(
        PreparedCommandInvocation invocation,
        CancellationTokenSource? timeoutCancellationToken,
        CancellationToken executionCancellationToken,
        CancellationToken callerCancellationToken)
    {
        executionCancellationToken.ThrowIfCancellationRequested();

        if (OperatingSystem.IsWindows() && invocation.ToolOptions is BashFileOptions bashOptions)
        {
            invocation = await PrepareBashFileInvocationAsync(invocation, bashOptions, executionCancellationToken).ConfigureAwait(false);
        }

        return invocation.ExecutionOptions.InternalDryRun
            ? ExecuteDryRun(
                invocation.Command,
                invocation.RawCommandInput,
                invocation.ToolOptions,
                invocation.ExecutionOptions,
                invocation.InputToLog,
                invocation.RawEnvironmentVariables)
            : await Of(
                    invocation.Command,
                    invocation.RawCommandInput,
                    invocation.ToolOptions,
                    invocation.ExecutionOptions,
                    invocation.InputToLog,
                    invocation.RawEnvironmentVariables,
                    timeoutCancellationToken,
                    executionCancellationToken,
                    callerCancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<PreparedCommandInvocation> PrepareBashFileInvocationAsync(
        PreparedCommandInvocation invocation,
        BashFileOptions options,
        CancellationToken cancellationToken)
    {
        var arguments = invocation.CommandLine.Arguments.ToList();
        var pathIndex = arguments.IndexOf(options.FilePath);
        if (pathIndex < 0)
        {
            // A manually replaced command line no longer contains the script operand.
            return invocation;
        }

        var usesSudo = invocation.SudoPrefixLength > 0;
        if (pathIndex != arguments.LastIndexOf(options.FilePath))
        {
            // A preceding option value or a script argument may equal the script operand.
            var pathMarker = Guid.NewGuid().ToString("N");
            var generatedArguments = _commandLineBuilder.Build(options with { FilePath = pathMarker }).Arguments.ToList();
            var generatedPathIndex = generatedArguments.IndexOf(pathMarker);
            if (generatedPathIndex < 0)
            {
                return invocation;
            }

            generatedArguments[generatedPathIndex] = options.FilePath;
            var offset = usesSudo ? invocation.SudoPrefixLength + 1 : 0;
            if (!arguments.Skip(offset).SequenceEqual(generatedArguments, StringComparer.Ordinal))
            {
                // An interceptor supplied a different command line; do not guess which operand it retained.
                return invocation;
            }

            pathIndex = offset + generatedPathIndex;
        }

        var tool = usesSudo ? arguments[invocation.SudoPrefixLength] : invocation.CommandLine.Tool;
        var preparedOptions = await Bash.PrepareFileAsync(
            options with { Tool = tool },
            invocation.ExecutionOptions,
            _pipelineWorkingDirectory,
            // Internal conversion runs inside the active interceptor chain; never enter that chain again.
            (toolOptions, executionOptions, token) => ExecuteCommandAsync(toolOptions, executionOptions, interceptCommands: false, token),
            cancellationToken).ConfigureAwait(false);
        arguments[pathIndex] = preparedOptions.FilePath;
        if (string.Equals(preparedOptions.Tool, Path.Combine(Environment.SystemDirectory, "bash.exe"), StringComparison.OrdinalIgnoreCase))
        {
            // The legacy WSL launcher reparses its arguments through a shell, expanding literal paths
            // and script arguments. --exec passes them directly to Bash without another shell.
            preparedOptions = preparedOptions with { Tool = Path.Combine(Environment.SystemDirectory, "wsl.exe") };
            arguments.InsertRange(usesSudo ? invocation.SudoPrefixLength + 1 : 0, ["--exec", "bash"]);
        }

        if (usesSudo)
        {
            arguments[invocation.SudoPrefixLength] = preparedOptions.Tool!;
        }

        tool = usesSudo ? invocation.CommandLine.Tool : preparedOptions.Tool!;

        var (command, commandInput) = CreateCliCommand(tool, arguments, invocation.ExecutionOptions);
        return invocation with
        {
            CommandLine = new CommandLine(tool, arguments),
            ToolOptions = preparedOptions,
            Command = command,
            RawCommandInput = commandInput,
            RawEnvironmentVariables = GetRawEnvironmentVariables(command),
            InputToLog = CreateInputToLog(commandInput, invocation.ExecutionOptions, Activity.Current),
        };
    }

    private void RecordTelemetryCommandInput(
        Activity? activity,
        string inputToLog,
        CommandExecutionOptions executionOptions)
    {
        if (activity is null)
        {
            return;
        }

        ModuleActivityTracing.RecordCommandInput(
            activity,
            GetTelemetryCommandInput(inputToLog, executionOptions));
    }

    /// <summary>
    /// Completes a result returned by an interceptor that did not call the rest of the pipeline.
    /// </summary>
    private CommandResult CompleteShortCircuitedResult(
        CommandResult intercepted,
        PreparedCommandInvocation invocation)
    {
        var executionOptions = invocation.ExecutionOptions;
        var result = ApplyCommandMetadata(
            intercepted,
            invocation.Command,
            invocation,
            executionOptions);
        LogInterceptedCommand(invocation.ToolOptions, executionOptions, invocation.InputToLog.Value, result);
        if (executionOptions.ShouldThrowForExitCode(result.ExitCode))
        {
            throw CommandException.FromAlreadyObfuscatedResult(CreateFailureResult(
                invocation.Command,
                executionOptions,
                result.CommandInput,
                result.ExitCode,
                result.Duration,
                result.StandardOutput,
                result.StandardError,
                invocation.RawEnvironmentVariables,
                result.StartTime,
                result.EndTime,
                result.StandardOutputTruncatedCharacters,
                result.StandardErrorTruncatedCharacters));
        }

        return result;
    }

    private (CommandInvocation Invocation, long SecretVersion) CreatePublicInvocation(
        PreparedCommandInvocation invocation,
        CommandExecutionOptions executionOptions)
    {
        var (commandInput, environmentVariables, secretVersion) =
            CreatePublicCommandMetadata(invocation, executionOptions);

        return (new CommandInvocation(
            invocation.CommandLine,
            invocation.ToolOptions,
            invocation.ExecutionOptions,
            commandInput,
            invocation.WorkingDirectory,
            environmentVariables), secretVersion);
    }

    /// <summary>
    /// Runs the registered interceptors as middleware around process execution. The first registered
    /// interceptor is outermost.
    /// </summary>
    private sealed class InterceptionPipeline(
        Command owner,
        PreparedCommandInvocation original,
        Activity? activity,
        CancellationTokenSource? timeoutCancellationToken,
        CancellationToken callerCancellationToken)
    {
        private CommandInvocation? _publicInvocation;
        private PreparedCommandInvocation _publicPrepared = original;
        private long _publicSecretVersion = long.MinValue;
        private CancellationToken _executionCancellationToken;

        public CommandExecutionOptions ExecutionOptions { get; private set; } = original.ExecutionOptions;

        public ValueTask<CommandResult> ExecuteAsync(
            ICommandInterceptor[] interceptors,
            CancellationToken cancellationToken)
        {
            _executionCancellationToken = cancellationToken;
            CommandDelegate pipeline = TerminalAsync;
            for (var index = interceptors.Length - 1; index >= 0; index--)
            {
                var interceptor = interceptors[index];
                var next = pipeline;
                pipeline = (invocation, token) => InvokeInterceptorAsync(interceptor, invocation, next, token);
            }

            return pipeline(Publish(_publicPrepared), cancellationToken);
        }

        private async ValueTask<CommandResult> InvokeInterceptorAsync(
            ICommandInterceptor interceptor,
            CommandInvocation invocation,
            CommandDelegate next,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = Resolve(invocation);
            var canReusePublicInvocation = ReferenceEquals(invocation, _publicInvocation)
                                          && _publicSecretVersion == owner._secretProvider.Version;
            var publicInvocation = canReusePublicInvocation
                ? invocation
                : Publish(prepared);

            var nextCalled = false;
            var result = await interceptor
                             .InvokeAsync(
                                 publicInvocation,
                                 (nextInvocation, nextToken) =>
                                 {
                                     nextCalled = true;
                                     return next(nextInvocation, nextToken);
                                 },
                                 cancellationToken)
                             .ConfigureAwait(false)
                         ?? throw new InvalidOperationException(
                             $"Command interceptor '{interceptor.GetType().FullName}' returned a null result.");
            cancellationToken.ThrowIfCancellationRequested();

            if (nextCalled)
            {
                return result;
            }

            ExecutionOptions = prepared.ExecutionOptions;
            return owner.CompleteShortCircuitedResult(result, prepared);
        }

        private async ValueTask<CommandResult> TerminalAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken)
        {
            var prepared = Resolve(invocation);
            ExecutionOptions = prepared.ExecutionOptions;
            // An interceptor may pass its own token, but it cannot drop the caller and timeout cancellation.
            if (!cancellationToken.CanBeCanceled || cancellationToken == _executionCancellationToken)
            {
                return await owner.ExecuteInvocationAsync(
                        prepared,
                        timeoutCancellationToken,
                        _executionCancellationToken,
                        callerCancellationToken)
                    .ConfigureAwait(false);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                _executionCancellationToken,
                cancellationToken);
            return await owner.ExecuteInvocationAsync(
                    prepared,
                    timeoutCancellationToken,
                    linked.Token,
                    callerCancellationToken)
                .ConfigureAwait(false);
        }

        private PreparedCommandInvocation Resolve(CommandInvocation invocation)
        {
            if (ReferenceEquals(invocation, _publicInvocation))
            {
                return _publicPrepared;
            }

            var received = _publicPrepared;
            if (Equals(invocation.CommandLine, received.CommandLine)
                && Equals(invocation.ExecutionOptions, received.ExecutionOptions)
                && string.Equals(invocation.WorkingDirectory, received.WorkingDirectory, StringComparison.Ordinal))
            {
                return invocation.ToolOptions is null || ReferenceEquals(invocation.ToolOptions, received.ToolOptions)
                    ? received
                    : received with { ToolOptions = invocation.ToolOptions };
            }

            return owner.PrepareChangedInvocation(invocation, received, activity);
        }

        private CommandInvocation Publish(PreparedCommandInvocation prepared)
        {
            var (invocation, secretVersion) = owner.CreatePublicInvocation(prepared, prepared.ExecutionOptions);
            _publicInvocation = invocation;
            _publicPrepared = prepared;
            _publicSecretVersion = secretVersion;
            return invocation;
        }
    }

    private (string CommandInput, IReadOnlyDictionary<string, string?> EnvironmentVariables, long SecretVersion)
        CreatePublicCommandMetadata(
            PreparedCommandInvocation invocation,
            CommandExecutionOptions executionOptions)
    {
        while (true)
        {
            var versionBefore = _secretProvider.Version;
            if ((versionBefore & 1) != 0)
            {
                Thread.Yield();
                continue;
            }

            var commandInput = _secretObfuscator.Obfuscate(
                invocation.RawCommandInput,
                executionOptions);
            var environmentVariables = ObfuscateEnvironmentVariables(
                invocation.RawEnvironmentVariables,
                executionOptions);
            if (_secretProvider.Version != versionBefore)
            {
                continue;
            }

            return (commandInput, environmentVariables, versionBefore);
        }
    }

    private CommandResult ExecuteDryRun(
        ProcessCommand command,
        string commandInput,
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions,
        Lazy<string> inputToLog,
        IReadOnlyDictionary<string, string?> rawEnvironmentVariables)
    {
        _commandLogger.Log(
            options: options,
            execOpts: executionOptions,
            inputToLog: inputToLog.Value,
            exitCode: 0,
            runTime: TimeSpan.Zero,
            standardOutput: "Dummy Output Response",
            standardError: "Dummy Error Response",
            commandWorkingDirPath: command.WorkingDirPath);

        return new CommandResult(
            command.WorkingDirPath,
            _secretObfuscator.Obfuscate(commandInput, executionOptions),
            ObfuscateEnvironmentVariables(rawEnvironmentVariables, executionOptions));
    }

    private CommandResult ApplyCommandMetadata(
        CommandResult result,
        ProcessCommand command,
        PreparedCommandInvocation invocation,
        CommandExecutionOptions executionOptions)
    {
        var (commandInput, environmentVariables, _) =
            CreatePublicCommandMetadata(invocation, executionOptions);

        return result with
        {
            CommandInput = commandInput,
            WorkingDirectory = command.WorkingDirPath,
            EnvironmentVariables = environmentVariables,
        };
    }

    private void LogInterceptedCommand(
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions,
        string inputToLog,
        CommandResult result)
    {
        _commandLogger.Log(
            options,
            executionOptions,
            inputToLog,
            result.ExitCode,
            result.Duration,
            result.StandardOutput,
            result.StandardError,
            result.WorkingDirectory);
    }

    private async Task<CommandResult> Of(
        ProcessCommand command,
        string commandInput,
        CommandLineToolOptions options,
        CommandExecutionOptions execOpts,
        Lazy<string> lazyInputToLog,
        IReadOnlyDictionary<string, string?> rawEnvironmentVariables,
        CancellationTokenSource? timeoutCancellationToken,
        CancellationToken executionCancellationToken,
        CancellationToken callerCancellationToken)
    {
        var standardOutputBuffer = new BoundedCommandOutputBuffer(execOpts.MaxCapturedOutputLength);
        var standardErrorBuffer = new BoundedCommandOutputBuffer(execOpts.MaxCapturedOutputLength);
        var completeStandardOutputBuffer = CreateCompleteOutputBuffer(execOpts);
        var completeStandardErrorBuffer = CreateCompleteOutputBuffer(execOpts);
        var outputLogger = _commandLogger as ICommandOutputLogger;
        using var deferredOutputLogger = CreateDeferredOutputLogger(
            outputLogger,
            options,
            execOpts);
        var stopwatch = Stopwatch.StartNew();

        var standardOutput = string.Empty;
        var standardError = string.Empty;

        var inputToLog = lazyInputToLog.Value;
        var loggingFailures = new DeferredCommandLoggingFailures();

        using var forcefulCancellationToken = new CancellationTokenSource();
        using var processTreeTerminator = new ProcessTreeTerminator(_commandLogger, _windowsJobLifetime);
        using var processTreeCancellationRegistration =
            forcefulCancellationToken.Token.Register(processTreeTerminator.Kill);

        var registration = executionCancellationToken.Register(
            () => ScheduleForcefulCancellation(
                forcefulCancellationToken,
                execOpts.GracefulShutdownTimeout,
                execOpts.InternalForcefulCancellationReady));
        loggingFailures.Capture(
            () => _commandLogger.LogCommandStart(
                options,
                execOpts,
                inputToLog,
                command.WorkingDirPath));
        await using (registration.ConfigureAwait(false))
        {
            ProcessRunResult result;
            try
            {
                var executionTask = ProcessRunner.RunAsync(
                    command,
                    new CommandOutputTarget(
                        standardOutputBuffer,
                        completeStandardOutputBuffer,
                        CreateStandardOutputLogger(deferredOutputLogger)),
                    new CommandOutputTarget(
                        standardErrorBuffer,
                        completeStandardErrorBuffer,
                        CreateStandardErrorLogger(deferredOutputLogger)),
                    execOpts.OutputEncoding,
                    execOpts.OutputDrainTimeout,
                    processTreeTerminator.Attach,
                    executionCancellationToken,
                    execOpts.StandardInput);
                using var descendantCaptureRegistration =
                    executionCancellationToken.Register(processTreeTerminator.BeginGracefulShutdown);
                result = await executionTask.ConfigureAwait(false);
                if (OperatingSystem.IsWindows())
                {
                    var (treeResourceUsage, diagnostic) = await processTreeTerminator
                        .GetCompletedWindowsJobResourceUsageAsync(executionCancellationToken).ConfigureAwait(false);
                    result = result with { TreeResourceUsage = treeResourceUsage };
                    if (diagnostic is not null)
                    {
                        loggingFailures.Capture(() => _commandLogger.LogWindowsJobAccountingUnavailable(execOpts, diagnostic));
                    }

                    executionCancellationToken.ThrowIfCancellationRequested();
                }

                await WaitForForcefulCancellationAsync(
                    processTreeTerminator,
                    executionCancellationToken,
                    forcefulCancellationToken.Token).ConfigureAwait(false);

                standardOutput = GetDiagnosticOutput(standardOutputBuffer, execOpts);
                standardError = GetDiagnosticOutput(standardErrorBuffer, execOpts);
            }
            catch (Exception e) when (e is not CommandException)
            {
                await WaitForForcefulCancellationAsync(
                    processTreeTerminator,
                    executionCancellationToken,
                    forcefulCancellationToken.Token).ConfigureAwait(false);

                standardOutput = GetDiagnosticOutput(standardOutputBuffer, execOpts);
                standardError = GetDiagnosticOutput(standardErrorBuffer, execOpts);

                loggingFailures.Capture(
                    () => LogCommandCompletion(
                        options,
                        execOpts,
                        inputToLog,
                        null,
                        stopwatch.Elapsed,
                        standardOutput,
                        standardError,
                        completeStandardOutputBuffer,
                        completeStandardErrorBuffer,
                        deferredOutputLogger,
                        command.WorkingDirPath,
                        standardOutputBuffer.TruncatedCharacters,
                        standardErrorBuffer.TruncatedCharacters));
                var failure = loggingFailures.CombineWith(e);

                ThrowCallerCancellationIfRequired(e, failure, callerCancellationToken);

                throw CreateExecutionFailure(
                    e,
                    failure,
                    command,
                    execOpts,
                    commandInput,
                    stopwatch.Elapsed,
                    standardOutput,
                    standardError,
                    rawEnvironmentVariables,
                    timeoutCancellationToken,
                    standardOutputBuffer.TruncatedCharacters,
                    standardErrorBuffer.TruncatedCharacters,
                    callerCancellationToken);
            }

            _commandExecutionCounter.RecordResourceUsage(AmbientModuleContext.CurrentModuleType,
                result.TotalProcessorTime, result.PeakWorkingSetBytes, result.TreeResourceUsage);

            if (result.OutputMayBeIncomplete)
            {
                loggingFailures.Capture(() => _commandLogger.LogOutputDrainTimeout(options, execOpts));
            }

            var commandFailure = CreateCommandFailure(
                command,
                result,
                execOpts,
                commandInput,
                standardOutput,
                standardError,
                rawEnvironmentVariables,
                standardOutputBuffer.TruncatedCharacters,
                standardErrorBuffer.TruncatedCharacters);

            loggingFailures.Capture(
                () => LogCommandCompletion(
                    options,
                    execOpts,
                    inputToLog,
                    result.ExitCode,
                    result.RunTime,
                    standardOutput,
                    standardError,
                    completeStandardOutputBuffer,
                    completeStandardErrorBuffer,
                    deferredOutputLogger,
                    command.WorkingDirPath,
                    standardOutputBuffer.TruncatedCharacters,
                    standardErrorBuffer.TruncatedCharacters));
            if (commandFailure is not null && loggingFailures.HasFailures)
            {
                throw CommandException.FromAlreadyObfuscatedResult(
                    commandFailure.Result,
                    loggingFailures.CombineWith(commandFailure));
            }

            if (commandFailure is not null)
            {
                throw commandFailure;
            }

            loggingFailures.Throw();
            return new CommandResult(
                commandInput: _secretObfuscator.Obfuscate(commandInput, execOpts),
                workingDirectory: command.WorkingDirPath,
                standardOutput: standardOutputBuffer.TruncatedCharacters > 0 ? standardOutputBuffer.ToString() : standardOutput,
                standardError: standardErrorBuffer.TruncatedCharacters > 0 ? standardErrorBuffer.ToString() : standardError,
                environmentVariables: ObfuscateEnvironmentVariables(rawEnvironmentVariables, execOpts),
                startTime: result.StartTime,
                endTime: result.ExitTime,
                duration: result.RunTime,
                exitCode: result.ExitCode)
            {
                StandardOutputTruncatedCharacters = standardOutputBuffer.TruncatedCharacters,
                StandardErrorTruncatedCharacters = standardErrorBuffer.TruncatedCharacters,
                OutputMayBeIncomplete = result.OutputMayBeIncomplete,
                TotalProcessorTime = result.TotalProcessorTime,
                PeakWorkingSetBytes = result.PeakWorkingSetBytes,
                ProcessTreeTotalProcessorTime = result.TreeResourceUsage.TotalProcessorTime,
                PeakProcessTreeCommittedMemoryBytes = result.TreeResourceUsage.PeakCommittedMemoryBytes,
            };
        }
    }

    private string GetDiagnosticOutput(BoundedCommandOutputBuffer buffer, CommandExecutionOptions options)
    {
        if (buffer.TruncatedCharacters == 0)
        {
            return buffer.ToString();
        }

        return buffer.ToString((value, truncatedStart, truncatedEnd) =>
            _secretObfuscator.ObfuscateTruncated(value, options, truncatedStart, truncatedEnd));
    }

    private static bool ShouldPreserveCallerCancellation(
        Exception executionFailure,
        Exception combinedFailure,
        CancellationToken cancellationToken)
    {
        return executionFailure is OperationCanceledException
               && cancellationToken.IsCancellationRequested
               && ReferenceEquals(combinedFailure, executionFailure);
    }

    private static void ThrowCallerCancellationIfRequired(
        Exception executionFailure,
        Exception combinedFailure,
        CancellationToken callerCancellationToken)
    {
        if (!ShouldPreserveCallerCancellation(
                executionFailure,
                combinedFailure,
                callerCancellationToken))
        {
            return;
        }

        if (executionFailure is OperationCanceledException cancellationException
            && cancellationException.CancellationToken != callerCancellationToken)
        {
            throw cancellationException is TaskCanceledException
                ? new TaskCanceledException(
                    cancellationException.Message,
                    cancellationException,
                    callerCancellationToken)
                : new OperationCanceledException(
                    cancellationException.Message,
                    cancellationException,
                    callerCancellationToken);
        }

        System.Runtime.ExceptionServices.ExceptionDispatchInfo
            .Capture(executionFailure)
            .Throw();
    }

    private Exception CreateExecutionFailure(
        Exception executionFailure,
        Exception combinedFailure,
        ProcessCommand command,
        CommandExecutionOptions execOpts,
        string input,
        TimeSpan duration,
        string standardOutput,
        string standardError,
        IReadOnlyDictionary<string, string?> rawEnvironmentVariables,
        CancellationTokenSource? timeoutCancellationToken,
        long standardOutputTruncatedCharacters,
        long standardErrorTruncatedCharacters,
        CancellationToken cancellationToken)
    {
        if (executionFailure is OperationCanceledException
            && !cancellationToken.IsCancellationRequested
            && timeoutCancellationToken?.IsCancellationRequested is true)
        {
            return CreateTimeoutException(execOpts, combinedFailure);
        }

        var result = CreateFailureResult(
            command,
            execOpts,
            input,
            -1,
            duration,
            standardOutput,
            standardError,
            rawEnvironmentVariables,
            standardOutputTruncatedCharacters: standardOutputTruncatedCharacters,
            standardErrorTruncatedCharacters: standardErrorTruncatedCharacters);
        return IsExecutableNotFound(executionFailure)
            ? new ToolNotFoundException(
                _secretObfuscator.Obfuscate(command.TargetFilePath, execOpts),
                result,
                combinedFailure)
            : CommandException.FromAlreadyObfuscatedResult(result, combinedFailure);
    }

    private static bool IsExecutableNotFound(Exception exception)
    {
        if (exception is Win32Exception { NativeErrorCode: FileNotFoundNativeErrorCode })
        {
            return true;
        }

        if (exception is AggregateException aggregateException)
        {
            return aggregateException.InnerExceptions.Any(IsExecutableNotFound);
        }

        return exception.InnerException is not null
               && IsExecutableNotFound(exception.InnerException);
    }

    internal static TimeoutException CreateTimeoutException(
        CommandExecutionOptions executionOptions,
        Exception innerException)
    {
        var timeout = executionOptions.ExecutionTimeout!.Value;
        var source = timeout == CommandExecutionOptions.DefaultExecutionTimeout
            ? "the default CommandExecutionOptions.ExecutionTimeout"
            : "CommandExecutionOptions.ExecutionTimeout";
        return new TimeoutException(
            $"Command execution timed out after {timeout} ({source}). "
            + "Raise CommandExecutionOptions.ExecutionTimeout for long-running commands, "
            + "or set it to null to disable the timeout.",
            innerException);
    }

    private CommandResult CreateFailureResult(
        ProcessCommand command,
        CommandExecutionOptions execOpts,
        string input,
        int exitCode,
        TimeSpan duration,
        string standardOutput,
        string standardError,
        IReadOnlyDictionary<string, string?> rawEnvironmentVariables,
        DateTimeOffset? startTime = null,
        DateTimeOffset? endTime = null,
        long standardOutputTruncatedCharacters = 0,
        long standardErrorTruncatedCharacters = 0)
    {
        var completedAt = endTime ?? DateTimeOffset.UtcNow;
        var startedAt = startTime ?? completedAt - duration;
        return new CommandResult(
            commandInput: _secretObfuscator.Obfuscate(input, execOpts),
            workingDirectory: command.WorkingDirPath,
            standardOutput: _secretObfuscator.Obfuscate(standardOutput, execOpts),
            standardError: _secretObfuscator.Obfuscate(standardError, execOpts),
            environmentVariables: ObfuscateEnvironmentVariables(rawEnvironmentVariables, execOpts),
            startTime: startedAt,
            endTime: completedAt,
            duration: duration,
            exitCode: exitCode)
        {
            StandardOutputTruncatedCharacters = standardOutputTruncatedCharacters,
            StandardErrorTruncatedCharacters = standardErrorTruncatedCharacters,
        };
    }

    private static Dictionary<string, string?> GetRawEnvironmentVariables(ProcessCommand command)
    {
        var variables = new Dictionary<string, string?>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        foreach (var pair in command.EnvironmentVariables)
        {
            if (!CliCommandFactory.IsInternalEnvironmentVariable(pair.Key))
            {
                // Match ProcessCommand.CreateStartInfo: the last value for a name wins.
                variables[pair.Key] = pair.Value;
            }
        }

        return variables;
    }

    private Dictionary<string, string?> ObfuscateEnvironmentVariables(
        IReadOnlyDictionary<string, string?> rawEnvironmentVariables,
        CommandExecutionOptions executionOptions)
    {
        return rawEnvironmentVariables.ToDictionary(
            pair => pair.Key,
            pair => pair.Value is null
                ? null
                : _secretObfuscator.Obfuscate(pair.Value, executionOptions),
            OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
    }

    private CommandException? CreateCommandFailure(
        ProcessCommand command,
        ProcessRunResult result,
        CommandExecutionOptions execOpts,
        string input,
        string standardOutput,
        string standardError,
        IReadOnlyDictionary<string, string?> rawEnvironmentVariables,
        long standardOutputTruncatedCharacters,
        long standardErrorTruncatedCharacters)
    {
        return execOpts.ShouldThrowForExitCode(result.ExitCode)
            ? CommandException.FromAlreadyObfuscatedResult(CreateFailureResult(
                command,
                execOpts,
                input,
                result.ExitCode,
                result.RunTime,
                standardOutput,
                standardError,
                rawEnvironmentVariables,
                result.StartTime,
                result.ExitTime,
                standardOutputTruncatedCharacters,
                standardErrorTruncatedCharacters) with
            {
                OutputMayBeIncomplete = result.OutputMayBeIncomplete,
                TotalProcessorTime = result.TotalProcessorTime,
                PeakWorkingSetBytes = result.PeakWorkingSetBytes,
                ProcessTreeTotalProcessorTime = result.TreeResourceUsage.TotalProcessorTime,
                PeakProcessTreeCommittedMemoryBytes = result.TreeResourceUsage.PeakCommittedMemoryBytes,
            })
            : null;
    }

    private static BoundedCommandOutputBuffer? CreateCompleteOutputBuffer(CommandExecutionOptions options)
    {
        return options.OutputLoggingManipulator is null
            ? null
            : new BoundedCommandOutputBuffer(maximumLength: 0);
    }

    private static string GetInputToLog(string commandInput, CommandExecutionOptions options)
    {
        return options.InputLoggingManipulator is null
            ? commandInput
            : options.InputLoggingManipulator(commandInput);
    }

    private string GetTelemetryCommandInput(string inputToLog, CommandExecutionOptions options)
    {
        var loggingOptions = options.Logging
                             ?? _pipelineOptions.Value.Commands.Logging
                             ?? CommandLoggingOptions.Default;
        return !loggingOptions.IncludesCommandArguments
            ? LoggingConstants.CommandMask
            : _secretObfuscator.Obfuscate(inputToLog, options);
    }

    private static CancellationTokenSource? CreateTimeoutCancellationToken(CommandExecutionOptions options)
    {
        return options.ExecutionTimeout.HasValue
            ? new CancellationTokenSource(options.ExecutionTimeout.Value)
            : null;
    }

    private static CancellationTokenSource CreateLinkedCancellationToken(
        CancellationTokenSource? timeoutCancellationToken,
        CancellationToken cancellationToken)
    {
        return timeoutCancellationToken is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(timeoutCancellationToken.Token, cancellationToken);
    }

    private static void ScheduleForcefulCancellation(
        CancellationTokenSource forcefulCancellationToken,
        TimeSpan gracefulShutdownTimeout,
        Task? forcefulCancellationReady)
    {
        _ = ScheduleForcefulCancellationAsync(
            forcefulCancellationToken,
            gracefulShutdownTimeout,
            forcefulCancellationReady);
    }

    internal static async Task ScheduleForcefulCancellationAsync(
        CancellationTokenSource forcefulCancellationToken,
        TimeSpan gracefulShutdownTimeout,
        Task? forcefulCancellationReady)
    {
        try
        {
            if (forcefulCancellationReady is not null)
            {
                try
                {
                    await forcefulCancellationReady.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Trace.TraceError(
                        "Forceful cancellation readiness failed; arming the timer anyway: {0}",
                        exception);
                }
            }

            if (forcefulCancellationToken.Token.CanBeCanceled)
            {
                // Windows commands cannot receive a graceful interrupt, so waiting cannot help them exit.
                forcefulCancellationToken.CancelAfter(OperatingSystem.IsWindows() ? TimeSpan.Zero : gracefulShutdownTimeout);
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignored
        }
    }

    private static DeferredCommandOutputLogger? CreateDeferredOutputLogger(
        ICommandOutputLogger? outputLogger,
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions)
    {
        return outputLogger is not null && executionOptions.OutputLoggingManipulator is null
            ? new DeferredCommandOutputLogger(outputLogger, options, executionOptions)
            : null;
    }

    private static Action<string>? CreateStandardOutputLogger(
        DeferredCommandOutputLogger? outputLogger)
    {
        return outputLogger is null
            ? null
            : outputLogger.LogStandardOutputLine;
    }

    private static Action<string>? CreateStandardErrorLogger(
        DeferredCommandOutputLogger? outputLogger)
    {
        return outputLogger is null
            ? null
            : outputLogger.LogStandardErrorLine;
    }

    internal static async Task WaitForForcefulCancellationAsync(
        ProcessTreeTerminator processTreeTerminator,
        CancellationToken gracefulCancellationToken,
        CancellationToken forcefulCancellationToken)
    {
        if (!gracefulCancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            while (!forcefulCancellationToken.IsCancellationRequested && processTreeTerminator.HasRunningProcesses())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), forcefulCancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (forcefulCancellationToken.IsCancellationRequested)
        {
            // The graceful shutdown window elapsed.
        }

        if (forcefulCancellationToken.IsCancellationRequested)
        {
            // Token cancellation precedes callback dispatch. Disposing the registration now
            // could unregister a pending Kill callback and leave the descendants running.
            await processTreeTerminator.KillCompleted.ConfigureAwait(false);
        }
    }

    internal sealed partial class ProcessTreeTerminator(
        ICommandLogger commandLogger,
        WindowsJobLifetime windowsJobLifetime,
        Func<Process, SafeFileHandle?>? createWindowsJob = null) : IDisposable
    {
        private static readonly TimeSpan DescendantPollingInterval = TimeSpan.FromMilliseconds(10);
        private readonly Lock _lock = new();
        private readonly Dictionary<int, CapturedDescendant> _descendants = [];
        private readonly TaskCompletionSource _killCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Process? _process;
        private SafeFileHandle? _windowsJob;
        private Timer? _descendantCaptureTimer;
        private bool _disposed;
        private bool _killRequested;

        public Task KillCompleted => _killCompleted.Task;

        public void Attach(Process process)
        {
            var windowsJob = OperatingSystem.IsWindows()
                ? (createWindowsJob is null ? TryCreateWindowsJob(process) : createWindowsJob(process))
                : null;
            if (OperatingSystem.IsWindows() && windowsJob is null && !process.HasExited)
            {
                // RunAsync must kill the suspended child rather than resume it without containment.
                throw new InvalidOperationException("Failed to attach the Windows command to its containment job.");
            }

            if (windowsJob is not null)
            {
                windowsJobLifetime.Add(windowsJob);
            }

            lock (_lock)
            {
                _process = process;
                _windowsJob = windowsJob;

                if (!_killRequested)
                {
                    return;
                }
            }

            TryKill(process, windowsJob, ProcessTerminationReason.StartedAfterCancellation);
        }

        public void BeginGracefulShutdown()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            CaptureDescendants();

            lock (_lock)
            {
                if (_disposed || _killRequested)
                {
                    return;
                }

                _descendantCaptureTimer ??= new Timer(
                    static state => ((ProcessTreeTerminator) state!).CaptureDescendants(),
                    this,
                    DescendantPollingInterval,
                    DescendantPollingInterval);
            }
        }

        [SupportedOSPlatform("windows")]
        public async Task<(ProcessTreeResourceUsage Usage, string? Diagnostic)> GetCompletedWindowsJobResourceUsageAsync(
            CancellationToken cancellationToken)
        {
            var usage = ReadWindowsJobResourceUsage(out var diagnostic, out var jobStillActive);
            if (!jobStillActive)
            {
                return (usage, diagnostic);
            }

            // Windows can count an exited process until its last reference is released.
            // Limit the wait because a background descendant may intentionally outlive the command.
            var startedAt = Stopwatch.GetTimestamp();
            while (jobStillActive && Stopwatch.GetElapsedTime(startedAt) < TimeSpan.FromMilliseconds(100))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
                usage = ReadWindowsJobResourceUsage(out diagnostic, out jobStillActive);
            }

            return (usage, diagnostic);
        }

        [SupportedOSPlatform("windows")]
        private ProcessTreeResourceUsage ReadWindowsJobResourceUsage(out string? diagnostic, out bool jobStillActive)
        {
            jobStillActive = false;
            lock (_lock)
            {
                if (_windowsJob is not { IsInvalid: false, IsClosed: false } job)
                {
                    diagnostic = "The command has no open Windows job handle.";
                    return default;
                }

                try
                {
                    return WindowsNativeMethods.GetCompletedResourceUsage(job, out diagnostic, out jobStillActive);
                }
                catch (ObjectDisposedException)
                {
                    // Pipeline disposal can close its job handle concurrently.
                    diagnostic = "The Windows job handle closed during accounting.";
                    return default;
                }
            }
        }

        public bool HasRunningProcesses()
        {
            Process? process;
            SafeFileHandle? windowsJob;
            CapturedDescendant[] descendants;

            lock (_lock)
            {
                process = _process;
                windowsJob = _windowsJob;
                descendants = [.. _descendants.Values];
            }

            if (OperatingSystem.IsWindows() &&
                windowsJob is { IsInvalid: false, IsClosed: false })
            {
                return WindowsNativeMethods.HasActiveProcesses(windowsJob);
            }

            return (process is not null && IsRunning(process)) ||
                   descendants.Any(descendant => descendant.IsRunning());
        }

        public void Kill()
        {
            try
            {
                KillProcesses();
            }
            finally
            {
                _killCompleted.TrySetResult();
            }
        }

        private void KillProcesses()
        {
            Process? process;
            SafeFileHandle? windowsJob;
            CapturedDescendant[] descendants;
            Timer? descendantCaptureTimer;

            lock (_lock)
            {
                _killRequested = true;
                process = _process;
                windowsJob = _windowsJob;
                descendants = [.. _descendants.Values];
                descendantCaptureTimer = _descendantCaptureTimer;
                _descendantCaptureTimer = null;
            }

            descendantCaptureTimer?.Dispose();

            if (process is not null)
            {
                TryKill(process, windowsJob, ProcessTerminationReason.ForcefulCancellation);
            }

            foreach (var descendant in descendants)
            {
                TryKillDescendant(descendant, ProcessTerminationReason.ForcefulCancellation);
            }
        }

        public void Dispose()
        {
            SafeFileHandle? windowsJob;
            Timer? descendantCaptureTimer;

            lock (_lock)
            {
                _disposed = true;
                windowsJob = _windowsJob;
                descendantCaptureTimer = _descendantCaptureTimer;
                _windowsJob = null;
                _process = null;
                _descendantCaptureTimer = null;
                _descendants.Clear();
            }

            descendantCaptureTimer?.Dispose();
            // A completed command may have left a server running for another module. Keep that job
            // alive until pipeline disposal; empty jobs can release their native handles now.
            if (OperatingSystem.IsWindows() && windowsJob is { IsClosed: false } &&
                !WindowsNativeMethods.HasActiveProcesses(windowsJob))
            {
                windowsJobLifetime.Release(windowsJob);
            }
        }

        private void CaptureDescendants()
        {
            int[] processIds;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    var descendantProcessIds = _descendants.Values
                        .Where(descendant => descendant.IsRunning())
                        .Select(descendant => descendant.ProcessId);
                    processIds = _process is not null && IsRunning(_process)
                        ? [_process.Id, .. descendantProcessIds]
                        : [.. descendantProcessIds];
                }
                catch (InvalidOperationException)
                {
                    processIds = [];
                }
            }

            try
            {
                foreach (var processId in processIds.SelectMany(ProcessTree.GetDescendantProcessIds).Distinct())
                {
                    CaptureDescendant(processId);
                }
            }
            catch (InvalidOperationException)
            {
                // A process exited while its descendants were being captured.
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                // Timer and cancellation callbacks must never propagate process-discovery failures.
            }
        }

        private void CaptureDescendant(int processId)
        {
            try
            {
                using var descendant = Process.GetProcessById(processId);
                CaptureDescendant(new CapturedDescendant(processId, descendant.StartTime));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The descendant exited or its identity could not be read while it was being captured.
            }
        }

        internal void CaptureDescendant(CapturedDescendant descendant)
        {
            bool killDescendant;
            lock (_lock)
            {
                if (_disposed || !_descendants.TryAdd(descendant.ProcessId, descendant))
                {
                    return;
                }

                killDescendant = _killRequested;
            }

            if (killDescendant)
            {
                TryKillDescendant(descendant, ProcessTerminationReason.DescendantCapturedAfterCancellation);
            }
            else
            {
                // Interrupt each descendant once, including those spawned during grace.
                // A shell can defer its own SIGINT while waiting for a foreground child.
                using var process = descendant.TryOpenProcess();
                if (process is not null)
                {
                    ProcessRunner.Interrupt(process);
                }
            }
        }

        private void TryKillDescendant(CapturedDescendant descendant, ProcessTerminationReason reason)
        {
            using var process = descendant.TryOpenProcess();
            if (process is not null)
            {
                TryKill(process, null, reason);
            }
        }

        internal readonly record struct CapturedDescendant(int ProcessId, DateTime StartTime)
        {
            public bool IsRunning()
            {
                using var process = TryOpenProcess();
                return process is not null && ProcessTreeTerminator.IsRunning(process);
            }

            public Process? TryOpenProcess()
            {
                Process? process = null;
                try
                {
                    // StartTime is cached by Process: reopen the PID so this reads its current identity.
                    process = Process.GetProcessById(ProcessId);
                    if (process.StartTime == StartTime)
                    {
                        return process;
                    }
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // An exited or inaccessible process cannot be verified as our descendant.
                }

                process?.Dispose();
                return null;
            }
        }

        private static bool IsRunning(Process process)
        {
            try
            {
                return !process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (Win32Exception)
            {
                return false;
            }
        }

        [SupportedOSPlatform("windows")]
        private static SafeFileHandle? TryCreateWindowsJob(Process process)
        {
            var job = WindowsNativeMethods.CreateJobObject(nint.Zero, null);
            if (job.IsInvalid)
            {
                job.Dispose();
                return null;
            }

            try
            {
                if (WindowsNativeMethods.EnableKillOnClose(job) &&
                    WindowsNativeMethods.AssignProcessToJobObject(job, process.SafeHandle))
                {
                    return job;
                }
            }
            catch (InvalidOperationException)
            {
                // The process exited before it could be assigned.
            }

            job.Dispose();
            return null;
        }

        private void TryKill(Process process, SafeFileHandle? windowsJob, ProcessTerminationReason reason)
        {
            var target = DescribeProcess(process);
            try
            {
                if (OperatingSystem.IsWindows() &&
                    windowsJob is { IsInvalid: false, IsClosed: false })
                {
                    LogTermination(target, reason, ProcessTerminationMethod.WindowsJob);
                    if (WindowsNativeMethods.TerminateJobObject(windowsJob, 1))
                    {
                        return;
                    }
                }

                LogTermination(target, reason, ProcessTerminationMethod.ProcessTree);
                ProcessTree.Kill(
                    process,
                    descendant => LogTermination(DescribeProcess(descendant), reason, ProcessTerminationMethod.SingleProcess),
                    (descendant, exception) => LogTerminationFailure(DescribeProcess(descendant), exception));
            }
            catch (InvalidOperationException)
            {
                // The process already exited.
            }
            catch (Win32Exception exception)
            {
                // The process already exited or could not be terminated.
                LogTerminationFailure(target, exception);
            }
            catch (NotSupportedException)
            {
                // The process is remote.
            }
            catch (AggregateException exception) when (exception.Flatten().InnerExceptions.All(IsBestEffortKillFailure))
            {
                // .NET 11 reports descendants that exit during the tree walk as an aggregate. This runs from
                // cancellation callbacks, so an escaping exception would crash the process.
            }
        }

        private static bool IsBestEffortKillFailure(Exception exception) =>
            exception is InvalidOperationException or Win32Exception or NotSupportedException;

        // Termination runs from cancellation callbacks: a failing logger must never stop the kill.
        private void LogTermination(
            ProcessTerminationTarget target,
            ProcessTerminationReason reason,
            ProcessTerminationMethod method)
        {
            try
            {
                commandLogger.LogProcessTermination(target, reason, method);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                Trace.TraceError("Process termination logging failed: {0}", exception);
            }
        }

        private void LogTerminationFailure(ProcessTerminationTarget target, Exception terminationException)
        {
            try
            {
                commandLogger.LogProcessTerminationFailure(target, terminationException);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                Trace.TraceError("Process termination logging failed: {0}", exception);
            }
        }

        private static ProcessTerminationTarget DescribeProcess(Process process)
        {
            int? processId = null;
            string? processName = null;
            try
            {
                processId = process.Id;
                processName = process.ProcessName;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // The process exited or is inaccessible; log whatever was read.
            }

            return new ProcessTerminationTarget(processId, processName);
        }

        private static partial class WindowsNativeMethods
        {
            private const int JobObjectBasicAccountingInformation = 1;
            private const int JobObjectExtendedLimitInformation = 9;
            private const uint JobObjectLimitKillOnJobClose = 0x00002000;

            public static bool EnableKillOnClose(SafeFileHandle job)
            {
                var information = new ExtendedLimitInformation
                {
                    BasicLimitInformation = new BasicLimitInformation
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose,
                    },
                };
                return SetInformationJobObject(
                    job,
                    JobObjectExtendedLimitInformation,
                    in information,
                    (uint) Marshal.SizeOf<ExtendedLimitInformation>());
            }

            public static bool HasActiveProcesses(SafeFileHandle job)
            {
                return !TryGetBasicAccounting(job, out var information) || information.ActiveProcesses > 0;
            }

            public static ProcessTreeResourceUsage GetCompletedResourceUsage(
                SafeFileHandle job, out string? diagnostic, out bool jobStillActive)
            {
                jobStillActive = false;
                if (!TryGetBasicAccounting(job, out var accounting))
                {
                    diagnostic = $"The basic Windows job accounting query failed with Win32 error {Marshal.GetLastPInvokeError()}.";
                    return default;
                }

                // A background descendant can outlive the command's bounded output drain.
                // Leave tree metrics unavailable if the job is still active.
                jobStillActive = accounting.ActiveProcesses != 0;
                if (jobStillActive)
                {
                    diagnostic = $"The Windows job still reports {accounting.ActiveProcesses} active processes.";
                    return default;
                }

                diagnostic = null;
                long? peakMemory = null;
                if (QueryInformationJobObject(
                        job,
                        JobObjectExtendedLimitInformation,
                        out ExtendedLimitInformation limits,
                        (uint) Marshal.SizeOf<ExtendedLimitInformation>(),
                        out _)
                    && (ulong) limits.PeakJobMemoryUsed is > 0 and <= long.MaxValue)
                {
                    peakMemory = (long) limits.PeakJobMemoryUsed;
                }

                return new ProcessTreeResourceUsage(
                    TimeSpan.FromTicks(accounting.TotalUserTime + accounting.TotalKernelTime),
                    peakMemory);
            }

            private static bool TryGetBasicAccounting(SafeFileHandle job, out BasicAccountingInformation information) =>
                QueryInformationJobObject(
                    job,
                    JobObjectBasicAccountingInformation,
                    out information,
                    (uint) Marshal.SizeOf<BasicAccountingInformation>(),
                    out _);

            [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
            public static partial SafeFileHandle CreateJobObject(nint jobAttributes, string? name);

            [LibraryImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static partial bool AssignProcessToJobObject(
                SafeFileHandle job,
                SafeProcessHandle process);

            [LibraryImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static partial bool TerminateJobObject(SafeFileHandle job, uint exitCode);

            [LibraryImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static partial bool SetInformationJobObject(
                SafeFileHandle job,
                int informationClass,
                in ExtendedLimitInformation information,
                uint informationLength);

            [LibraryImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static partial bool QueryInformationJobObject(
                SafeFileHandle job,
                int informationClass,
                out BasicAccountingInformation information,
                uint informationLength,
                out uint returnLength);

            [LibraryImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static partial bool QueryInformationJobObject(
                SafeFileHandle job,
                int informationClass,
                out ExtendedLimitInformation information,
                uint informationLength,
                out uint returnLength);

            [StructLayout(LayoutKind.Sequential)]
            private struct BasicLimitInformation
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public nuint MinimumWorkingSetSize;
                public nuint MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public nuint Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IoCounters
            {
                public ulong ReadOperationCount;
                public ulong WriteOperationCount;
                public ulong OtherOperationCount;
                public ulong ReadTransferCount;
                public ulong WriteTransferCount;
                public ulong OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct ExtendedLimitInformation
            {
                public BasicLimitInformation BasicLimitInformation;
                public IoCounters IoInfo;
                public nuint ProcessMemoryLimit;
                public nuint JobMemoryLimit;
                public nuint PeakProcessMemoryUsed;
                public nuint PeakJobMemoryUsed;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct BasicAccountingInformation
            {
                public long TotalUserTime;
                public long TotalKernelTime;
                public long ThisPeriodTotalUserTime;
                public long ThisPeriodTotalKernelTime;
                public uint TotalPageFaultCount;
                public uint TotalProcesses;
                public uint ActiveProcesses;
                public uint TotalTerminatedProcesses;
            }
        }
    }

    private void LogCommandCompletion(
        CommandLineToolOptions options,
        CommandExecutionOptions executionOptions,
        string input,
        int? exitCode,
        TimeSpan runTime,
        string standardOutput,
        string standardError,
        BoundedCommandOutputBuffer? completeStandardOutputBuffer,
        BoundedCommandOutputBuffer? completeStandardErrorBuffer,
        DeferredCommandOutputLogger? deferredOutputLogger,
        string workingDirectory,
        long standardOutputTruncatedCharacters,
        long standardErrorTruncatedCharacters)
    {
        if (standardOutputTruncatedCharacters > 0 || standardErrorTruncatedCharacters > 0)
        {
            _commandLogger.LogOutputTruncation(options, executionOptions, standardOutputTruncatedCharacters, standardErrorTruncatedCharacters,
                executionOptions.MaxCapturedOutputLength);
        }

        var deferredOutput = deferredOutputLogger?.Complete();
        var hasStreamedOutput = deferredOutput?.HasStreamedOutput == true;
        _commandLogger.LogCommandCompletion(
            options,
            executionOptions,
            input,
            exitCode,
            runTime,
            hasStreamedOutput
                ? string.Empty
                : deferredOutput?.PendingStandardOutput
                  ?? completeStandardOutputBuffer?.ToString()
                  ?? standardOutput,
            hasStreamedOutput
                ? string.Empty
                : completeStandardErrorBuffer?.ToString() ?? standardError,
            workingDirectory);
    }
}
