using System.Text.Json;

namespace AetherGui;

// What usually connects on one internet provider. Codes: its SIM operator codes; Routes: protocol names, best first.
internal sealed record Operator(string Id, string Name, string[] Codes, string[] Routes, string[] Sni);

// flutter/assets/operators.json: bundled with both apps and re-read from GitHub, so it can change without a release.
internal static class Operators
{
    internal const string Url = "https://raw.githubusercontent.com/g62862560-ctrl/AetherGui/main/flutter/assets/operators.json";
    internal static readonly string CachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AetherGui", "operators-cache.json");
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    internal static readonly string Bundled = ReadBundled();

    private static string ReadBundled()
    {
        using var reader = new StreamReader(typeof(Operators).Assembly.GetManifestResourceStream("operators.json")!);
        return reader.ReadToEnd();
    }

    // A route or server name this version does not know is skipped later; a broken entry rejects the whole file.
    public static List<Operator> Parse(string text)
    {
        List<Operator>? list;
        try { list = JsonSerializer.Deserialize<List<Operator>>(text, Json); }
        catch (JsonException ex) { throw new FormatException("invalid operator list", ex); }
        if (list is null || list.Count > 100 || list.Any(o => string.IsNullOrWhiteSpace(o?.Id) || string.IsNullOrWhiteSpace(o.Name) || o.Name.Length > 60
                || o.Codes is null || o.Routes is null || o.Sni is null)
            || list.DistinctBy(o => o.Id).Count() != list.Count)
            throw new FormatException("invalid operator list");
        foreach (var o in list) CoreOptions.NormalizeMasqueSni(string.Join(",", o.Sni));
        return list;
    }

    // Tries before the ordinary rotation: Psiphon routes ahead of a saved route without Psiphon, the saved route,
    // then what usually works on this provider. Only enabled protocols, each once.
    public static Preset[] Plan(Preset? saved, IReadOnlyCollection<Preset> enabled, Operator? op)
    {
        var advised = (op?.Routes ?? []).SelectMany(name => enabled.Where(p => p.Name == name)).ToArray();
        var psiphon = saved is null ? [] : Aether.PsiphonFirst(saved, enabled);
        return [.. advised.Intersect(psiphon).Union(psiphon).Concat(saved is null ? [] : [saved]).Union(advised)];
    }

    // This device's own working names first, then the provider's; three leave room for new ones in a batch of five.
    public static string Names(string own, Operator? op) => string.Join(",",
        own.Split(',', StringSplitOptions.RemoveEmptyEntries).Union(op?.Sni ?? []).Take(3));
}
