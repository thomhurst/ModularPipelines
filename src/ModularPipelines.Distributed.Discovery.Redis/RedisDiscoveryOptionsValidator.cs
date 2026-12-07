using Microsoft.Extensions.Options;
using ModularPipelines.Validation;

namespace ModularPipelines.Distributed.Discovery.Redis;

/// <summary>
/// Validates <see cref="RedisDiscoveryOptions"/> at startup.
/// </summary>
internal sealed class RedisDiscoveryOptionsValidator : IValidateOptions<RedisDiscoveryOptions>
{
    public ValidateOptionsResult Validate(string? name, RedisDiscoveryOptions options)
    {
        var failures = new List<string>();
        ValidateConnection(options, failures);

        if (string.IsNullOrWhiteSpace(options.KeyPrefix))
        {
            failures.Add($"{nameof(RedisDiscoveryOptions.KeyPrefix)} cannot be empty.");
        }

        if (options.TimeToLive < TimeSpan.FromSeconds(1))
        {
            failures.Add($"{nameof(RedisDiscoveryOptions.TimeToLive)} must be at least one second.");
        }

        ValidateTimerDuration(options.DiscoveryTimeout, nameof(RedisDiscoveryOptions.DiscoveryTimeout), failures);
        ValidateTimerDuration(options.PollInterval, nameof(RedisDiscoveryOptions.PollInterval), failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal static bool IsSupportedRestEndpoint(Uri endpoint) =>
        endpoint.IsAbsoluteUri
        && string.IsNullOrEmpty(endpoint.Query)
        && string.IsNullOrEmpty(endpoint.Fragment)
        && (endpoint.Scheme == "https" || (endpoint.Scheme == "http" && endpoint.IsLoopback));

    private static void ValidateTimerDuration(TimeSpan duration, string optionName, List<string> failures)
    {
        if (duration <= TimeSpan.Zero)
        {
            failures.Add($"{optionName} must be positive.");
        }
        else if (!TimeoutValidation.IsValid(duration))
        {
            failures.Add($"{optionName} must be no greater than 4,294,967,294 milliseconds.");
        }
    }

    private static void ValidateConnection(RedisDiscoveryOptions options, List<string> failures)
    {
        var usesRest = options.RestUrl is not null;
        if (options.RestUrl is { } restUrl && !IsSupportedRestEndpoint(restUrl))
        {
            failures.Add($"{nameof(RedisDiscoveryOptions.RestUrl)} must be an absolute HTTPS URL, or an HTTP URL on loopback, without a query string or fragment.");
        }

        if (usesRest != !string.IsNullOrWhiteSpace(options.RestToken))
        {
            failures.Add("RestUrl and RestToken must be configured together.");
        }

        if (!usesRest)
        {
            ValidateTcpConnection(options, failures);
        }
    }

    private static void ValidateTcpConnection(RedisDiscoveryOptions options, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(options.ConnectionString) && options.ConfigureConnection is null)
        {
            failures.Add($"{nameof(RedisDiscoveryOptions.ConnectionString)} is required unless ConfigureConnection supplies endpoints or RestUrl and RestToken are configured.");
            return;
        }

        try
        {
            if (options.GetConnectionConfiguration().Endpoints.Count == 0)
            {
                failures.Add("Redis discovery requires at least one TCP endpoint.");
            }
        }
        catch (Exception exception) when (exception is ArgumentException or Respire.RespireConfigurationException)
        {
            // Respire wraps malformed connection strings in RespireConfigurationException.
            failures.Add($"{nameof(RedisDiscoveryOptions.ConnectionString)} is invalid: {exception.Message}");
        }
    }
}
