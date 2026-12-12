using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ModularPipelines.Distributed.Artifacts;
using ModularPipelines.Distributed.Serialization;
using ModularPipelines.Engine;
using ModularPipelines.Models;

namespace ModularPipelines.Distributed.Master;

internal class DistributedResultCollector(
    IDistributedMasterCoordinator coordinator,
    ModuleResultSerializer serializer,
    ICommandExecutionCounter? commandExecutionCounter = null,
    IOptions<DistributedOptions>? distributedOptions = null,
    DistributedTelemetryTracker? telemetryTracker = null,
    AcceptedArtifactRegistry? acceptedArtifacts = null)
{
    private readonly IDistributedMasterCoordinator _coordinator = coordinator;
    private readonly ModuleResultSerializer _serializer = serializer;
    private readonly ICommandExecutionCounter? _commandExecutionCounter = commandExecutionCounter;
    private readonly IOptions<DistributedOptions>? _distributedOptions = distributedOptions;
    private readonly DistributedTelemetryTracker? _telemetryTracker = telemetryTracker;
    private readonly ConcurrentDictionary<ModuleId, (Type ModuleType, int CommandCount)> _pendingFailureReports = new();

    public async Task<(IModuleResult? Result, bool FailureCleanupPending)> WaitForResultAsync(
        ModuleId moduleId, CancellationToken cancellationToken)
    {
        var serialized = await _coordinator.WaitForResultAsync(moduleId, cancellationToken)
            .ConfigureAwait(false);
        var receivedAt = DateTimeOffset.UtcNow;
        acceptedArtifacts?.Record(serialized);
        var result = _serializer.Deserialize(serialized);
        if (result is ModuleResult { ModuleType: { } moduleType })
        {
            RecordReportingData(moduleType, serialized, receivedAt, serialized.CommandCount);
            if (serialized.FailureCleanupPending)
            {
                _pendingFailureReports[moduleId] = (moduleType, serialized.CommandCount);
            }
        }

        return (result, serialized.FailureCleanupPending);
    }

    public async Task RefreshFailureReportsAsync(CancellationToken cancellationToken)
    {
        foreach (var moduleId in _pendingFailureReports.Keys)
        {
            if (!_pendingFailureReports.TryRemove(moduleId, out var earlyReport))
            {
                continue;
            }

            var result = await _coordinator.WaitForResultAsync(moduleId, cancellationToken).ConfigureAwait(false);
            if (!result.FailureCleanupPending)
            {
                RecordReportingData(earlyReport.ModuleType, result, DateTimeOffset.UtcNow, result.CommandCount - earlyReport.CommandCount);
            }
        }
    }

    private void RecordReportingData(Type moduleType, SerializedModuleResult result, DateTimeOffset receivedAt, int commands)
    {
        _telemetryTracker?.RecordResult(result, receivedAt);
        if (result.WorkerId != _distributedOptions?.Value.LocalWorkerId)
        {
            _commandExecutionCounter?.AddRemote(moduleType, result.WorkerId, commands);
        }
    }
}
