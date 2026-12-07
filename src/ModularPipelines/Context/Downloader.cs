using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Context;
using ModularPipelines.FileSystem;
using ModularPipelines.Helpers;
using ModularPipelines.Http;
using ModularPipelines.Logging;
using ModularPipelines.Options;
using ModularPipelines.Validation;

namespace ModularPipelines.Context;

internal class Downloader(
    IModuleLoggerAccessor moduleLoggerAccessor,
    IHttpContext http,
    IFileSystemProvider fileSystemProvider,
    PipelineWorkingDirectory workingDirectory,
    IOptions<PipelineOptions> pipelineOptions) : IDownloaderContext
{
    private readonly IModuleLoggerAccessor _moduleLoggerAccessor = moduleLoggerAccessor;
    private readonly IHttpContext _http = http;
    private readonly IFileSystemProvider _fileSystemProvider = fileSystemProvider;
    private readonly PipelineWorkingDirectory _workingDirectory = workingDirectory;
    private readonly IOptions<PipelineOptions> _pipelineOptions = pipelineOptions;

    public async Task<string> DownloadStringAsync(DownloadOptions options,
        CancellationToken cancellationToken = default)
    {
        using var response = await DownloadResponseAsync(options, cancellationToken).ConfigureAwait(false);

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<FilePath> DownloadFileAsync(DownloadFileOptions options, CancellationToken cancellationToken = default)
    {
        using var response = await DownloadResponseAsync(options, cancellationToken).ConfigureAwait(false);

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var filePathToSave = GetSaveLocation(options, response);

            if (!options.Overwrite && _fileSystemProvider.FileExists(filePathToSave))
            {
                throw new IOException($"{filePathToSave} already exists and overwrite is false");
            }

            var destinationDirectory = Path.GetDirectoryName(filePathToSave);
            var temporaryPath = Path.Combine(
                destinationDirectory ?? string.Empty,
                _fileSystemProvider.GetRandomFileName());
            try
            {
                var newFile = _fileSystemProvider.Create(temporaryPath);
                await using (newFile.ConfigureAwait(false))
                {
                    await stream.CopyToAsync(newFile, cancellationToken).ConfigureAwait(false);
                }

                _fileSystemProvider.MoveFile(temporaryPath, filePathToSave, options.Overwrite);
            }
            finally
            {
                if (_fileSystemProvider.FileExists(temporaryPath))
                {
                    _fileSystemProvider.DeleteFile(temporaryPath);
                }
            }

            var logger = _moduleLoggerAccessor.Logger;
            var loggingOptions = GetEffectiveLoggingOptions(options);
            if (loggingOptions.ShowRequest && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Downloaded {Uri} to {SaveLocation}", HttpUriRedactor.Redact(options.DownloadUri, loggingOptions), filePathToSave);
            }

            return new FilePath(filePathToSave, _fileSystemProvider);
        }
    }

    public async Task<HttpResponseMessage> DownloadResponseAsync(DownloadOptions options, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, options.DownloadUri);

        options.RequestConfigurator?.Invoke(request);

        cancellationToken.ThrowIfCancellationRequested();
        TimeoutValidation.ThrowIfExceedsMaximum(options.Timeout, $"{nameof(DownloadOptions)}.{nameof(DownloadOptions.Timeout)}");

        var response = await _http.SendAsync(new HttpOptions(request)
        {
            Logging = options.Logging,
            FallbackLogging = HttpLoggingOptions.Minimal,
            HttpClient = options.HttpClient,
            Timeout = options.Timeout,
            ApplyTimeoutToResponseBody = options.Timeout.HasValue,
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            return await response.EnsureSuccessStatusCodeWithContentAsync(GetEffectiveLoggingOptions(options), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private HttpLoggingOptions GetEffectiveLoggingOptions(DownloadOptions options)
    {
        return options.Logging
               ?? _pipelineOptions.Value.Http.Logging
               ?? HttpLoggingOptions.Minimal;
    }

    /// <summary>
    /// Determines the file path where the downloaded content should be saved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The save location is determined using the following logic:
    /// </para>
    /// <list type="number">
    /// <item><description>If SavePath is null/empty, generates a temp file path with a GUID name and an extension from the response filename or URI.</description></item>
    /// <item><description>If SavePath ends with a directory separator (e.g., "/" or "\"), treats it as a directory and generates a filename.</description></item>
    /// <item><description>If SavePath has a file extension, treats it as a complete file path.</description></item>
    /// <item><description>Otherwise, treats SavePath as a directory and generates a filename within it.</description></item>
    /// </list>
    /// <para>
    /// <strong>Note:</strong> The extension heuristic (step 3) may not be reliable for directory names
    /// containing dots (e.g., "my.folder"). To ensure a path is treated as a directory, append a
    /// directory separator character to the path.
    /// </para>
    /// </remarks>
    /// <param name="options">The download options containing the save path.</param>
    /// <param name="response">The response containing the final URI and optional filename.</param>
    /// <returns>The determined file path for saving the download.</returns>
    private string GetSaveLocation(DownloadFileOptions options, HttpResponseMessage response)
    {
        if (string.IsNullOrWhiteSpace(options.SavePath))
        {
            return _fileSystemProvider.Combine(_fileSystemProvider.GetTempPath(), Guid.NewGuid() + GetExtension(options, response));
        }

        var savePath = _workingDirectory.ResolvePath(options.SavePath);

        // Check if the path explicitly ends with a directory separator
        // This is a reliable indicator that the user intends this to be a directory
        if (PathHelpers.EndsWithDirectorySeparator(options.SavePath))
        {
            _fileSystemProvider.CreateDirectory(savePath);
            return _fileSystemProvider.Combine(savePath, Guid.NewGuid() + GetExtension(options, response));
        }

        // Use extension heuristic as a fallback
        // Note: This can be unreliable for directory names containing dots (e.g., "my.folder")
        if (Path.HasExtension(savePath))
        {
            _fileSystemProvider.CreateDirectory(new FileInfo(savePath).Directory!.FullName);
            return savePath;
        }

        _fileSystemProvider.CreateDirectory(savePath);
        return _fileSystemProvider.Combine(savePath, Guid.NewGuid() + GetExtension(options, response));
    }

    private static string GetExtension(DownloadFileOptions options, HttpResponseMessage response)
    {
        // Use only the extension: a server-provided filename must not control the destination path.
        var disposition = response.Content.Headers.ContentDisposition;
        string?[] candidates =
        [
            disposition?.FileNameStar?.Trim('"'),
            disposition?.FileName?.Trim('"'),
            GetUriPath(response.RequestMessage?.RequestUri),
            GetUriPath(options.DownloadUri),
        ];

        foreach (var candidate in candidates)
        {
            if (candidate is not null && GetExtension(candidate) is { Length: > 0 } extension)
            {
                return extension;
            }
        }

        return string.Empty;
    }

    private static string? GetUriPath(Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        if (uri.IsAbsoluteUri)
        {
            return uri.AbsolutePath;
        }

        var path = uri.OriginalString;
        var pathEnd = path.IndexOfAny(['?', '#']);
        return pathEnd < 0 ? path : path[..pathEnd];
    }

    private static string GetExtension(string path)
    {
        var extension = Uri.UnescapeDataString(Path.GetExtension(path));
        if (string.IsNullOrEmpty(extension))
        {
            return string.Empty;
        }

        var invalidFileNameCharacters = Path.GetInvalidFileNameChars();
        return string.Concat(extension.Where(character =>
                !char.IsControl(character)
                && !invalidFileNameCharacters.Contains(character)))
            .TrimEnd(' ', '.');
    }
}
