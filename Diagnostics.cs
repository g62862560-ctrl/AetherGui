using System.Text.RegularExpressions;

namespace AetherGui;

// Same rules as flutter/lib/diagnostics.dart: credentials never leave the app through a copy.
static class Diagnostics
{
    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Bearer = new(@"\b(authorization\s*:\s*(?:bearer|basic)|bearer)\s+[^\s,;]+", Ci);
    private static readonly Regex KeyValue = new(@"(password|passwd|token|secret|api[_-]?key|access[_-]?key)(\s*[=:]\s*)([^\s,;]+)", Ci);
    private static readonly Regex UrlUser = new(@"(https?://)([^/@\s:]+):([^/@\s]+)@", Ci);
    private static readonly Regex Query = new(@"([?&](?:token|key|secret|password)=)[^&#\s]+", Ci);

    public static string Redact(string text)
    {
        text = Bearer.Replace(text, "$1 [REDACTED]");
        text = KeyValue.Replace(text, "$1$2[REDACTED]");
        text = UrlUser.Replace(text, "$1[REDACTED]@");
        return Query.Replace(text, "$1[REDACTED]");
    }
}
