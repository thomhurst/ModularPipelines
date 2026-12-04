using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModularPipelines.Interfaces;
using ModularPipelines.Logging;
using ModularPipelines.Models;
using ModularPipelines.Reporting;

namespace ModularPipelines.Engine;

internal class SafeModuleEstimatedTimeProvider : ISafeModuleEstimatedTimeProvider, IScopeDisposer
{
    private readonly IModuleEstimatedTimeProvider _moduleEstimatedTimeProvider;
    private readonly ILogger _logger;
    private readonly List<IServiceScope> _scopes = new();

    public SafeModuleEstimatedTimeProvider(IModuleEstimatedTimeProvider moduleEstimatedTimeProvider, IServiceProvider serviceProvider)
    {
        _moduleEstimatedTimeProvider = moduleEstimatedTimeProvider;
        var scope = serviceProvider.CreateScope();
        _scopes.Add(scope);
        _logger = scope.ServiceProvider.GetRequiredService<IModuleLoggerAccessor>().Logger;
    }

    public async Task<TimeSpan?> GetAvailableModuleEstimateAsync(Type moduleType, CancellationToken cancellationToken = default)
    {
        try
        {
            var id = ModuleId.FromType(moduleType);
            if (_moduleEstimatedTimeProvider is FileSystemModuleEstimatedTimeProvider fileSystem)
            {
                return await fileSystem.GetStoredModuleTimeAsync(id, cancellationToken).ConfigureAwait(false);
            }

            return await _moduleEstimatedTimeProvider.GetModuleEstimatedTimeAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(e, "Error retrieving module estimated time for {Module}", moduleType.Name);
            return null;
        }
    }

    public async Task SaveModuleTimeAsync(Type moduleType, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        try
        {
            await _moduleEstimatedTimeProvider.SaveModuleTimeAsync(ModuleId.FromType(moduleType), duration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(e, "Error saving module execution time for {Module}", moduleType.Name);
        }
    }

    public async Task<IEnumerable<SubModuleEstimation>> GetSubModuleEstimatedTimesAsync(
        Type moduleType,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
            return await _moduleEstimatedTimeProvider.GetSubModuleEstimatedTimesAsync(ModuleId.FromType(moduleType), cancellationToken).ConfigureAwait(false) ?? new List<SubModuleEstimation>();
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(e, "Error retrieving sub-module estimated time for {Module}", moduleType.Name);
            return new List<SubModuleEstimation>();
        }
    }

    public async Task SaveSubModuleTimeAsync(
        Type moduleType,
        SubModuleEstimation subModuleEstimation,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _moduleEstimatedTimeProvider.SaveSubModuleTimeAsync(ModuleId.FromType(moduleType), subModuleEstimation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(e, "Error saving sub-module execution time for {Module}", moduleType.Name);
        }
    }

    public IEnumerable<IServiceScope> GetScopes()
    {
        return _scopes;
    }
}
