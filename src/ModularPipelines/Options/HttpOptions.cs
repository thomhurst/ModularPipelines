namespace ModularPipelines.Options;

/// <summary>
/// Options for making HTTP requests.
/// </summary>
/// <param name="HttpRequestMessage">The HTTP request message to be sent.</param>
public record HttpOptions(HttpRequestMessage HttpRequestMessage)
{
    /// <summary>
    /// Gets an optional HttpClient for handling the request.
    /// </summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>
    /// Gets a value indicating whether to throw an exception if the response has a non-success HTTP status code.
    /// Defaults to true. Set to false to inspect failure responses explicitly.
    /// </summary>
    public bool ThrowOnNonSuccessStatusCode { get; init; } = true;

    /// <summary>
    /// Gets logging options controlling what parts of requests and responses are logged.
    /// This controls the verbosity of the logging, including headers, body content, and truncation limits.
    /// Use <see cref="HttpLoggingOptions.Silent"/> to disable all logging, <see cref="HttpLoggingOptions.Minimal"/> for URL/status only,
    /// <see cref="HttpLoggingOptions.Headers"/> for headers without body, or <see cref="HttpLoggingOptions.Diagnostic"/> for complete logging.
    /// </summary>
    public HttpLoggingOptions? Logging { get; init; }

    internal HttpLoggingOptions? FallbackLogging { get; init; }

    internal bool ApplyTimeoutToResponseBody { get; init; } = true;

    /// <summary>
    /// Gets or sets the maximum time allowed for the HTTP request to complete.
    /// </summary>
    /// <remarks>
    /// <para>When set, the request will be canceled if it exceeds this duration.</para>
    /// <para>If the request does not complete within the timeout, a <see cref="System.OperationCanceledException"/> or
    /// <see cref="System.Threading.Tasks.TaskCanceledException"/> will be thrown.</para>
    /// <para>Finite values range from zero to 4,294,967,294 milliseconds. Use
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> to disable this deadline.</para>
    /// <para>A null value uses the pipeline HTTP timeout when configured. The framework's default
    /// client falls back to 100 seconds. A caller-supplied client's own timeout is its fallback
    /// and can impose a shorter limit on the wait for response headers.</para>
    /// </remarks>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Implicitly converts an <see cref="HttpRequestMessage"/> to <see cref="HttpOptions"/>.
    /// </summary>
    /// <param name="requestMessage">The HTTP request message.</param>
    public static implicit operator HttpOptions(HttpRequestMessage requestMessage) => new(requestMessage);

    /// <summary>
    /// Implicitly converts a <see cref="Uri"/> to <see cref="HttpOptions"/> with a GET request.
    /// </summary>
    /// <param name="uri">The URI for the request.</param>
    public static implicit operator HttpOptions(Uri uri) => new HttpRequestMessage(HttpMethod.Get, uri);

    /// <summary>
    /// Implicitly converts a string URI to <see cref="HttpOptions"/> with a GET request.
    /// </summary>
    /// <param name="uri">The URI string for the request.</param>
    public static implicit operator HttpOptions(string uri) => new Uri(uri, UriKind.RelativeOrAbsolute);
}
