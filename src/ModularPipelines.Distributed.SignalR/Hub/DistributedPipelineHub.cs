using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace ModularPipelines.Distributed.SignalR.Hub;

/// <summary>
/// SignalR hub through which workers register, claim leases, publish results and observe
/// cancellation. The master process hosts this hub; workers connect as clients.
/// </summary>
/// <remarks>
/// Connections are authenticated by the access token middleware before they reach the hub. Every
/// method except <see cref="RegisterWorker"/> and <see cref="AcknowledgeCompletion"/> requires the connection to hold the current
/// registration for its worker, and results and heartbeats must come from that worker.
/// </remarks>
internal sealed class DistributedPipelineHub(
    SignalRMasterState masterState,
    ILogger<DistributedPipelineHub> logger) : Microsoft.AspNetCore.SignalR.Hub
{
    public async Task<bool> RegisterWorker(WorkerRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!string.Equals(registration.RunId, masterState.RunId, StringComparison.Ordinal))
        {
            throw new HubException(
                $"Worker {registration.WorkerId} belongs to run '{registration.RunId}', not to this master's run.");
        }

        try
        {
            await masterState.Coordinator.RegisterWorkerAsync(registration, Context.ConnectionAborted)
                .ConfigureAwait(false);
        }
        catch (DistributedRunCompletedException)
        {
            // Return a typed outcome rather than relying on SignalR's serialized exception text.
            return false;
        }
        catch (InvalidOperationException exception)
        {
            throw new HubException(exception.Message);
        }

        masterState.Sessions[Context.ConnectionId] = registration;
        if (masterState.IsCompleted)
        {
            // A worker that was disconnected when the master completed still needs to learn it.
            await Clients.Caller.SendAsync(HubMethodNames.MasterCompleted, Context.ConnectionAborted)
                .ConfigureAwait(false);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Worker {WorkerId} registered with capabilities: {Capabilities}",
                registration.WorkerId,
                string.Join(", ", registration.Capabilities));
        }
        return true;
    }

    public Task Heartbeat(WorkerStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var registration = GetRegistration();
        if (status.WorkerId != registration.WorkerId
            || !string.Equals(status.RunId, masterState.RunId, StringComparison.Ordinal))
        {
            throw new HubException("Heartbeat rejected because it does not belong to this connection's worker and run.");
        }

        return masterState.Coordinator.SendHeartbeatAsync(status, Context.ConnectionAborted);
    }

    public Task<IReadOnlyList<string>> ReconcileHeartbeat(WorkerStatus status, IReadOnlyList<ModuleLease> leases)
    {
        var registration = GetRegistration();
        if (status.WorkerId != registration.WorkerId
            || !string.Equals(status.RunId, masterState.RunId, StringComparison.Ordinal)
            || leases.Any(lease => lease.WorkerId != registration.WorkerId))
        {
            throw new HubException("Heartbeat rejected because it does not belong to this connection's worker and run.");
        }

        return masterState.Coordinator.ReconcileHeartbeatAsync(status, leases, Context.ConnectionAborted);
    }

    public Task<ModuleLease?> DequeueModule(Guid claimId)
    {
        var registration = GetRegistration();
        return masterState.Coordinator.DequeueModuleAsync(
            registration.WorkerId,
            registration.Capabilities.ToHashSet(),
            claimId,
            Context.ConnectionAborted);
    }

    public Task PublishResult(SerializedModuleResult result, ModuleLease? lease) =>
        PublishResultAsync(result, lease, retainLease: false);

    public Task PublishFailureBeforeCleanup(SerializedModuleResult result, ModuleLease lease) =>
        PublishResultAsync(result, lease, retainLease: true);

    private Task PublishResultAsync(SerializedModuleResult result, ModuleLease? lease, bool retainLease)
    {
        ArgumentNullException.ThrowIfNull(result);
        var registration = GetRegistration();
        if (lease is null
            || result.WorkerId != registration.WorkerId
            || lease.WorkerId != registration.WorkerId
            || lease.Assignment.ModuleId != result.ModuleId)
        {
            throw new HubException("Result rejected because it was not produced under this connection's worker lease.");
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("Received result for {Module} from worker {WorkerId}", result.ModuleId, result.WorkerId);
        }

        return retainLease
            ? masterState.Coordinator.PublishFailureBeforeCleanupAsync(result, lease, Context.ConnectionAborted)
            : masterState.Coordinator.PublishResultAsync(result, lease, Context.ConnectionAborted);
    }

    public Task<SerializedModuleResult> WaitForResult(ModuleId moduleId)
    {
        GetRegistration();
        return masterState.Coordinator.WaitForResultAsync(moduleId, Context.ConnectionAborted);
    }

    public Task<DistributedCancellationReason> WaitForCancellation()
    {
        GetRegistration();
        return masterState.Coordinator.WaitForCancellationAsync(Context.ConnectionAborted);
    }

    /// <summary>
    /// Records that this connection's worker learned the master completed, so the master can stop
    /// its server without the worker mistaking the closed connection for a lost master.
    /// </summary>
    public void AcknowledgeCompletion() =>
        masterState.CompletionAcknowledgements[Context.ConnectionId] = true;

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        // Leases outlive the connection: a worker that reconnects renews them with its heartbeats,
        // and the master requeues them once they expire.
        if (masterState.Sessions.TryRemove(Context.ConnectionId, out var registration))
        {
            logger.LogWarning("Worker {WorkerId} disconnected", registration.WorkerId);
        }

        masterState.CompletionAcknowledgements.TryRemove(Context.ConnectionId, out _);

        await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
    }

    private WorkerRegistration GetRegistration()
    {
        if (!masterState.Sessions.TryGetValue(Context.ConnectionId, out var registration)
            || !masterState.Coordinator.IsRegistered(registration.WorkerId, registration.RegisteredAt))
        {
            throw new HubException("This connection is not a registered worker of this run.");
        }

        return registration;
    }
}
