namespace ModularPipelines.Options;

/// <summary>
/// Options for downloading content from a URI.
/// </summary>
/// <param name="DownloadUri">The URI to download from.</param>
public record DownloadOptions(Uri DownloadUri)
{
    /// <summary>
    /// Gets the HTTP client to use for the download.
    /// </summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>
    /// Gets an optional total timeout for the download, including response body reads.
    /// </summary>
    /// <remarks>
    /// When null, the pipeline timeout or fallback applies only until response headers arrive;
    /// body reads continue until completion or caller cancellation. Set a finite duration from zero
    /// to 4,294,967,294 milliseconds to limit the entire download, or
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for no total deadline.
    /// The fallback is 100 seconds with the framework's default client, or the supplied client's
    /// own timeout. A supplied client's timeout can still impose a shorter limit on response headers.
    /// </remarks>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets an action to configure the HTTP request before sending.
    /// </summary>
    public Action<HttpRequestMessage>? RequestConfigurator { get; init; }

    /// <summary>
    /// Gets logging options for the download, overriding <see cref="PipelineHttpOptions.Logging"/>.
    /// Defaults to <see cref="HttpLoggingOptions.Minimal"/> when neither is set.
    /// <see cref="HttpLoggingOptions.ShowRequest"/> also controls the download completion log.
    /// </summary>
    public HttpLoggingOptions? Logging { get; init; }
}
