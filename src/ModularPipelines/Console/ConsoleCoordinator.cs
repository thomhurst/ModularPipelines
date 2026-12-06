using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using MEL.Spectre;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Helpers;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.Reporting;
using ModularPipelines.Secrets;
using Spectre.Console;

namespace ModularPipelines.Console;

/// <summary>
/// Central implementation that owns all console output.
/// </summary>
/// <remarks>
/// <para>
/// <b>Architecture:</b> This coordinator is the single point of control for all console output.
/// It intercepts Console.Out/Error to catch rogue writes and routes them to appropriate buffers.
/// Spectre.Console is configured to write directly to the real console for progress rendering.
/// </para>
/// <para>
/// <b>Thread Safety:</b> This class is thread-safe. All methods can be called
/// concurrently from multiple threads.
/// </para>
/// <para>
/// <b>IProgressDisplay:</b> Implements IProgressDisplay to integrate with the notification
/// system. The ProgressPrinter forwards notifications here, which are delegated to the active session.
/// </para>
/// </remarks>
[ExcludeFromCodeCoverage]
internal class ConsoleCoordinator : IConsoleCoordinator, IProgressDisplay
{
    private const int DefaultCiConsoleWidth = 160;

    private static readonly Lock InstallationLock = new();
    private static readonly List<ConsoleCoordinator> InstalledCoordinators = [];

    private readonly IBuildSystemFormatterProvider _formatterProvider;
    private readonly IResultsPrinter _resultsPrinter;
    private readonly ISecretObfuscator _secretObfuscator;
    private readonly ISecretProvider _secretProvider;
    private readonly IOptions<PipelineOptions> _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger? _outputExcerptLogger;
    private readonly IBuildSystemDetector _buildSystemDetector;
    private readonly IServiceProvider _serviceProvider;
    private readonly Lock _phaseLock = new();
    private readonly ConcurrentDictionary<Type, ModuleOutputBuffer> _moduleBuffers = new();
    private readonly ModuleOutputBuffer _unattributedBuffer;
    private readonly ConcurrentQueue<string> _deferredExceptions = new();
    private readonly IOutputCoordinator _outputCoordinator;
    private readonly ISpectreConsoleLoggerControl _loggerControl;
    private readonly INonSpectreLoggerFactory _nonSpectreLoggerFactory;
    private readonly IAnsiConsole _ansiConsole;
    private TextWriter? _originalConsoleOut;
    private TextWriter? _originalConsoleError;
    private IAnsiConsole? _originalAnsiConsole;
    private bool _originalHostInteractive;
    private bool? _aliasedHostInteractive;
    private IAnsiConsole? _installedAnsiConsole;
    private TextWriter? _installedConsoleOut;
    private TextWriter? _installedConsoleError;
    private CoordinatedTextWriter? _coordinatedOut;
    private CoordinatedTextWriter? _coordinatedError;
    private volatile bool _isProgressActive;
    private bool _isInstalled;
    private IProgressSession? _activeSession;
    private ILogger? _outputLogger;

    public ConsoleCoordinator(
        IBuildSystemFormatterProvider formatterProvider,
        IResultsPrinter resultsPrinter,
        ISecretObfuscator secretObfuscator,
        ISecretProvider secretProvider,
        IOptions<PipelineOptions> options,
        ILoggerFactory loggerFactory,
        IBuildSystemDetector buildSystemDetector,
        IServiceProvider serviceProvider,
        IOutputCoordinator outputCoordinator,
        ISpectreConsoleLoggerControl loggerControl,
        INonSpectreLoggerFactory nonSpectreLoggerFactory,
        IAnsiConsole ansiConsole)
    {
        _formatterProvider = formatterProvider;
        _resultsPrinter = resultsPrinter;
        _secretObfuscator = secretObfuscator;
        _secretProvider = secretProvider;
        _options = options;
        _loggerFactory = loggerFactory;
        _outputExcerptLogger = _options.Value.RunReport.IncludeModuleOutput
            ? _loggerFactory.CreateLogger<ModuleOutputExcerptBuffer>()
            : null;
        _buildSystemDetector = buildSystemDetector;
        _serviceProvider = serviceProvider;
        _outputCoordinator = outputCoordinator;
        _loggerControl = loggerControl;
        _nonSpectreLoggerFactory = nonSpectreLoggerFactory;
        _ansiConsole = ansiConsole;
        _unattributedBuffer = new ModuleOutputBuffer(
            "Pipeline",
            typeof(void),
            _options.Value.Console.ModuleOutputFlushThreshold,
            RequestThresholdFlush,
            isSpectreEnabled: logLevel => _loggerControl.WouldRender(
                OutputLoggerCategories.Pipeline,
                logLevel),
            // Unattributed logs do not represent pipeline completion status.
            showSuccessMarker: false,
            renderableSecretObfuscator: _secretObfuscator,
            renderableSecretProvider: _secretProvider,
            renderableConsole: _ansiConsole);
    }

