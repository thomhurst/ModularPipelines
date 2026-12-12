namespace ModularPipelines.Distributed;

/// <summary>
/// Announces a failure while leaving its lease active until normal result publication after cleanup.
/// </summary>
internal interface IEarlyFailurePublisher
{
    Task PublishFailureBeforeCleanupAsync(
        SerializedModuleResult result,
        ModuleLease lease,
        CancellationToken cancellationToken);
}
