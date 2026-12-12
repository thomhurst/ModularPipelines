using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using ModularPipelines.Distributed.SignalR.Hub;

namespace ModularPipelines.Distributed.SignalR.Coordination;

/// <summary>
/// Worker-side <see cref="IDistributedWorkerCoordinator"/> backed by a SignalR <see cref="HubConnection"/>.
/// </summary>
/// <remarks>
/// Every operation is a worker-to-master invocation, so nothing the master sends can be missed while
/// the worker is disconnected. The one exception is the master's completion notice, which the worker
/// records and acknowledges; the master pushes it again when a worker registers after completing and
/// waits for acknowledgements before it stops, so a normal shutdown is never mistaken for a lost
/// master. After an automatic reconnect the worker registers again under the
/// same session, reconciles its lease tokens, and retries interrupted invocations. Heartbeats renew
/// only leases it still holds. When the connection closes for good, <see cref="DequeueModuleAsync"/> returns
/// <see langword="null"/> so the worker stops, other operations fail, and
/// <see cref="GetMasterStateAsync"/> reports the master as lost unless it had signalled completion.
/// </remarks>
internal sealed class SignalRWorkerCoordinator : IDistributedWorkerCoordinator, IEarlyFailurePublisher, IAsyncDisposable
{
    private readonly HubConnection _connection;
    private readonly ILogger<SignalRWorkerCoordinator> _logger;
    private readonly IDisposable _masterCompletedSubscription;
    private readonly ConcurrentDictionary<string, ModuleLease> _leases = new(StringComparer.Ordinal);
    private readonly SignalRReconnectDeadline? _reconnectDeadline;
    private CancellationToken _registrationToken;

    private readonly Lock _stateLock = new();
    private TaskCompletionSource<bool> _ready = CreateReadySignal(completed: true);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WorkerRegistration? _registration;
    private long _generation;
    private bool _masterCompleted;
    private bool _connectionClosed;

    public SignalRWorkerCoordinator(HubConnection connection, ILogger<SignalRWorkerCoordinator> logger,
        TimeSpan? reconnectTimeout = null)
    {
        _connection = connection;
        _logger = logger;
        if (reconnectTimeout is { } timeout)
        {
            _reconnectDeadline = new SignalRReconnectDeadline(timeout, StopAfterReconnectDeadlineAsync, logger);
        }

        _connection.Reconnecting += OnReconnectingAsync;
        _connection.Reconnected += OnReconnectedAsync;
        _connection.Closed += OnClosedAsync;
        _masterCompletedSubscription = _connection.On(HubMethodNames.MasterCompleted, OnMasterCompletedAsync);
        RegisterAgainAsync = registration => RegisterOnConnectionAsync(registration, _registrationToken);
    }

    /// <summary>
    /// Gets or sets how long a transport failure waits for the connection-change callback that
    /// usually follows it.
    /// </summary>
    internal TimeSpan ConnectionChangeGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets how the worker registers again after an automatic reconnect.
    /// </summary>
    internal Func<WorkerRegistration, Task> RegisterAgainAsync { get; set; }

