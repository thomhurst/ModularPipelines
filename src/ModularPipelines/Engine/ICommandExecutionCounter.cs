using ModularPipelines.Helpers.Internal;

namespace ModularPipelines.Engine;

internal interface ICommandExecutionCounter
{
    void RecordResourceUsage(Type? moduleType, TimeSpan? totalProcessorTime, long? peakWorkingSetBytes,
        ProcessTreeResourceUsage treeResourceUsage = default);

    IReadOnlyList<Reporting.CommandResourceUsage> GetResourceUsage();

    IReadOnlyList<Reporting.CommandResourceUsage> GetResourceUsage(Type moduleType);

    int TotalCount { get; }

    int UnattributedCount { get; }

    void Record(Type? moduleType);

    void Add(Type? moduleType, int count);

    void AddRemote(Type moduleType, Distributed.WorkerId workerId, int count);

    int GetCount(Type moduleType);

    IReadOnlyDictionary<Type, int> GetModuleCounts();

    IReadOnlyDictionary<(Distributed.WorkerId WorkerId, Type ModuleType), int> GetRemoteModuleCounts();
}