    /// <inheritdoc />
    public void Install()
    {
        lock (_phaseLock)
        {
            if (_isInstalled)
            {
                throw new InvalidOperationException("ConsoleCoordinator is already installed.");
            }

            // Logger providers may wait for a worker that constructs pipeline options.
            var outputLogger = _loggerFactory.CreateLogger(OutputLoggerCategories.Pipeline);

            lock (InstallationLock)
            {
                // Save original streams before any modifications
                var originalOut = System.Console.Out;
                var originalError = System.Console.Error;
                var originalAnsi = AnsiConsole.Console;
                bool? previousHostInteractive = null;

                try
                {
                    // Every installation uses the host streams, never another coordinator's
                    // interceptors. Each live owner keeps the same restoration snapshot.
                    var first = InstalledCoordinators.FirstOrDefault();
                    _originalConsoleOut = first?._originalConsoleOut ?? originalOut;
                    _originalConsoleError = first?._originalConsoleError ?? originalError;
                    _originalAnsiConsole = first?._originalAnsiConsole ?? originalAnsi;
                    _originalHostInteractive = first?._originalHostInteractive
                        ?? _originalAnsiConsole.Profile.Capabilities.Interactive;

                    // Configure Spectre.Console to use the REAL console directly
                    // This bypasses our interception for progress rendering
                    var configuredAnsiConsole = UsesGlobalAnsiConsole
                        ? AnsiConsole.Create(
                            CreateAnsiConsoleSettings(_originalConsoleOut, _buildSystemDetector.IsKnownBuildAgent))
                        : _ansiConsole;
                    var capabilities = configuredAnsiConsole.Profile.Capabilities;
                    var showProgress = _options.Value.Console.ShowProgress;
                    if (ReferenceEquals(configuredAnsiConsole, _originalAnsiConsole))
                    {
                        previousHostInteractive = capabilities.Interactive;
                        _aliasedHostInteractive = showProgress;
                    }

                    capabilities.Interactive = showProgress;
                    if (UsesGlobalAnsiConsole)
                    {
                        AnsiConsole.Console = configuredAnsiConsole;
                        _installedAnsiConsole = configuredAnsiConsole;
                    }

                    // Configure console width for CI environments
                    // Spectre.Console defaults to 80 characters when it can't detect terminal width,
                    // which is common in CI environments where output is redirected
                    ConfigureConsoleWidth();

                    // Install our intercepting writers
                    // Buffer module output while the coordinated output phase is active. Flush paths
                    // write to the captured real console, so unrelated module output remains buffered.
                    _coordinatedOut = new CoordinatedTextWriter(
                        this,
                        _originalConsoleOut,
                        () => _isProgressActive,
                        _secretObfuscator,
                        _secretProvider);

                    _coordinatedError = new CoordinatedTextWriter(
                        this,
                        _originalConsoleError,
                        () => _isProgressActive,
                        _secretObfuscator,
                        _secretProvider,
                        isError: true);

                    _installedConsoleOut = _coordinatedOut.CreateSynchronizedWriter();
                    _installedConsoleError = _coordinatedError.CreateSynchronizedWriter();
                    System.Console.SetOut(_installedConsoleOut);
                    System.Console.SetError(_installedConsoleError);

                    _outputLogger = outputLogger;
                    InstalledCoordinators.Add(this);
                    _isInstalled = true;
                }
                catch
                {
                    // Restore original streams on failure
                    System.Console.SetOut(originalOut);
                    System.Console.SetError(originalError);
                    if (UsesGlobalAnsiConsole)
                    {
                        AnsiConsole.Console = originalAnsi;
                    }

                    if (previousHostInteractive is { } interactive)
                    {
                        _originalAnsiConsole!.Profile.Capabilities.Interactive = interactive;
                    }

                    _originalConsoleOut = null;
                    _originalConsoleError = null;
                    _originalAnsiConsole = null;
                    _aliasedHostInteractive = null;
                    _installedAnsiConsole = null;
                    _installedConsoleOut = null;
                    _installedConsoleError = null;
                    _coordinatedOut = null;
                    _coordinatedError = null;

                    throw;
                }
            }
        }
    }

