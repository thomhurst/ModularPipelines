using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace ModularPipelines.Caching;

/// <summary>
/// Parses the <c>!</c> exclusion prefix of cache input patterns.
/// </summary>
internal static class CacheInputPattern
{
    public static bool TryGetExclusion(string pattern, [NotNullWhen(true)] out string? exclusion)
    {
        var trimmed = pattern.AsSpan().Trim();
        exclusion = trimmed.StartsWith("!", StringComparison.Ordinal) ? trimmed[1..].Trim().ToString() : null;
        return exclusion is not null;
    }

    public static void ThrowIfInvalid(
        string? pattern,
        [CallerArgumentExpression(nameof(pattern))] string? parameterName = null)
    {
        if (!IsValid(pattern))
        {
            throw new ArgumentException("A cache input pattern cannot be empty.", parameterName);
        }
    }

    public static void ThrowIfInvalid(
        string[] patterns,
        [CallerArgumentExpression(nameof(patterns))] string? parameterName = null)
    {
        ArgumentNullException.ThrowIfNull(patterns, parameterName);

        if (patterns.Length == 0 || !patterns.All(IsValid))
        {
            throw new ArgumentException("At least one non-empty cache input pattern is required.", parameterName);
        }
    }

    private static bool IsValid(string? pattern) =>
        !string.IsNullOrWhiteSpace(pattern)
        && (!TryGetExclusion(pattern, out var exclusion) || exclusion.Length > 0);
}
