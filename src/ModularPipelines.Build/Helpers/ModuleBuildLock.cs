namespace ModularPipelines.Build.Helpers;

/// <summary>
/// Runs one module build at a time in this pipeline process.
/// </summary>
/// <remarks>
/// Distributed workers build the projects their modules need, and those projects share
/// references. Two concurrent MSBuild processes would write the same referenced outputs in
/// one checkout. Each build still uses every core, and a module can run its tests while the
/// next module builds.
/// </remarks>
internal sealed class ModuleBuildLock : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public async Task<T> RunAsync<T>(Func<Task<T>> build, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await build().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Dispose() => _semaphore.Dispose();
}