    public async Task RegisterWorkerAsync(WorkerRegistration registration, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _registration, registration);
        await InvokeAsync(token => RegisterOnConnectionAsync(registration, token), cancellationToken).ConfigureAwait(false);
    }

    public async Task<ModuleLease?> DequeueModuleAsync(
        WorkerId workerId,
        IReadOnlySet<Capability> workerCapabilities,
        CancellationToken cancellationToken)
    {
        var claimId = Guid.NewGuid();
        try
        {
            var lease = await InvokeAsync(
                    token => _connection.InvokeAsync<ModuleLease?>(HubMethodNames.DequeueModule, claimId, token),
                    cancellationToken)
                .ConfigureAwait(false);
            if (lease is null)
            {
                // The master signalled completion, so closing the connection afterwards is expected.
                Volatile.Write(ref _masterCompleted, true);
            }

            if (lease is not null)
            {
                _leases[lease.LeaseId] = lease;
            }

            return lease;
        }
        catch (MasterConnectionClosedException)
        {
            // The master is gone; there is no more work this worker can claim.
            _logger.LogWarning("Connection to the master closed; the worker stops claiming work");
            return null;
        }
    }

    public async Task PublishResultAsync(SerializedModuleResult result, ModuleLease? lease, CancellationToken cancellationToken)
    {
        await InvokeAsync(
                token => _connection.InvokeAsync(HubMethodNames.PublishResult, result, lease, token),
                cancellationToken)
            .ConfigureAwait(false);
        if (lease is not null)
        {
            _leases.TryRemove(lease.LeaseId, out _);
        }
    }

    public Task PublishFailureBeforeCleanupAsync(SerializedModuleResult result, ModuleLease lease, CancellationToken cancellationToken) =>
        InvokeAsync(
            token => _connection.InvokeAsync(HubMethodNames.PublishFailureBeforeCleanup, result, lease, token),
            cancellationToken);

    public Task<SerializedModuleResult> WaitForResultAsync(ModuleId moduleId, CancellationToken cancellationToken) =>
        InvokeAsync(
            token => _connection.InvokeAsync<SerializedModuleResult>(HubMethodNames.WaitForResult, moduleId, token),
            cancellationToken);

    public Task SendHeartbeatAsync(WorkerStatus status, CancellationToken cancellationToken) =>
        InvokeAsync(
            token => _connection.InvokeAsync(HubMethodNames.Heartbeat, status, token),
            cancellationToken);

    public Task<IReadOnlyList<string>> ReconcileHeartbeatAsync(
        WorkerStatus status,
        IReadOnlyList<ModuleLease> leases,
        CancellationToken cancellationToken)
    {
        // The worker's snapshot also drops executions canceled locally without a publication.
        var activeIds = leases.Select(static lease => lease.LeaseId).ToHashSet(StringComparer.Ordinal);
        foreach (var leaseId in _leases.Keys)
        {
            if (!activeIds.Contains(leaseId))
            {
                _leases.TryRemove(leaseId, out _);
            }
        }

        foreach (var lease in leases)
        {
            _leases[lease.LeaseId] = lease;
        }

        return InvokeAsync<IReadOnlyList<string>>(
            token => ReconcileOnConnectionAsync(status, leases, token), cancellationToken);
    }

    private async Task<IReadOnlyList<string>> ReconcileOnConnectionAsync(
        WorkerStatus status, IReadOnlyList<ModuleLease> leases, CancellationToken cancellationToken)
    {
        var lost = await _connection.InvokeAsync<string[]>(HubMethodNames.ReconcileHeartbeat, status, leases, cancellationToken)
            .ConfigureAwait(false);
        foreach (var leaseId in lost)
        {
            _leases.TryRemove(leaseId, out _);
        }

        return lost;
    }

    public Task<DistributedCancellationReason> WaitForCancellationAsync(CancellationToken cancellationToken) =>
        InvokeAsync(
            token => _connection.InvokeAsync<DistributedCancellationReason>(HubMethodNames.WaitForCancellation, token),
            cancellationToken);

    public Task<DistributedMasterState> GetMasterStateAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _masterCompleted))
        {
            return Task.FromResult(DistributedMasterState.Completed);
        }

        return Task.FromResult(Volatile.Read(ref _connectionClosed) ? DistributedMasterState.Lost : DistributedMasterState.Running);
    }

    public async ValueTask DisposeAsync()
    {
        _reconnectDeadline?.Dispose();
        _connection.Reconnecting -= OnReconnectingAsync;
        _connection.Reconnected -= OnReconnectedAsync;
        _connection.Closed -= OnClosedAsync;
        _masterCompletedSubscription.Dispose();
        await _connection.DisposeAsync().ConfigureAwait(false);
        lock (_stateLock)
        {
            _ready.TrySetResult(false);
            SignalConnectionChanged();
        }
    }

    private async Task RegisterOnConnectionAsync(WorkerRegistration registration, CancellationToken cancellationToken)
    {
        var accepted = await _connection.InvokeAsync<bool>(HubMethodNames.RegisterWorker, registration, cancellationToken)
            .ConfigureAwait(false);
        if (!accepted)
        {
            Volatile.Write(ref _registration, null);
            Volatile.Write(ref _masterCompleted, true);
            throw new DistributedRunCompletedException();
        }
    }

    private async Task InvokeAsync(Func<CancellationToken, Task> invoke, CancellationToken cancellationToken) =>
        await InvokeAsync(
                async token =>
                {
                    await invoke(token).ConfigureAwait(false);
                    return true;
                },
                cancellationToken)
            .ConfigureAwait(false);

    internal async Task<T> InvokeAsync<T>(Func<CancellationToken, Task<T>> invoke, CancellationToken cancellationToken)
    {
        while (true)
        {
            var generation = await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await invoke(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (HubException or DistributedRunCompletedException) && !cancellationToken.IsCancellationRequested)
            {
                if (!await ConnectionChangesAsync(generation, exception, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }

                // The connection dropped mid-invocation; wait for re-registration and retry.
                _logger.LogDebug(exception, "Master invocation interrupted by a reconnect; retrying");
            }
        }
    }

    private async Task<long> WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        Task<bool> ready;
        long generation;
        lock (_stateLock)
        {
            ready = _ready.Task;
            generation = _generation;
        }

        if (!await ready.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new MasterConnectionClosedException();
        }

        return generation;
    }

    /// <summary>
    /// Decides whether a failed invocation was caused by the connection changing.
    /// </summary>
    /// <remarks>
    /// The transport can fail a pending invocation before <see cref="HubConnection"/> raises
    /// <see cref="HubConnection.Closed"/> or <see cref="HubConnection.Reconnecting"/>, so a transport
    /// failure seen while the connection still looks unchanged waits briefly for one of those callbacks.
    /// Any other failure cannot be explained by a connection change that has not happened yet, so it
    /// surfaces immediately.
    /// </remarks>
    private async Task<bool> ConnectionChangesAsync(long generation, Exception exception, CancellationToken cancellationToken)
    {
        lock (_stateLock)
        {
            if (!_ready.Task.IsCompleted)
            {
                return true;
            }
        }

        return await ConnectionChangesSinceAsync(generation, exception, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Decides whether a failure was caused by the connection changing after <paramref name="generation"/>,
    /// waiting briefly for the callback that follows a transport failure.
    /// </summary>
    private async Task<bool> ConnectionChangesSinceAsync(long generation, Exception exception, CancellationToken cancellationToken)
    {
        Task changed;
        lock (_stateLock)
        {
            if (generation != _generation || _connection.State != HubConnectionState.Connected)
            {
                return true;
            }

            if (!IsTransportFailure(exception))
            {
                return false;
            }

            changed = _changed.Task;
        }

        try
        {
            await changed.WaitAsync(ConnectionChangeGracePeriod, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Determines whether an invocation failure can come from the underlying connection failing.
    /// </summary>
    /// <remarks>
    /// <see cref="HubConnection"/> fails pending invocations with the transport error that closed the
    /// connection, or cancels them when it closed without one.
    /// </remarks>
    private static bool IsTransportFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException
                or IOException
                or WebSocketException
                or SocketException
                or HttpRequestException
                or ObjectDisposedException
                or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    private void SignalConnectionChanged()
    {
        _generation++;
        _changed.TrySetResult();
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal Task OnReconnectingAsync(Exception? exception)
    {
        lock (_stateLock)
        {
            SignalConnectionChanged();
            if (_ready.Task.IsCompleted)
            {
                _ready = CreateReadySignal(completed: false);
            }
        }

        _reconnectDeadline?.Start();
        _logger.LogWarning(exception, "Lost the connection to the master; reconnecting");
        return Task.CompletedTask;
    }

    internal async Task OnReconnectedAsync(string? connectionId)
    {
        long generation;
        lock (_stateLock)
        {
            generation = _generation;
        }

        var recoveryToken = _reconnectDeadline?.Start() ?? CancellationToken.None;
        _registrationToken = recoveryToken;
        var registration = Volatile.Read(ref _registration);
        var registered = true;
        if (registration is not null)
        {
            try
            {
                await RestoreRegistrationAsync(registration, recoveryToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (await ConnectionChangedDuringRegistrationAsync(generation, exception, recoveryToken).ConfigureAwait(false))
                {
                    // The connection dropped again while registering. The next Reconnected or Closed
                    // callback settles readiness; stopping here would abandon the remaining reconnect attempts.
                    _logger.LogWarning(
                        exception,
                        "Connection to the master dropped again while worker {WorkerId} registered again",
                        registration.WorkerId);
                    return;
                }

                registered = false;
                _logger.LogError(exception, "Worker {WorkerId} could not register again after reconnecting", registration.WorkerId);
            }
        }

        lock (_stateLock)
        {
            if (generation != _generation)
            {
                // A newer drop or closure owns readiness and the existing recovery deadline.
                return;
            }

            registered = registered && (_reconnectDeadline?.TryComplete() ?? true);
            if (!registered)
            {
                // Closed callbacks can run after StopAsync returns. Publish terminal state first.
                Volatile.Write(ref _connectionClosed, true);
            }

            SignalConnectionChanged();
            _ready.TrySetResult(registered);
        }

        if (!registered)
        {
            await _connection.StopAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> ConnectionChangedDuringRegistrationAsync(
        long generation, Exception exception, CancellationToken recoveryToken)
    {
        if (recoveryToken.IsCancellationRequested
            || exception is HubException or DistributedRunCompletedException)
        {
            return false;
        }

        try
        {
            return await ConnectionChangesSinceAsync(generation, exception, recoveryToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (recoveryToken.IsCancellationRequested)
        {
            // The recovery deadline expired while waiting for the transport callback.
            return false;
        }
    }

    private async Task RestoreRegistrationAsync(WorkerRegistration registration, CancellationToken recoveryToken)
    {
        // Same registration, same session: the master treats it as a reconnect.
        await RegisterAgainAsync(registration).WaitAsync(recoveryToken).ConfigureAwait(false);
        var leases = _leases.Values.ToArray();
        if (leases.Length > 0)
        {
            await ReconcileOnConnectionAsync(new WorkerStatus
            {
                WorkerId = registration.WorkerId,
                RunId = registration.RunId,
                InFlightModules = [.. leases.Select(static lease => lease.Assignment.ModuleId).Distinct()],
            }, leases, recoveryToken).ConfigureAwait(false);
        }
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Reconnected to the master; worker {WorkerId} registered again", registration.WorkerId);
        }
    }

    private async Task StopAfterReconnectDeadlineAsync()
    {
        Volatile.Write(ref _connectionClosed, true);
        lock (_stateLock)
        {
            SignalConnectionChanged();
            _ready.TrySetResult(false);
        }

        _logger.LogWarning("Worker reconnect deadline expired before its leases could expire");
        await _connection.StopAsync().ConfigureAwait(false);
    }

    internal async Task OnMasterCompletedAsync()
    {
        Volatile.Write(ref _masterCompleted, true);
        _logger.LogDebug("The distributed master signalled completion");
        try
        {
            // Sending does not wait for a reply, so it cannot deadlock the connection's receive loop.
            await _connection.SendAsync(HubMethodNames.AcknowledgeCompletion).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The master stops its server after a bounded wait, and completion is already recorded.
            _logger.LogDebug(exception, "Could not acknowledge the distributed master's completion");
        }
    }

    private Task OnClosedAsync(Exception? exception)
    {
        Volatile.Write(ref _connectionClosed, true);
        lock (_stateLock)
        {
            SignalConnectionChanged();
            if (_ready.Task.IsCompleted)
            {
                _ready = CreateReadySignal(completed: false);
            }

            _ready.TrySetResult(false);
        }

        return Task.CompletedTask;
    }

    private static TaskCompletionSource<bool> CreateReadySignal(bool completed)
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed)
        {
            signal.SetResult(true);
        }

        return signal;
    }

    internal sealed class MasterConnectionClosedException()
        : InvalidOperationException("The connection to the distributed master is closed.");
}
