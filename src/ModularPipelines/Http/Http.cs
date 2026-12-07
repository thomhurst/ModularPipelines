using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines.Context;
using ModularPipelines.Logging;
using ModularPipelines.Options;
using ModularPipelines.Validation;

namespace ModularPipelines.Http;

internal class Http : IHttpContext
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(100);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IModuleLoggerAccessor _moduleLoggerAccessor;
    private readonly IHttpLogger _httpLogger;
    private readonly IOptions<PipelineOptions> _pipelineOptions;
    private readonly TimeProvider _timeProvider;

    public Http(
        IHttpClientFactory httpClientFactory,
        IModuleLoggerAccessor moduleLoggerAccessor,
        IHttpLogger httpLogger,
        IOptions<PipelineOptions> pipelineOptions)
        : this(httpClientFactory, moduleLoggerAccessor, httpLogger, pipelineOptions, TimeProvider.System)
    {
    }

    internal Http(
        IHttpClientFactory httpClientFactory,
        IModuleLoggerAccessor moduleLoggerAccessor,
        IHttpLogger httpLogger,
        IOptions<PipelineOptions> pipelineOptions,
        TimeProvider timeProvider)
    {
        _httpClientFactory = httpClientFactory;
        _moduleLoggerAccessor = moduleLoggerAccessor;
        _httpLogger = httpLogger;
        _pipelineOptions = pipelineOptions;
        _timeProvider = timeProvider;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpOptions httpOptions, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TimeoutValidation.ThrowIfExceedsMaximum(httpOptions.Timeout, $"{nameof(HttpOptions)}.{nameof(HttpOptions.Timeout)}");

        var httpClient = httpOptions.HttpClient
                         ?? _httpClientFactory.CreateClient(HttpClientNames.Default);

        var effectiveTimeout = httpOptions.Timeout
                               ?? _pipelineOptions.Value.Http.Timeout
                               ?? GetFiniteTimeout(httpClient)
                               ?? (httpOptions.HttpClient is null ? DefaultTimeout : null);

        // Create timeout token if timeout is specified
        var timeoutCts = effectiveTimeout.HasValue
            ? new CancellationTokenSource(effectiveTimeout.Value, _timeProvider)
            : null;

        // Keep caller cancellation alive through streamed body consumption even when no
        // finite timeout applies.
        var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken)
            : cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;

        var effectiveCancellationToken = linkedCts?.Token ?? cancellationToken;

        try
        {
            HttpResponseMessage WrapResponse(HttpResponseMessage response)
            {
                if (linkedCts is null)
                {
                    return response;
                }

                response.Content = new TimeoutHttpContent(response.Content, timeoutCts, linkedCts);
                timeoutCts = null;
                linkedCts = null;
                return response;
            }

            return await SendAndWrapLogging(
                    httpClient,
                    httpOptions,
                    WrapResponse,
                    httpOptions.ApplyTimeoutToResponseBody ? null : timeoutCts,
                    effectiveCancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendAndWrapLogging(
        HttpClient httpClient,
        HttpOptions httpOptions,
        Func<HttpResponseMessage, HttpResponseMessage> wrapResponse,
        CancellationTokenSource? responseHeadersTimeout,
        CancellationToken cancellationToken)
    {
        var logger = _moduleLoggerAccessor.Logger;
        var loggingOptions = GetEffectiveLoggingOptions(httpOptions);

        await _httpLogger
            .PrintRequest(
                httpOptions.HttpRequestMessage,
                logger,
                loggingOptions,
                cancellationToken,
                httpClient.BaseAddress)
            .ConfigureAwait(false);

        var stopWatch = Stopwatch.StartNew();

        var response = await httpClient.SendAsync(
                httpOptions.HttpRequestMessage,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Downloads have no implicit body deadline. Keep the linked caller token alive,
            // but stop the headers timer before logging or consuming any response content.
            responseHeadersTimeout?.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);

            ShowStatusCode(response.StatusCode, logger, loggingOptions);
            ShowDuration(stopWatch.Elapsed, logger, loggingOptions);

            await _httpLogger
                .PrintResponse(response, logger, loggingOptions, cancellationToken)
                .ConfigureAwait(false);

            response = wrapResponse(response);

            if (!httpOptions.ThrowOnNonSuccessStatusCode)
            {
                return response;
            }

            return await response.EnsureSuccessStatusCodeWithContentAsync(loggingOptions, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private HttpLoggingOptions GetEffectiveLoggingOptions(HttpOptions httpOptions)
    {
        return httpOptions.Logging
               ?? _pipelineOptions.Value.Http.Logging
               ?? httpOptions.FallbackLogging
               ?? HttpLoggingOptions.Default;
    }

    private static TimeSpan? GetFiniteTimeout(HttpClient httpClient)
    {
        return httpClient.Timeout == System.Threading.Timeout.InfiniteTimeSpan
            ? null
            : httpClient.Timeout;
    }

    private void ShowDuration(
        TimeSpan duration,
        ILogger logger,
        HttpLoggingOptions loggingOptions)
    {
        if (loggingOptions.ShowDuration)
        {
            _httpLogger.PrintDuration(duration, logger);
        }
    }

    private void ShowStatusCode(
        HttpStatusCode? httpStatusCode,
        ILogger logger,
        HttpLoggingOptions loggingOptions)
    {
        if (loggingOptions.ShowStatusCode)
        {
            _httpLogger.PrintStatusCode(httpStatusCode, logger);
        }
    }
}
