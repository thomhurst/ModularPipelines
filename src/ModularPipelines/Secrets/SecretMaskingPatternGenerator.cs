using System.Net;
using System.Text;
using System.Text.Json;
using ModularPipelines.Helpers.Internal;

namespace ModularPipelines.Secrets;

/// <summary>
/// Generates common textual representations of a secret that may appear in logs.
/// </summary>
internal static class SecretMaskingPatternGenerator
{
    public static IReadOnlyList<string> Generate(string secret, int minimumSecretLength = 1) =>
        Generate(secret, minimumSecretLength, out _);

    public static IReadOnlyList<string> Generate(string secret, int minimumSecretLength, out bool excludedJsonDelimiters)
    {
        excludedJsonDelimiters = false;
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        AddPatterns(patterns, secret);

        if (secret.Contains('\r') || secret.Contains('\n'))
        {
            var normalized = secret.Replace("\r\n", "\n").Replace('\r', '\n');
            AddPatterns(patterns, normalized);
            AddPatterns(patterns, normalized.Replace("\n", "\r\n"));

            // Command streams and native CI maskers match one line at a time.
            var lines = normalized.Split('\n');
            excludedJsonDelimiters = lines.Any(IsJsonDelimiterLine) && IsJsonContainer(normalized);
            foreach (var line in lines)
            {
                if (line.Length >= Math.Max(1, minimumSecretLength) && !string.IsNullOrWhiteSpace(line)
                    && !(excludedJsonDelimiters && IsJsonDelimiterLine(line)))
                {
                    AddPatterns(patterns, line);
                }
            }
        }

        return [.. patterns];
    }

    internal static IEnumerable<string> ForGitHubLineMasking(IReadOnlyList<string> patterns)
    {
        foreach (var pattern in patterns)
        {
            if (!pattern.Contains('\r') && !pattern.Contains('\n'))
            {
                yield return pattern;
                continue;
            }

            // Preserve the runner's Base64StringEscape, Shift1 and Shift2 for whole multiline values.
            // Base64 encoding a line separately loses byte alignment across newlines.
            var bytes = Encoding.UTF8.GetBytes(pattern);
            for (var offset = 0; offset < 3 && offset < bytes.Length; offset++)
            {
                yield return Convert.ToBase64String(bytes, offset, bytes.Length - offset);
            }
        }
    }

    private static bool IsJsonDelimiterLine(string line) =>
        !string.IsNullOrWhiteSpace(line) && line.AsSpan().IndexOfAnyExcept("{}[],: \t") < 0;

    private static bool IsJsonContainer(string value)
    {
        var trimmed = value.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '['))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            // Opaque credentials can contain punctuation on its own line. Keep masking those lines.
            return false;
        }
    }

    private static void AddPatterns(HashSet<string> patterns, string secret)
    {
        patterns.Add(secret);
        patterns.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)));
        patterns.Add(Uri.EscapeDataString(secret));
        patterns.Add(WebUtility.UrlEncode(secret));
        patterns.Add(JsonEncodedText.Encode(secret).ToString());
        AddArgumentEscapedPatterns(patterns, secret);

        var commandScriptEscaped = secret.Replace("\"", "\"\"");
        patterns.Add(commandScriptEscaped);
        AddArgumentEscapedPatterns(patterns, commandScriptEscaped);
    }

    private static void AddArgumentEscapedPatterns(HashSet<string> patterns, string secret)
    {
        var escaped = CommandLineArguments.Escape(secret);
        patterns.Add(escaped);

        if (escaped.Length >= 2 && escaped[0] == '"' && escaped[^1] == '"')
        {
            patterns.Add(escaped[1..^1]);
        }
    }
}
