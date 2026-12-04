using ModularPipelines.Engine;
using ModularPipelines.Modules;

namespace ModularPipelines.Models;

internal record RunnableModule(IModule Module, TimeSpan? ProviderEstimatedDuration)
{
    public TimeSpan EstimatedDuration => ProviderEstimatedDuration ?? FileSystemModuleEstimatedTimeProvider.DefaultEstimate;
}
