using ModularPipelines.Context;
using ModularPipelines.DotNet.Options;
using ModularPipelines.FileSystem;
using ModularPipelines.Models;

namespace ModularPipelines.Build.Helpers;

public static class NugetUploadHelper
{
    public static async Task<CommandResult[]> UploadPackagesAsync(
        IModuleContext context,
        IEnumerable<FilePath> packagePaths,
        string source,
        string? apiKey,
        CancellationToken cancellationToken,
        Action<DotNetNuGetPushOptions>? configurePush = null)
    {
        DotNetNuGetPushOptions CreatePushOptions(string path)
        {
            var options = new DotNetNuGetPushOptions([path])
            {
                Source = source,
                ApiKey = apiKey,
                SkipDuplicate = true,
            };
            configurePush?.Invoke(options);
            return options;
        }

        var results = new List<CommandResult>();
        foreach (var nugetFile in packagePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = CreatePushOptions(nugetFile.Path);
            var symbolsPath = Path.ChangeExtension(nugetFile.Path, ".snupkg");
            var pushSymbols = options.NoSymbols != true
                && Uri.TryCreate(options.Source, UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http"
                && File.Exists(symbolsPath);

            if (pushSymbols)
            {
                // A duplicate primary skips NuGet's automatic symbol upload.
                options.NoSymbols = true;
            }

            results.Add(await context.Tools.DotNet.NuGet.PushAsync(options, cancellationToken: cancellationToken).ConfigureAwait(false));
            if (pushSymbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var symbols = CreatePushOptions(symbolsPath);
                results.Add(await context.Tools.DotNet.NuGet.PushAsync(symbols, cancellationToken: cancellationToken).ConfigureAwait(false));
            }
        }

        return results.ToArray();
    }
}
