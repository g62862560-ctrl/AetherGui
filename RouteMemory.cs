using System.Text.Json;

namespace AetherGui;

// What last worked on one network. Names: the newest server names that connected there, comma separated.
internal sealed record NetworkRoute(string Network, string? Protocol = null, string Sni = "", string Names = "");

// One entry per network, the last connected first. Network "" is an unknown one, or the single route older versions saved.
internal static class RouteMemory
{
    private const int MaxNetworks = 20;
    private const int MaxNames = 3; // leaves room for new names in the first batch of five

    public static List<NetworkRoute> Parse(string? json)
    {
        try
        {
            return [.. (JsonSerializer.Deserialize<List<NetworkRoute>>(json ?? "[]") ?? []).Where(r => r?.Network is not null)
                .Select(r => r with { Sni = CoreOptions.NormalizeMasqueSni(r.Sni), Names = CoreOptions.NormalizeMasqueSni(r.Names) })];
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return []; }
    }

    public static string Format(List<NetworkRoute> routes) => JsonSerializer.Serialize(routes);

    public static NetworkRoute Find(List<NetworkRoute> routes, string network) =>
        routes.Find(r => r.Network == network) ?? routes.Find(r => r.Network.Length == 0) ?? new(network);

    public static List<NetworkRoute> Connected(List<NetworkRoute> routes, string network, string protocol, string sni)
    {
        var names = $"{sni},{Find(routes, network).Names}".Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct().Take(MaxNames);
        return [new(network, protocol, sni, string.Join(",", names)),
            .. routes.Where(r => r.Network != network && r.Network.Length != 0).Take(MaxNetworks - 1)];
    }

    // The route stopped working; the names that connected before still lead the next search.
    public static List<NetworkRoute> Failed(List<NetworkRoute> routes, string network)
    {
        var failed = Find(routes, network);
        return [.. routes.Select(r => r == failed ? r with { Protocol = null, Sni = "" } : r)];
    }
}
