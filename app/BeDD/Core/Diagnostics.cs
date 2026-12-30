using System.Text.RegularExpressions;

namespace BeDD.Core;

internal static partial class Diagnostics
{
    // Only diagnostics go through this filter. Endpoint tokens and machine data must round-trip.
    [GeneratedRegex(@"[\p{L}\p{N}._%+'-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Email();

    internal static string Redact(string line)
    {
        if (!line.Contains('@'))
            return line;
        try { return Email().Replace(line, "[email]"); }
        catch (RegexMatchTimeoutException) { return "[redacted]"; }
    }
}
