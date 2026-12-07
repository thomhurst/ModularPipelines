using System.Globalization;
using ModularPipelines.Events;

namespace ModularPipelines.Build.Helpers;

// The CI sampler reads this fixed-size record independently of pipeline output.
internal sealed class CoordinatorProgress(string path) : IModuleEventHandler
{
    private readonly object _writeLock = new();
    private int _started;
    private int _ended;

    public Task OnModuleStartAsync(IModuleHookContext context, CancellationToken cancellationToken)
    {
        Record(started: true);
        return Task.CompletedTask;
    }

    public Task OnModuleEndAsync(IModuleHookContext context, IModuleResult result, CancellationToken cancellationToken)
    {
        Record(started: false);
        return Task.CompletedTask;
    }

    private void Record(bool started)
    {
        lock (_writeLock)
        {
            _started += started ? 1 : 0;
            _ended += started ? 0 : 1;

            try
            {
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, string.Create(CultureInfo.InvariantCulture, $"{_started} {_ended}"));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Diagnostics must not affect pipeline execution.
            }
        }
    }
}
