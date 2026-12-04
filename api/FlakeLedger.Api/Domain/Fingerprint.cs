using System.Text.RegularExpressions;

namespace FlakeLedger.Api.Domain;

/// <summary>
/// Turns a failure message into a stable signature so "Timeout after 5023ms" and
/// "Timeout after 4981ms" count as the same failure. First line only, volatile tokens replaced.
/// </summary>
public static partial class Fingerprint
{
    public const int MaxLength = 120;

    public static string? Of(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var line = message.Trim().Split('\n', 2)[0].Trim();

        line = Guid().Replace(line, "<guid>");
        line = Timestamp().Replace(line, "<time>");
        line = Hex().Replace(line, "<hex>");
        line = Number().Replace(line, "<n>");
        line = Whitespace().Replace(line, " ").ToLowerInvariant();

        return line.Length <= MaxLength ? line : line[..MaxLength];
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex Guid();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?")]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"\b0x[0-9a-fA-F]+\b|\b[0-9a-f]{12,}\b")]
    private static partial Regex Hex();

    [GeneratedRegex(@"\d+(\.\d+)?")]
    private static partial Regex Number();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