    /// <inheritdoc />
    public void Uninstall()
    {
        lock (_phaseLock)
        {
            if (!_isInstalled)
            {
                return;
            }

            try
            {
                // Flush outside the installation lock: output may call user loggers.
                List<Exception> exceptions = [];
                CoordinatedTextWriter?[] writers = [_coordinatedOut, _coordinatedError];
                foreach (var writer in writers)
                {
                    try
                    {
                        writer?.Flush();
                    }
                    catch (Exception exception)
                    {
                        exceptions.Add(exception);
                    }
                }

                if (exceptions.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
                }

                if (exceptions.Count > 1)
                {
                    throw new AggregateException("Console flush failed.", exceptions);
                }
            }
            finally
            {
                lock (InstallationLock)
                {
                    InstalledCoordinators.Remove(this);
                    var current = InstalledCoordinators.LastOrDefault();
                    System.Console.SetOut(current?._installedConsoleOut ?? _originalConsoleOut!);
                    System.Console.SetError(current?._installedConsoleError ?? _originalConsoleError!);

                    if (UsesGlobalAnsiConsole)
                    {
                        AnsiConsole.Console = InstalledCoordinators
                            .LastOrDefault(coordinator => coordinator.UsesGlobalAnsiConsole)
                            ?._installedAnsiConsole ?? _originalAnsiConsole!;
                    }

                    if (_aliasedHostInteractive.HasValue)
                    {
                        var currentAlias = InstalledCoordinators.LastOrDefault(coordinator => coordinator._aliasedHostInteractive.HasValue);
                        _originalAnsiConsole!.Profile.Capabilities.Interactive =
                            currentAlias?._aliasedHostInteractive ?? _originalHostInteractive;
                        _aliasedHostInteractive = null;
                    }

                    _originalConsoleOut = null;
                    _originalConsoleError = null;
                    _originalAnsiConsole = null;
                    _installedAnsiConsole = null;
                    _installedConsoleOut = null;
                    _installedConsoleError = null;
                    _coordinatedOut = null;
                    _coordinatedError = null;
                    _isInstalled = false;
                }
            }
        }
    }

    /// <inheritdoc />
    public void EnableOutputBuffering()
    {
        lock (_phaseLock)
        {
            if (_isProgressActive)
            {
                return; // Already enabled
            }

            _isProgressActive = true;

            // CRITICAL: Set OutputCoordinator's progress state inside the lock
            // to prevent race conditions where a module completes between
            // _isProgressActive = true and OutputCoordinator being notified
            _outputCoordinator.SetProgressActive(true);
        }
    }

    /// <inheritdoc />
    public async Task<IProgressSession> BeginProgressAsync(
        OrganizedModules modules,
        CancellationToken cancellationToken)
    {
        if (!_options.Value.Console.ShowProgress)
        {
            // Return a no-op session if progress is disabled
            // Explicitly ensure deferred output is disabled for consistency
            _outputCoordinator.SetProgressActive(false);
            _activeSession = new NoOpProgressSession();
            return _activeSession;
        }

        ProgressSession session;

        lock (_phaseLock)
        {
            // Check if a session is already active (not just buffering enabled)
            if (_activeSession != null)
            {
                throw new InvalidOperationException("Progress session is already active.");
            }

            // Enable buffering if not already enabled via EnableOutputBuffering()
            if (!_isProgressActive)
            {
                _isProgressActive = true;
                _outputCoordinator.SetProgressActive(true);
            }

            session = new ProgressSession(
                this,
                modules,
                _options,
                _loggerFactory,
                _ansiConsole,
                cancellationToken);

            // Wire up the progress controller for output coordination
            _outputCoordinator.SetProgressController(session);

            _activeSession = session;
        }

        // Start the progress display
        await session.StartAsync().ConfigureAwait(false);

        return session;
    }

