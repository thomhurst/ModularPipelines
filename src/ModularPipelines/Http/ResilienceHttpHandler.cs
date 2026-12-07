using System.Net;
using Kevlar;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Logging;
using ModularPipelines.Options;

namespace ModularPipelines.Http;

/// <summary>
/// A delegating handler that adds retry resilience to HTTP requests using Kevlar.
/// Handles transient failures, including network errors and responses listed in
/// <see cref="HttpResilienceOptions.RetryableStatusCodes"/>.
/// </summary>
internal class ResilienceHttpHandler : DelegatingHandler
{
    private const int MaximumRetryContentLength = 1024 * 1024;

    private readonly IModuleLoggerAccessor _loggerAccessor;
    private readonly IOptions<PipelineOptions> _pipelineOptions;
    private readonly TimeProvider _timeProvider;

    public ResilienceHttpHandler(
        IModuleLoggerAccessor loggerAccessor,
        IOptions<PipelineOptions> pipelineOptions)
        : this(loggerAccessor, pipelineOptions, TimeProvider.System)
    {
    }

    internal ResilienceHttpHandler(
        IModuleLoggerAccessor loggerAccessor,
        IOptions<PipelineOptions> pipelineOptions,
        TimeProvider timeProvider)
    {
        _loggerAccessor = loggerAccessor;
        _pipelineOptions = pipelineOptions;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var options = _pipelineOptions.Value.Http.Resilience ?? HttpResilienceOptions.Default;

        if (options.MaxRetryAttempts <= 0 || !CanRetry(request))
        {
            return await SendAttemptAsync(request, options.AttemptTimeout, cancellationToken).ConfigureAwait(false);
        }

        // Only byte-backed bodies with small declared lengths reach this point. Never consume upload streams for retries.
        byte[]? contentBytes = null;
        if (request.Content != null)
        {
            // A separate buffer enforces the cap even when the original content is already buffered.
            using var retryContent = new RetryBufferContent(request.Content);
            try
            {
                await retryContent.LoadIntoBufferAsync(MaximumRetryContentLength, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            {
                return await SendAttemptAsync(request, options.AttemptTimeout, cancellationToken).ConfigureAwait(false);
            }

            contentBytes = await retryContent.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        var retryShield = BuildRetryShield(options, cancellationToken);

        return await retryShield.ExecuteAsync(
            async ct =>
            {
                using var attemptRequest = CloneRequest(request, contentBytes);
                var response = await SendAttemptAsync(attemptRequest, options.AttemptTimeout, ct).ConfigureAwait(false);
                if (attemptRequest.Content != null && ReferenceEquals(response.Content, attemptRequest.Content))
                {
                    // The response owns shared content until the response itself is disposed.
                    attemptRequest.Content = null;
                }

                if (ReferenceEquals(response.RequestMessage, attemptRequest))
                {
                    // Do not expose the clone after its disposal; preserve independently supplied requests.
                    response.RequestMessage = request;
                }

                return response;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static bool CanRetry(HttpRequestMessage request)
    {
        var retryEnabled = request.Options.TryGetValue(HttpResilienceOptions.RetryEnabled, out var enabled)
            ? enabled
            : request.Method == HttpMethod.Get || request.Method == HttpMethod.Head ||
              request.Method == HttpMethod.Put || request.Method == HttpMethod.Delete ||
              request.Method == HttpMethod.Options || request.Method == HttpMethod.Trace;

        if (!retryEnabled)
        {
            return false;
        }

        return request.Content == null ||
               (request.Content is ByteArrayContent &&
                request.Content.Headers.ContentLength is >= 0 and <= MaximumRetryContentLength);
    }

    private sealed class RetryBufferContent(HttpContent content) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => content.CopyToAsync(stream, context);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => content.CopyToAsync(stream, context, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = content.Headers.ContentLength.GetValueOrDefault();
            return true;
        }
    }

    private async Task<HttpResponseMessage> SendAttemptAsync(
        HttpRequestMessage request,
        TimeSpan? attemptTimeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (attemptTimeout is null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        using var timeoutCts = new CancellationTokenSource(attemptTimeout.Value, _timeProvider);
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await base.SendAsync(request, attemptCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Use the same timeout shape as HttpClient, without cancelling the overall operation.
            throw new TaskCanceledException("The HTTP attempt timed out.", new TimeoutException("The HTTP attempt timed out.", exception), attemptCts.Token);
        }
    }

    private Shield<HttpResponseMessage> BuildRetryShield(HttpResilienceOptions options, CancellationToken cancellationToken)
    {
        return Shield.For<HttpResponseMessage>()
            .When<HttpRequestException>(_ => !cancellationToken.IsCancellationRequested && options.RetryOnHttpRequestException)
            .Or<TaskCanceledException>(exception =>
                !cancellationToken.IsCancellationRequested &&
                options.RetryOnTimeout &&
                exception.InnerException is TimeoutException)
            .OrResult(response => !cancellationToken.IsCancellationRequested && ShouldRetryStatusCode(response, options))
            .Retry(retryOptions =>
            {
                retryOptions.MaxRetries = options.MaxRetryAttempts;
                retryOptions.Backoff = Backoff.Custom(retryAttempt => CalculateDelay(
                    retryAttempt, options, options.JitterFactor > 0 ? Random.Shared.NextDouble() : 0.5));
                retryOptions.OnRetry = OnRetry;
            });
    }

    private static bool ShouldRetryStatusCode(HttpResponseMessage response, HttpResilienceOptions options)
    {
        return options.RetryableStatusCodes.Contains(response.StatusCode);
    }

    internal static TimeSpan CalculateDelay(int retryAttempt, HttpResilienceOptions options, double jitterSample)
    {
        var baseTicks = options.InitialDelay.Ticks;
        var maxTicks = options.MaxDelay.Ticks;
        if (baseTicks <= 0 || maxTicks <= 0)
        {
            return TimeSpan.Zero;
        }

        if (options.UseExponentialBackoff)
        {
            // Check the cap before doubling the delay to avoid overflowing the tick count.
            var exponent = retryAttempt - 1;
            baseTicks = exponent >= 63 || baseTicks > (maxTicks >> exponent)
                ? maxTicks
                : baseTicks << exponent;
        }

        if (!(options.JitterFactor > 0) || jitterSample == 0.5)
        {
            return TimeSpan.FromTicks(Math.Min(baseTicks, maxTicks));
        }

        var multiplier = 1 + (((jitterSample * 2) - 1) * options.JitterFactor);
        var jitteredTicks = baseTicks * multiplier;
        if (jitteredTicks >= maxTicks)
        {
            // Return the exact cap even when it rounds to 2^63 as a double.
            return options.MaxDelay;
        }

        return TimeSpan.FromTicks((long) Math.Max(0, jitteredTicks));
    }

    private ValueTask OnRetry(RetryEvent<HttpResponseMessage> retryEvent)
    {
        var logger = _loggerAccessor.Logger;
        var outcome = retryEvent.Outcome;

        if (outcome.Exception != null)
        {
            logger.LogWarning("HTTP request failed with {ExceptionType}: {Message}. Retry attempt {RetryAttempt} after {Delay}ms",
                outcome.Exception.GetType().Name,
                outcome.Exception.Message,
                retryEvent.AttemptNumber,
                (int) retryEvent.Delay.TotalMilliseconds);
        }
        else if (outcome.Result != null)
        {
            try
            {
                logger.LogWarning("HTTP request returned {StatusCode}. Retry attempt {RetryAttempt} after {Delay}ms",
                    (int) outcome.Result.StatusCode,
                    retryEvent.AttemptNumber,
                    (int) retryEvent.Delay.TotalMilliseconds);
            }
            finally
            {
                outcome.Result.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Clones an HTTP request message for retry purposes.
    /// This is necessary because HttpRequestMessage can only be sent once.
    /// </summary>
    /// <param name="original">The original request to clone.</param>
    /// <param name="contentBytes">Pre-buffered content bytes, or null if no content.</param>
    private static HttpRequestMessage CloneRequest(HttpRequestMessage original, byte[]? contentBytes)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy,
        };

        // Create fresh content from buffered bytes for each retry attempt
        if (contentBytes != null)
        {
            clone.Content = new ByteArrayContent(contentBytes);
            foreach (var header in original.Content!.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        // Clone headers
        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        // Clone options
        foreach (var option in original.Options)
        {
            clone.Options.TryAdd(option.Key, option.Value);
        }

        return clone;
    }
}
