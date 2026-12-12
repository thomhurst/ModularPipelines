namespace ModularPipelines.Distributed;

internal static class DistributedFailurePublisher
{
    private static readonly TimeSpan PublicationTimeout = TimeSpan.FromSeconds(30);

    public static async ValueTask<IEarlyFailurePublisher?> GetEarlyPublisherAsync(
        IDistributedWorkerCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var backend = coordinator is IDeferredDistributedBackend deferred
            ? await deferred.GetBackendAsync(cancellationToken).ConfigureAwait(false)
            : coordinator;
        return backend as IEarlyFailurePublisher;
    }

    public static async Task<bool> TryPublishBeforeCleanupAsync(
        IDistributedWorkerCoordinator coordinator,
        SerializedModuleResult result,
        ModuleLease lease)
    {
        using var publicationCts = new CancellationTokenSource(PublicationTimeout);
        var publisher = await GetEarlyPublisherAsync(coordinator, publicationCts.Token).ConfigureAwait(false);
        if (publisher is null)
        {
            return false;
        }

        await publisher.PublishFailureBeforeCleanupAsync(result, lease, publicationCts.Token)
            .WaitAsync(publicationCts.Token)
            .ConfigureAwait(false);
        return true;
    }

    public static async Task PublishAsync(
        IDistributedWorkerCoordinator coordinator,
        SerializedModuleResult result,
        ModuleLease? lease)
    {
        // Claimed work needs a terminal result even when the worker is already canceled.
        // Bound cleanup independently, including coordinators that ignore cancellation.
        using var publicationCts = new CancellationTokenSource(PublicationTimeout);
        await coordinator.PublishResultAsync(result, lease, publicationCts.Token)
            .WaitAsync(publicationCts.Token)
            .ConfigureAwait(false);
    }
}