    /// <inheritdoc />
    public IModuleOutputBuffer GetModuleBuffer(Type moduleType)
    {
        return _moduleBuffers.GetOrAdd(
            moduleType,
            t => new ModuleOutputBuffer(
                t.Name,
                t,
                _options.Value.Console.ModuleOutputFlushThreshold,
                RequestThresholdFlush,
                isSpectreEnabled: logLevel => _loggerControl.WouldRender(
                    OutputLoggerCategories.ForModule(t),
                    logLevel),
                showFailureHeaderWithoutOutput: !_options.Value.Console.PrintResults,
                outputExcerptMaximumBytes: _options.Value.RunReport.IncludeModuleOutput
                    ? _options.Value.RunReport.MaxOutputBytesPerModule
                    : 0,
                outputExcerptSecretObfuscator: _secretObfuscator,
                outputExcerptSecretProvider: _secretProvider,
                outputExcerptLogger: _outputExcerptLogger,
                renderableSecretObfuscator: _secretObfuscator,
                renderableSecretProvider: _secretProvider,
                renderableConsole: _ansiConsole));
    }

    /// <inheritdoc />
    public ModuleOutputExcerpt? GetModuleOutputExcerpt(Type moduleType) =>
        _moduleBuffers.TryGetValue(moduleType, out var buffer)
            ? buffer.GetOutputExcerpt()
            : null;

    /// <inheritdoc />
    public IModuleOutputBuffer GetUnattributedBuffer() => _unattributedBuffer;

    /// <inheritdoc />
    public Task<IReadOnlyList<IModuleOutputBuffer>> FlushPendingWritesAsync()
    {
        return FlushPendingWritesAsync(OutputFlushKind.Complete);
    }

