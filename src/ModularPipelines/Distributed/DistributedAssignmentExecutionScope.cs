using ModularPipelines.Models;

namespace ModularPipelines.Distributed;

internal sealed class DistributedAssignmentExecutionScope(Func<IModuleResult, Task>? publishFailure = null)
{
    private static readonly AsyncLocal<DistributedAssignmentExecutionScope?> Current = new();

    private readonly Func<IModuleResult, Task>? _publishFailure = publishFailure;

    public static bool IsActive => Current.Value is not null;

    public bool FailureObserved { get; private set; }

    public static IDisposable Enter() => new DistributedAssignmentExecutionScope().Activate();

    public static async Task PublishFailureAsync(IModuleResult result)
    {
        var scope = Current.Value;
        if (scope is { FailureObserved: false }
            && result.Status != ModuleStatus.Canceled
            && PipelineSummary.IsFailure(result))
        {
            scope.FailureObserved = true;
            if (scope._publishFailure is { } publish)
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
