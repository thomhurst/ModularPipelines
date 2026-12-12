using ModularPipelines.Models;
using ModularPipelines.Modules;

namespace ModularPipelines.Distributed;

internal sealed class DistributedAssignmentExecutionScope(
    IModule? assignedModule = null,
    Func<IModuleResult, Task>? publishFailure = null)
{
    private static readonly AsyncLocal<DistributedAssignmentExecutionScope?> Current = new();

    public static bool IsActive => Current.Value is not null;

    private IModule? AssignedModule { get; } = assignedModule;

    private Func<IModuleResult, Task>? PublishFailure { get; } = publishFailure;

    public bool FailureObserved { get; private set; }

    public static IDisposable Enter() => new DistributedAssignmentExecutionScope().Activate();

    public static bool Owns(IModule module) => ReferenceEquals(Current.Value?.AssignedModule, module);

    public static async Task PublishFailureAsync(IModule module, IModuleResult result)
    {
        var scope = Current.Value;
        if (scope is { FailureObserved: false }
            && ReferenceEquals(scope.AssignedModule, module)
            && result.Status != ModuleStatus.Canceled
            && PipelineSummary.IsFailure(result))
        {
            scope.FailureObserved = true;
            if (scope.PublishFailure is { } publish)
            {
                await publish(result).ConfigureAwait(false);
            }
        }
    }

    public IDisposable Activate()
    {
        var activation = new Activation(Current.Value);
        Current.Value = this;
        return activation;
    }

    private sealed class Activation(DistributedAssignmentExecutionScope? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            Current.Value = previous;
            _disposed = true;
        }
    }
}
