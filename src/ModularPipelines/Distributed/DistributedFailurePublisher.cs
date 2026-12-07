namespace ModularPipelines.Distributed;

internal static class DistributedFailurePublisher
{
    private static readonly TimeSpan PublicationTimeout = TimeSpan.FromSeconds(30);

    public static async Task PublishBeforeCleanupAsync(
        IEarlyFailurePublisher publisher,
        SerializedModuleResult result,
        ModuleLease lease)
    {
        using var publicationCts = new CancellationTokenSource(PublicationTimeout);
        await publisher.PublishFailureBeforeCleanupAsync(result, lease, publicationCts.Token)
            .WaitAsync(publicationCts.Token)
            .ConfigureAwait(false);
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
