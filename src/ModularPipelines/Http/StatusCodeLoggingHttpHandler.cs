using ModularPipelines.Logging;

namespace ModularPipelines.Http;

internal class StatusCodeLoggingHttpHandler(IModuleLoggerAccessor loggerAccessor, IHttpLogger httpLogger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            var logger = loggerAccessor.Logger;
            httpLogger.PrintStatusCode(e.StatusCode, logger);
            throw;
        }

        try
        {
            var logger = loggerAccessor.Logger;
            httpLogger.PrintStatusCode(response.StatusCode, logger);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