    /// <inheritdoc />
    public async Task FlushInProgressModuleOutputAsync(CancellationToken cancellationToken = default)
    {
        var newlyPopulatedBuffers = await FlushPendingWritesAsync(OutputFlushKind.Incremental).ConfigureAwait(false);

        foreach (var buffer in newlyPopulatedBuffers.Where(buffer => buffer.IsComplete))
        {
            await FlushBufferSafelyAsync(buffer, OutputFlushKind.Complete, cancellationToken)
                .ConfigureAwait(false);
        }

        var buffers = _moduleBuffers.Values
            .Where(buffer => !buffer.IsComplete && buffer.HasOutput)
            .Cast<IModuleOutputBuffer>()
            .ToArray();

        foreach (var buffer in buffers)
        {
            await FlushBufferSafelyAsync(buffer, OutputFlushKind.Incremental, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_unattributedBuffer.HasOutput)
        {
            await FlushBufferSafelyAsync(
                    _unattributedBuffer,
                    OutputFlushKind.Incremental,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task FlushUnattributedOutputAsync()
    {
        if (_originalConsoleOut == null)
        {
            return;
        }

        var formatter = _formatterProvider.GetFormatter();

        if (_unattributedBuffer.HasOutput)
        {
            var unattributedLogger = _outputLogger
                                     ?? _loggerFactory.CreateLogger(OutputLoggerCategories.Pipeline);
            await _unattributedBuffer
                .FlushToAsync(
                    _originalConsoleOut,
                    formatter,
                    unattributedLogger,
                    _loggerControl,
                    OutputFlushKind.Complete,
                    fallbackLoggers: _nonSpectreLoggerFactory.CreateLoggers(
                        OutputLoggerCategories.Pipeline))
                .ConfigureAwait(false);

            if (_unattributedBuffer.HasStructuredDeliveryRetries)
            {
                await _unattributedBuffer
                    .FlushToAsync(
                        _originalConsoleOut,
                        formatter,
                        unattributedLogger,
                        _loggerControl,
                        OutputFlushKind.Complete,
                        fallbackLoggers: _nonSpectreLoggerFactory.CreateLoggers(
                            OutputLoggerCategories.Pipeline))
                    .ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public void WriteResults(PipelineSummary summary)
    {
        // Results printer uses AnsiConsole which we've configured
        // to write directly to the real console
        _resultsPrinter.PrintResults(summary);
    }

    /// <inheritdoc />
    public void AddDeferredException(string message)
    {
        _deferredExceptions.Enqueue(message);
    }

    /// <inheritdoc />
    public void WriteExceptions()
    {
        if (_deferredExceptions.IsEmpty)
        {
            return;
        }

        var messages = new List<string>();
        while (_deferredExceptions.TryDequeue(out var message))
        {
            messages.Add(message);
        }

        if (messages.Count == 0)
        {
            return;
        }

        // Write using AnsiConsole (goes to real console)
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold yellow]\u26a0[/] [bold red]Deferred Exceptions[/]");
        AnsiConsole.WriteLine();

        foreach (var message in messages)
        {
            AnsiConsole.WriteLine(message);
        }

        AnsiConsole.WriteLine();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_isInstalled)
            {
                await FlushUnattributedOutputAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Uninstall();
        }
    }

    #region IProgressDisplay Implementation

    /// <summary>
    /// Runs the progress session started by <see cref="ModularPipelines.Engine.Executors.PipelineOutputCoordinator"/>,
    /// which installs console interception before invoking the progress display.
    /// </summary>
    async Task IProgressDisplay.RunAsync(OrganizedModules organizedModules, CancellationToken cancellationToken)
    {
        var session = await BeginProgressAsync(organizedModules, cancellationToken).ConfigureAwait(false);
        await using var sessionLifetime = session.ConfigureAwait(false);

        if (session is NoOpProgressSession)
        {
            // There is no display to keep alive when progress is disabled.
            return;
        }

        // Wait for cancellation - the session runs until disposed
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected - progress ends when canceled
        }
    }

    /// <inheritdoc />
    void IProgressDisplay.OnModuleStarted(ModuleState moduleState, TimeSpan estimatedDuration)
    {
        _activeSession?.OnModuleStarted(moduleState, estimatedDuration);
    }

    /// <inheritdoc />
    void IProgressDisplay.OnModuleCompleted(ModuleState moduleState, bool isSuccessful)
    {
        _activeSession?.OnModuleCompleted(moduleState, isSuccessful);
    }

    /// <inheritdoc />
    void IProgressDisplay.OnModuleSkipped(ModuleState moduleState)
    {
        _activeSession?.OnModuleSkipped(moduleState);
    }

    /// <inheritdoc />
    void IProgressDisplay.OnSubModuleCreated(IModule parentModule, SubModuleBase subModule, TimeSpan estimatedDuration)
    {
        _activeSession?.OnSubModuleCreated(parentModule, subModule, estimatedDuration);
    }

    /// <inheritdoc />
    void IProgressDisplay.OnSubModuleCompleted(SubModuleBase subModule, bool isSuccessful)
    {
        _activeSession?.OnSubModuleCompleted(subModule, isSuccessful);
    }

    #endregion

    /// <summary>
    /// Ends the progress phase. Called by ProgressSession.DisposeAsync().
    /// </summary>
    internal void EndProgressPhase()
    {
        lock (_phaseLock)
        {
            _outputCoordinator.SetProgressController(NoOpProgressController.Instance);
            _outputCoordinator.SetProgressActive(false);
            _isProgressActive = false;
            _activeSession = null;
        }
    }

    internal static AnsiConsoleSettings CreateAnsiConsoleSettings(TextWriter output, bool isKnownBuildAgent)
    {
        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(CoordinatedTextWriter.UnwrapSynchronizedWriter(output)),
        };

        if (isKnownBuildAgent)
        {
            settings.Ansi = AnsiSupport.Yes;
            settings.ColorSystem = ColorSystemSupport.Standard;
            settings.Interactive = InteractionSupport.No;
        }

        return settings;
    }

    internal static TextWriter GetOriginalOutput()
    {
        lock (InstallationLock)
        {
            return InstalledCoordinators.FirstOrDefault()?._originalConsoleOut ?? System.Console.Out;
        }
    }

    internal static bool IsHostConsoleInteractive()
    {
        lock (InstallationLock)
        {
            // An installed coordinator can change even the original console when it uses that instance.
            return InstalledCoordinators.FirstOrDefault()?._originalHostInteractive
                ?? AnsiConsole.Profile.Capabilities.Interactive;
        }
    }

    private bool UsesGlobalAnsiConsole => ReferenceEquals(_ansiConsole, DelegatingAnsiConsole.Instance);

    private async Task<IReadOnlyList<IModuleOutputBuffer>> FlushPendingWritesAsync(OutputFlushKind flushKind)
    {
        var populatedBeforeFlush = _moduleBuffers.Values
            .Where(buffer => buffer.HasOutput)
            .ToHashSet();

        CoordinatedTextWriter? output;
        CoordinatedTextWriter? error;
        lock (_phaseLock)
        {
            output = _coordinatedOut;
            error = _coordinatedError;
        }

        if (output is not null)
        {
            await FlushWriterAsync(output, flushKind).ConfigureAwait(false);
        }

        if (error is not null && !ReferenceEquals(error, output))
        {
            await FlushWriterAsync(error, flushKind).ConfigureAwait(false);
        }

        return [
            .. _moduleBuffers.Values
            // A canceled completion attempt can leave existing output (or only a
            // final failure header) pending. Teardown must retry it with a fresh token.
            .Where(buffer => flushKind is OutputFlushKind.Complete
                ? buffer.NeedsCompletionFlush
                : buffer.HasOutput && !populatedBeforeFlush.Contains(buffer))
            .Cast<IModuleOutputBuffer>()
        ];
    }

    private async Task FlushBufferSafelyAsync(
        IModuleOutputBuffer buffer,
        OutputFlushKind flushKind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (flushKind is OutputFlushKind.Complete)
            {
                await _outputCoordinator
                    .OnModuleCompletedAsync(buffer, buffer.ModuleType, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await _outputCoordinator
                    .EnqueueAndFlushAsync(buffer, flushKind, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ReportFlushFailure(buffer, exception);
        }
    }

    private void RequestThresholdFlush(IModuleOutputBuffer buffer)
    {
        // EnqueueAndFlushAsync registers pending work before its first await, so teardown sees this flush.
        _ = FlushThresholdAsync(buffer);
    }

    private async Task FlushThresholdAsync(IModuleOutputBuffer buffer)
    {
        try
        {
            await _outputCoordinator
                .EnqueueAndFlushAsync(buffer, OutputFlushKind.Incremental)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ReportFlushFailure(buffer, exception);
        }
    }

    private void ReportFlushFailure(IModuleOutputBuffer buffer, Exception exception)
    {
        try
        {
            var logger = _outputLogger ?? _loggerFactory.CreateLogger<ConsoleCoordinator>();
            logger.LogWarning(
                exception,
                "Failed to flush output for {ModuleType}",
                buffer.ModuleType);
        }
        catch
        {
            // The output provider itself may be the failing sink. Preserve a fallback
            // diagnostic without preventing unrelated buffers from being flushed.
            _deferredExceptions.Enqueue(
                $"Failed to flush output for {buffer.ModuleType}: {exception}");
        }
    }

    private static Task FlushWriterAsync(CoordinatedTextWriter writer, OutputFlushKind flushKind)
    {
        return flushKind is OutputFlushKind.Complete
            ? writer.FlushAsync()
            : writer.FlushAvailableAsync();
    }

    private void ConfigureConsoleWidth()
    {
        var configuredWidth = _options.Value.Console.Width;

        if (configuredWidth.HasValue)
        {
            // User explicitly configured a width
            _ansiConsole.Profile.Width = configuredWidth.Value;
        }
        else if (_buildSystemDetector.IsKnownBuildAgent)
        {
            // Running in a known CI environment - use expanded width
            // CI environments typically don't have a TTY, causing Spectre.Console to default to 80 chars
            _ansiConsole.Profile.Width = DefaultCiConsoleWidth;
        }

        // Otherwise, leave Spectre.Console's auto-detected width (works well for local terminals)
    }
}
