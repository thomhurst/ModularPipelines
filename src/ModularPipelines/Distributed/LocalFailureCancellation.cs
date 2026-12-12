namespace ModularPipelines.Distributed;

internal sealed class LocalFailureCancellation(CancellationTokenSource ordinaryWork, CancellationToken workerToken)
{
    private readonly TaskCompletionSource _publication = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ModuleLease? _failedLease;

    public Task CancelAsync(ModuleLease lease) =>
        Interlocked.CompareExchange(ref _failedLease, lease, null) is null
            ? ordinaryWork.CancelAsync()
            : Task.CompletedTask;

    public void CompletePublication(ModuleLease lease)
    {
        if (ReferenceEquals(Volatile.Read(ref _failedLease), lease))
        {
            _publication.TrySetResult();
        }
    }

    public async Task WaitForPublicationAsync(CancellationToken leaseLostToken)
    {
        if (Volatile.Read(ref _failedLease) is not null)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(workerToken, leaseLostToken);
            try
            {
                await _publication.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
            {
                // Shutdown and lease revocation must be able to end the wait.
            }
        }
    }
}
