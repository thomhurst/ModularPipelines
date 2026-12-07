using Microsoft.Extensions.Options;
using ModularPipelines.Validation;

namespace ModularPipelines.Distributed.SignalR;

/// <summary>
/// Validates <see cref="SignalRDistributedOptions"/> at startup.
/// </summary>
internal sealed class SignalRDistributedOptionsValidator : IValidateOptions<SignalRDistributedOptions>
{
    public ValidateOptionsResult Validate(string? name, SignalRDistributedOptions options)
    {
        var failures = new List<string>();
        if (!IsSupportedEndpoint(options.ListenUrl))
        {
            failures.Add($"{nameof(SignalRDistributedOptions.ListenUrl)} must be an absolute HTTPS URL, or an HTTP URL on loopback.");
        }

        if (options.AdvertisedUrl is { } advertisedUrl
            && !IsSupportedEndpoint(advertisedUrl))
        {
            failures.Add($"{nameof(SignalRDistributedOptions.AdvertisedUrl)} must be an absolute HTTPS URL, or an HTTP URL on loopback.");
        }

        if (string.IsNullOrWhiteSpace(options.HubPath) || !options.HubPath.StartsWith('/'))
        {
            failures.Add($"{nameof(SignalRDistributedOptions.HubPath)} must start with '/'.");
        }

        if (options.AccessToken is { } token && string.IsNullOrWhiteSpace(token))
        {
            failures.Add($"{nameof(SignalRDistributedOptions.AccessToken)} cannot be empty when set.");
        }

        ValidateTimerTimeout(options.ConnectionTimeout, nameof(SignalRDistributedOptions.ConnectionTimeout), failures);

        if (options.MaxReconnectAttempts < 0)
        {
            failures.Add($"{nameof(SignalRDistributedOptions.MaxReconnectAttempts)} cannot be negative.");
        }

        if (options.KeepAliveInterval <= TimeSpan.Zero)
        {
            failures.Add($"{nameof(SignalRDistributedOptions.KeepAliveInterval)} must be positive.");
        }

        if (options.PeerTimeout < options.KeepAliveInterval * 2)
        {
            failures.Add(
                $"{nameof(SignalRDistributedOptions.PeerTimeout)} must be at least twice {nameof(SignalRDistributedOptions.KeepAliveInterval)}.");
        }

        if (options.MaxMessageSizeBytes <= 0)
        {
            failures.Add($"{nameof(SignalRDistributedOptions.MaxMessageSizeBytes)} must be positive.");
        }

        if (options.Tunnel is null)
        {
            failures.Add($"{nameof(SignalRDistributedOptions.Tunnel)} cannot be null.");
        }
        else
        {
            ValidateTimerTimeout(
                options.Tunnel.StartupTimeout,
                $"{nameof(SignalRDistributedOptions.Tunnel)}.{nameof(SignalRTunnelOptions.StartupTimeout)}",
                failures);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal static bool IsSupportedEndpoint(Uri? endpoint) =>
        endpoint is { IsAbsoluteUri: true }
        && (endpoint.Scheme == "https" || (endpoint.Scheme == "http" && endpoint.IsLoopback));

    private static void ValidateTimerTimeout(TimeSpan timeout, string optionName, List<string> failures)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeoutValidation.MaximumTimeout)
        {
            failures.Add(
                $"{optionName} must be positive and no greater than {TimeoutValidation.MaximumTimeout.TotalMilliseconds} milliseconds.");
        }
    }
}
