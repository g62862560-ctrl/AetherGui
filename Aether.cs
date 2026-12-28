using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AetherGui;

// How one protocol has done on this device: connects that worked, tries that failed, speed and recency (LastOk: epoch seconds, 0 = never).
record ProtocolStat(int Ok = 0, int Fail = 0, long TotalMs = 0, long LastOk = 0)
{
    public ProtocolStat After(bool connected, long ms) => connected
        ? this with { Ok = Ok + 1, TotalMs = TotalMs + ms, LastOk = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }
        : this with { Fail = Fail + 1 };

    public int Tries => Ok + Fail;
    public long AvgMs => Ok == 0 ? 0 : TotalMs / Ok;
    public string Summary => Tries == 0 ? "" : $"{Ok} ok · {Fail} failed · {Ok * 100 / Tries}% success" + (Ok > 0 ? $" · avg {AvgMs / 1000.0:0.0}s" : "");

    // Good works for you, Bad mostly fails, Maybe has too few tries, New was never tried.
    public string Verdict => Tries == 0 ? "new"
        : Ok == 0 && Fail >= 2 ? "bad"
        : Tries < 3 ? "maybe"
        : Ok / (double)Tries >= 0.6 ? "good" : "bad";
}

record Preset(string Name, string Args, int StartupSecs = Aether.FastSecs, string HttpFlag = "--http-proxy", bool AutoByDefault = false)
{
    public bool ManualOnly => StartupSecs > Aether.FastSecs && !AutoByDefault;
    public string Label => ManualOnly ? Name + " (manual)" : Name;
}

internal enum ConnectionStage { Starting = 1, Searching, Gateway, Tunnel, Proxy, Internet, Tun, Connected }

// One core "exit:" line, parsed so the GUI can show where the tunnel exits.
// Example: "[+] masque-in-masque exit: 104.28.214.161, IR via FRA, 448ms to cloudflare, warp on"
record ExitInfo(string Ip, string CountryCode, string? Colo, int? LatencyMs, bool Warp);

// Everything about aether.exe itself: where it lives, downloading it, starting it, and testing its tunnel.
static class Aether
{
    public const string DefaultTestUrl = "http://www.gstatic.com/generate_204";
    // Independent providers make a tunnel check less dependent on one network's SNI or endpoint.
    public static readonly string[] HealthCheckFallbackUrls =
    [
        "https://www.google.com/generate_204",
        "http://www.msftconnecttest.com/connecttest.txt",
    ];
    // Offered in Core settings; the user may also type any http(s) URL.
    public static readonly string[] TestUrlSuggestions =
    [
        DefaultTestUrl,
        "http://cp.cloudflare.com/generate_204",
        "https://www.google.com/generate_204",
        "https://www.cloudflare.com/cdn-cgi/trace",
        "http://www.msftconnecttest.com/connecttest.txt",
    ];

    public static IEnumerable<string> HealthCheckUrls(string selected) =>
        new[] { selected.Trim() }.Concat(HealthCheckFallbackUrls)
            .DistinctBy(url => new Uri(url).Host, StringComparer.OrdinalIgnoreCase);
    public const int GoodPingMs = 300, SlowPingMs = 800; // ping colors: below good green, below slow amber, else red
    private const int ConnectTimeoutMs = 10_000; // after the proxy is up, the internet test must pass within this
    // The core's own listeners; users and the system proxy use the mixed ProxyPort in front of them.
    public const int SocksPort = 1818;           // SOCKS5, also used for the delay test
    public const int CoreHttpPort = 1823;        // HTTP CONNECT
    private const int InnerPort = 1822;          // base listener when tor/psiphon serves the SOCKS exit
    private const int TorDefault = 1820, PsiphonDefault = 1821; // the core's own --tor-bind/--psiphon-bind defaults, used by the reverse modes
    public const int DefaultProxyPort = 1819;    // what the system proxy used before ports were mixed
    private const string PortsKey = @"Software\AetherGui";

    // Read from the registry on every use, so the --watchdog copy always matches what the GUI last set.
    public static int ProxyPort
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PortsKey);
            return key?.GetValue("ProxyPort") is int p && ValidPort(p) is null ? p : DefaultProxyPort;
        }
        set
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PortsKey);
            key.SetValue("ProxyPort", value);
        }
    }

    public static string TestUrl
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PortsKey);
            return key?.GetValue("TestUrl") is string u && ValidTestUrl(u) is null ? u : DefaultTestUrl;
        }
        set
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PortsKey);
            key.SetValue("TestUrl", value);
        }
    }

    public const bool DefaultRealDelayTest = false;

    // Missing or malformed values keep the safe default; only an explicit 1 enables the test.
    public static bool ParseRealDelayTest(object? value) => value switch
    {
        1 => true,
        0 => false,
        _ => DefaultRealDelayTest,
    };

    public static bool RealDelayTest
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PortsKey);
            return ParseRealDelayTest(key?.GetValue("RealDelayTest"));
        }
        set
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PortsKey);
            key.SetValue("RealDelayTest", value ? 1 : 0);
        }
    }

    // null when usable, otherwise why not.
    public static string? ValidTestUrl(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0
            ? null : "Delay test URL must be a full http:// or https:// URL.";

    // null when usable, otherwise why not.
    public static string? ValidPort(int port) =>
        port is < 1024 or > 65535 ? "Port must be 1024-65535."
        : port is SocksPort or >= TorDefault and <= CoreHttpPort ? $"Ports {SocksPort} and {TorDefault}-{CoreHttpPort} are used internally." : null;

    private static readonly string Dir = AppContext.BaseDirectory; // aether.exe lives beside this exe
    private static readonly string Exe = Path.Combine(Dir, "aether.exe");

    private const string Warp = " --turbo -4 --quick-reconnect";
    // One limit for every try. A saved 60s (the old default) moves to it once; a 60 typed later stays.
    public const int DefaultTrySecs = 30;
    public static int MigrateTrySecs(int saved, bool migrated) => saved == 60 && !migrated ? DefaultTrySecs : saved;
    public const int FastSecs = 30; // default Auto attempt budget; slow Psiphon routes can also be included

    // The protocol menu aether itself offers. Tor/Psiphon bootstrap slowly (tor tries 75s plainly, then bridges;
    // psiphon waits up to 180s), so they get longer startup budgets. Four Psiphon routes are in Auto by request.
    // The "alone" modes don't serve --http-proxy, so they expose their own HTTP proxy flag on the same port.
    public static readonly Preset[] Presets =
    {
        new("MASQUE", "--masque" + Warp),
        new("WireGuard", "--wg" + Warp),
        new("WARP-in-WARP (gool)", "--gool-classic" + Warp), // v2.3 renamed the classic carrier
        new("MASQUE-in-MASQUE", "--mim" + Warp),
        new("Tor alone", "--tor-only", 300, "--tor-http"),
        new("Tor + WARP", "--tor-reverse" + Warp, 300),         // warp reached via tor, exit via warp
        new("Psiphon alone", "--psiphon-only", 240, "--psiphon-http"),
        new("Psiphon + WARP", "--psiphon-reverse" + Warp, 240), // warp reached via psiphon, exit via warp
        // Append: existing registry protocol indexes must remain stable.
        new("MASQUE HTTP/2", "--masque --h2" + Warp),
        new("MASQUE HTTP/2 + fragmentation", "--masque --h2 --fragment" + Warp),
        new("MASQUE-in-MASQUE HTTP/2", "--mim --h2" + Warp),
        new("MASQUE → Tor", "--masque --tor" + Warp, 300, "--tor-http"),
        new("MASQUE HTTP/2 → Tor", "--masque --h2 --tor" + Warp, 300, "--tor-http"),
        new("WireGuard → Tor", "--wg --tor" + Warp, 300, "--tor-http"),
        new("WARP-in-WARP → Tor", "--gool-classic --tor" + Warp, 300, "--tor-http"),
        new("MASQUE-in-MASQUE → Tor", "--mim --tor" + Warp, 300, "--tor-http"),
        new("MASQUE → Psiphon", "--masque --psiphon" + Warp, 240, "--psiphon-http"),
        new("MASQUE HTTP/2 → Psiphon", "--masque --h2 --psiphon" + Warp, 240, "--psiphon-http", true),
        new("WireGuard → Psiphon", "--wg --psiphon" + Warp, 240, "--psiphon-http", true),
        new("WARP-in-WARP → Psiphon", "--gool-classic --psiphon" + Warp, 240, "--psiphon-http", true),
        new("MASQUE-in-MASQUE → Psiphon", "--mim --psiphon" + Warp, 240, "--psiphon-http", true),
        new("WireGuard-in-MASQUE (gool)", "--gool" + Warp),
        new("WireGuard-in-MASQUE HTTP/2", "--gool --h2" + Warp),
    };

    // Iranian sites skip the tunnel: banks and payment gateways refuse foreign addresses. Not in TUN mode,
    // where only Cloudflare's ranges bypass the TUN and a direct connection would loop back into it.
    public const string IranDirectRoutes = "regexp:\\.ir$,digikala.com,aparat.com,filimo.com,torob.com,snapp.taxi,eitaa.com,bale.ai";
    public static bool DirectIran { get; set; }

    // The default Auto order, chosen by the user. Only the first PinnedPresets (the Psiphon routes) stay
    // on top after tries; the rest move by their stats.
    private static readonly string[] PreferredAutoPresets =
    [
        "MASQUE HTTP/2 → Psiphon",
        "MASQUE-in-MASQUE → Psiphon",
        "WireGuard → Psiphon",
        "WARP-in-WARP → Psiphon",
        "WireGuard-in-MASQUE (gool)",
        "WireGuard",
        "MASQUE HTTP/2",
        "MASQUE HTTP/2 + fragmentation",
        "MASQUE-in-MASQUE HTTP/2",
        "WireGuard-in-MASQUE HTTP/2",
        "MASQUE",
        "MASQUE-in-MASQUE",
        "WARP-in-WARP (gool)",
    ];

    private const int PinnedPresets = 4;

    private static int PreferredPriority(string name)
    {
        var i = Array.IndexOf(PreferredAutoPresets, name);
        return i < 0 ? PreferredAutoPresets.Length : i;
    }

    // Display order is separate from persisted preset indexes.
    public static readonly int[] MenuPresetIndexes = Enumerable.Range(0, Presets.Length)
        .OrderBy(i => Presets[i].ManualOnly)
        .ThenBy(i => Presets[i].ManualOnly ? 0 : PreferredPriority(Presets[i].Name))
        .ThenBy(i => i)
        .ToArray();

    public static int NextPresetIndex(int current)
    {
        var position = Array.IndexOf(MenuPresetIndexes, current);
        return MenuPresetIndexes[(position + 1) % MenuPresetIndexes.Length];
    }

    public static readonly Preset[] AutoPresets = Presets.Where(p => !p.ManualOnly).ToArray();

    // The saved Auto order as preset indexes, kept up to date by Rerank and editable by the user;
    // empty = not saved yet, rank by past connects. Saved as "3,0,8".
    public static int[] SavedOrder
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PortsKey);
            return ParseOrder(key?.GetValue("AutoOrder") as string);
        }
        set
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PortsKey);
            key.SetValue("AutoOrder", string.Join(",", value));
        }
    }

    // Unknown, malformed and repeated indexes are dropped.
    public static int[] ParseOrder(string? text) => (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(s => int.TryParse(s, out var i) ? i : -1).Where(i => i >= 0 && i < Presets.Length).Distinct().ToArray();

    // Start with the two enabled MASQUE → Psiphon routes, keeping the rest of the saved order.
    // Otherwise the preferred Psiphon routes come first, then from past connects
    // (preset index -> ms to connect, -1 = failed last time): fastest first, then WireGuard on a fresh run,
    // then never tried, then failed; other ties shuffled (OrderBy is stable).
    public static List<Preset> AutoOrder(IReadOnlyDictionary<int, int> connectMs, int[]? saved = null) => saved is { Length: > 0 }
        ? saved.Select(i => Presets[i]).OrderBy(p => Math.Min(PreferredPriority(p.Name), 2)).ToList()
        : AutoPresets
        .OrderBy(_ => Random.Shared.Next())
        .OrderBy(p => PreferredPriority(p.Name) < PreferredAutoPresets.Length ? 0 : 1)
        .ThenBy(p => PreferredPriority(p.Name))
        .ThenBy(p => SpeedKey(connectMs, Array.IndexOf(Presets, p)))
        .ThenBy(p => p.Name == "WireGuard" && !connectMs.ContainsKey(Array.IndexOf(Presets, p)) ? 0 : 1)
        .ToList();

    private static int SpeedKey(IReadOnlyDictionary<int, int> connectMs, int i) =>
        connectMs.TryGetValue(i, out var ms) ? (ms < 0 ? int.MaxValue : ms) : FastSecs * 1000;

    // After a connect attempt only the tested preset moves: before the first one that was slower (to the end if it failed).
    // Everything else keeps its place, so the user's own moves survive.
    public static int[] Rerank(int[] order, IReadOnlyDictionary<int, int> connectMs, int tested)
    {
        if (!order.Contains(tested)) return order;
        var rest = order.Where(i => i != tested).ToList();
        var key = SpeedKey(connectMs, tested);
        var at = rest.FindIndex(i => SpeedKey(connectMs, i) > key);
        rest.Insert(at < 0 ? rest.Count : at, tested);
        return rest.ToArray();
    }

    // The value to store after a try: the time of a success, or minus the number of failures in a row.
    public static int NextConnectMs(int previous, int ms) => ms >= 0 ? ms : Math.Min(previous, 0) - 1;

    // One failure can be chance, so the remembered gateways get a second try before a full scan.
    public static bool NeedsFreshScan(int connectMs) => connectMs <= -2;

    // Saved as "0:4200,8:-1"; unknown or malformed entries are dropped.
    public static Dictionary<int, int> ParseConnectMs(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Split(':'))
            .Where(kv => kv.Length == 2 && int.TryParse(kv[0], out var i) && i >= 0 && i < Presets.Length && int.TryParse(kv[1], out _))
            .GroupBy(kv => int.Parse(kv[0]))
            .ToDictionary(g => g.Key, g => int.Parse(g.Last()[1]));

    public static string FormatConnectMs(IReadOnlyDictionary<int, int> connectMs) =>
        string.Join(",", connectMs.Select(kv => $"{kv.Key}:{kv.Value}"));

    // Saved as "0:5:2:21000:1762850000;..." = preset:ok:fail:totalOkMs:lastOkEpochSeconds; bad entries are dropped.
    public static Dictionary<int, ProtocolStat> ParseStats(string? text) =>
        System.Text.RegularExpressions.Regex.Matches(text ?? "", @"(\d+):(\d+):(\d+):(\d+):(\d+)")
            .Where(m => int.Parse(m.Groups[1].Value) < Presets.Length)
            .GroupBy(m => int.Parse(m.Groups[1].Value))
            .ToDictionary(g => g.Key, g =>
            {
                var m = g.Last();
                return new ProtocolStat(int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                    long.Parse(m.Groups[4].Value), long.Parse(m.Groups[5].Value));
            });

    // The pinned Psiphon routes lead unless only-failed; then worked first
    // (best success rate, then fastest), untried next, only-failed last; ties keep their order (OrderBy is stable).
    public static int[] SortByStats(IEnumerable<int> order, IReadOnlyDictionary<int, ProtocolStat> stats)
    {
        int Group(int i) => stats.GetValueOrDefault(i) is not { Tries: > 0 } s ? 1 : s.Ok > 0 ? 0 : 2;
        int Priority(int i) => Math.Min(PreferredPriority(Presets[i].Name), PinnedPresets);
        return [.. order.OrderBy(i => Group(i) == 2 ? 1 : 0)
            .ThenBy(Priority)
            .ThenBy(Group)
            .ThenByDescending(i => Group(i) == 0 ? stats[i].Ok / (double)stats[i].Tries : 0)
            .ThenBy(i => Group(i) == 0 ? stats[i].AvgMs : 0)];
    }

    public static string FormatStats(IReadOnlyDictionary<int, ProtocolStat> stats) =>
        string.Join(";", stats.Select(kv => $"{kv.Key}:{kv.Value.Ok}:{kv.Value.Fail}:{kv.Value.TotalMs}:{kv.Value.LastOk}"));

    // A real request through aether's SOCKS5 proxy measures the real delay.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { Proxy = new WebProxy($"socks5://127.0.0.1:{SocksPort}") })
    { Timeout = TimeSpan.FromSeconds(3) };
    // Psiphon and Tor answer slowly and often stall one new request while the rest of the traffic flows.
    private static readonly HttpClient SlowHttp = new(new SocketsHttpHandler { Proxy = new WebProxy($"socks5://127.0.0.1:{SocksPort}") })
    { Timeout = TimeSpan.FromSeconds(15) };

    public static bool IsSlowRoute(Preset p) => p.Args.Contains("--psiphon") || p.Args.Contains("--tor");

    // What the core saved for one network (gateways that answered there) and the Tor/Psiphon caches.
    // Identity files (*.toml without -lastconn) hold private keys and are never touched here.
    public static bool IsCacheEntry(string name) =>
        name.EndsWith("-lastconn.toml") || name.EndsWith("-tor") || name.EndsWith("-psiphon");

    // WARP identities: *.toml that are not the lastconn cache.
    public static bool IsIdentityFile(string name) => name.EndsWith(".toml") && !name.EndsWith("-lastconn.toml");

    // The core saves identities readable only by their owner, and an elevated (TUN mode) run makes Administrators
    // the owner, so a normal run can no longer read them ("Access is denied"). Elevated runs keep their own folder;
    // a normal run that finds unreadable files beside the exe moves to a per-user folder instead.
    private static readonly bool Elevated = new System.Security.Principal.WindowsPrincipal(
        System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    internal static readonly string UserStateDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AetherGui", "core");

    public static string StateDir => Elevated ? Path.Combine(Dir, "elevated") : StateDirFor(Dir, UserStateDir);

    internal static string StateDirFor(string dir, string fallback) =>
        HasUnreadableState(dir) ? fallback : dir;

    internal static bool HasUnreadableState(string dir)
    {
        try
        {
            var files = Directory.EnumerateFiles(dir, "aether*").Where(f => IsIdentityFile(Path.GetFileName(f)) || IsCacheEntry(Path.GetFileName(f)))
                .Concat(Directory.EnumerateDirectories(dir, "*-psiphon").SelectMany(d => Directory.EnumerateFiles(d, "aether*")));
            foreach (var path in files)
            {
                try { File.OpenRead(path).Dispose(); }
                catch (UnauthorizedAccessException) { return true; }
                catch (IOException) { } // in use by a running core
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        return false;
    }

    public static int DeleteEntries(Func<string, bool> match)
    {
        var n = 0;
        var state = StateDir;
        if (!Directory.Exists(state)) return 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(state).Where(e => match(Path.GetFileName(e))).ToList())
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path);
                n++;
            }
            catch (Exception) { } // in use or gone; the rest still go
        }
        return n;
    }

    // The physical networks with a gateway (Wi-Fi, Ethernet, phone tether); TUN mode's own adapter and other tunnels
    // are left out. Empty means offline. A different value means the network changed.
    public static string NetworkSignature()
    {
        try
        {
            return string.Join(";", NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    && !n.Description.Contains("wintun", StringComparison.OrdinalIgnoreCase)
                    && !n.Name.Contains("aether", StringComparison.OrdinalIgnoreCase))
                .SelectMany(n => n.GetIPProperties().GatewayAddresses
                    .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                    .Select(g => $"{n.Id}:{g.Address}"))
                .Order());
        }
        catch (NetworkInformationException) { return "?"; }
    }

    // This PC's addresses other devices on the network can reach.
    public static List<string> LanAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && n.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    public const string GuiRepo = "g62862560-ctrl/AetherGui";
    // Reviewed core release, never /latest/. Keep in step with flutter/fetch_aether.sh: update version and checksum together.
    public static readonly Version PinnedCoreVersion = new(2, 5, 0);
    internal const string PinnedCoreSha256 = "5e1200abf0c4ad0ed26677d4af8622b08aa4adb8005abd9bd28ed1e03102ed0e";
    internal static string PinnedCoreUrl =>
        $"https://github.com/CluvexStudio/Aether/releases/download/v{PinnedCoreVersion}/aether-windows-x86_64.zip";

    private static HttpClient GitHub(TimeSpan timeout, bool tunneled = false)
    {
        var handler = new HttpClientHandler();
        if (tunneled) handler.Proxy = new WebProxy($"http://127.0.0.1:{CoreHttpPort}");
        var http = new HttpClient(handler) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AetherGui");
        return http;
    }

    // null when the repo has no published release yet (GitHub answers 404).
    private static async Task<System.Text.Json.JsonDocument?> LatestReleaseAsync(HttpClient http, string repo, CancellationToken ct)
    {
        using var response = await http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    // "v2.4.0", "aether 2.4.0" or "1.0.0.0" -> 2.4.0; always three parts so 1.0.0 equals 1.0.0.0.
    public static Version? ParseVersion(string? text) =>
        Version.TryParse(text?.Trim().Split(' ').Last().TrimStart('v'), out var v) ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : null;

    public static Version AppVersion => ParseVersion(typeof(Aether).Assembly.GetName().Version?.ToString())!;

    public static async Task<Version?> InstalledCoreVersionAsync(CancellationToken ct)
    {
        if (!File.Exists(Exe)) return null;
        using var p = Process.Start(new ProcessStartInfo(Exe, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        return ParseVersion(await p.StandardOutput.ReadToEndAsync(ct));
    }

    public record Updates(Version? Core, Version? LatestCore, Version? LatestGui, string? GuiPage)
    {
        public bool CoreNewer => LatestCore is not null && (Core is null || LatestCore > Core);
        public bool GuiNewer => LatestGui is not null && LatestGui > AppVersion;
        // Text of the menu bar notice. A missing core is not an update: Connect downloads it.
        public string? Notice => GuiNewer ? $"Update {LatestGui}" : Core is not null && CoreNewer ? $"Core update {LatestCore}" : null;
    }

    // The core "update" is the pinned version; newer upstream cores arrive only with a reviewed GUI release.
    public static async Task<Updates> CheckUpdatesAsync(CancellationToken ct, bool tunneled = false)
    {
        using var http = GitHub(TimeSpan.FromSeconds(15), tunneled);
        using var gui = await LatestReleaseAsync(http, GuiRepo, ct);
        return new Updates(await InstalledCoreVersionAsync(ct), PinnedCoreVersion,
            ParseVersion(gui?.RootElement.GetProperty("tag_name").GetString()),
            gui?.RootElement.GetProperty("html_url").GetString());
    }

    public static Task<bool> EnsureInstalledAsync(Action<string> log, CancellationToken ct) =>
        File.Exists(Exe) ? Task.FromResult(true) : InstallCoreAsync($"aether.exe not found, downloading Aether v{PinnedCoreVersion} from GitHub...", log, ct);

    // Downloads the pinned Windows release and verifies it against the checksum compiled into this exe; also used to update in place.
    // The whole archive is kept: pt/ holds the tor bridge transports and psiphon, which aether looks for beside itself.
    public static async Task<bool> InstallCoreAsync(string reason, Action<string> log, CancellationToken ct)
    {
        try
        {
            log(reason);
            using var http = GitHub(TimeSpan.FromMinutes(5));
            var zip = await http.GetByteArrayAsync(PinnedCoreUrl, ct);
            VerifyCoreChecksum(zip, PinnedCoreSha256);
            ct.ThrowIfCancellationRequested();
            using var archive = new ZipArchive(new MemoryStream(zip));
            if (archive.GetEntry("aether.exe") is null) throw new Exception("aether.exe not in the archive");
            archive.ExtractToDirectory(Dir, true);
            log($"Downloaded Aether v{PinnedCoreVersion}.");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"Download failed: {ex.Message}");
            return false;
        }
    }

    internal static void VerifyCoreChecksum(byte[] archive, string? checksum)
    {
        var fields = (checksum ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is < 1 or > 2 || fields[0].Length != 64 || !fields[0].All(Uri.IsHexDigit)
            || (fields.Length == 2 && fields[1].TrimStart('*') != "aether-windows-x86_64.zip"))
            throw new InvalidDataException("Missing or malformed SHA-256 checksum; download refused");
        if (!Convert.ToHexString(SHA256.HashData(archive)).Equals(fields[0], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 mismatch, download discarded");
    }

    public static bool UsesMasque(Preset p) => p.Args.Split(' ')
        .Any(a => a is "--masque" or "--mim" or "--masque-in-masque" or "--gool");

    public const int ResumeSeconds = DefaultTrySecs;

    public static Preset? ResumePreset(string? name, string sni, IEnumerable<Preset> enabled, CoreOptions options,
        IReadOnlyList<string>? suggestions)
    {
        var preset = enabled.FirstOrDefault(p => p.Name == name);
        if (preset is null) return null;
        if (!UsesMasque(preset) || options.HasMasqueSniOverride || !options.AutoMasqueSni)
            return sni.Length == 0 ? preset : null;
        var personal = CoreOptions.NormalizeMasqueSni(options.MasqueSni).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var published = suggestions ?? CoreOptions.MasqueSniSuggestions;
        if (sni.Length == 0) return personal.Length == 0 && published.Count == 0 ? preset : null;
        return personal.Contains(sni) || published.Contains(sni) ? preset : null;
    }

    // Psiphon exits open more sites than WARP alone, so a saved route without Psiphon must not keep Auto from
    // trying the two leading Psiphon routes again.
    public static Preset[] PsiphonFirst(Preset saved, IEnumerable<Preset> enabled) =>
        saved.Args.Split(' ').Any(a => a is "--psiphon" or "--psiphon-only") ? []
            : enabled.Where(p => PreferredPriority(p.Name) < 2).OrderBy(p => PreferredPriority(p.Name)).ToArray();

    public static int AutoSniSeconds(int seconds) => Math.Min(seconds, DefaultTrySecs);

    public static IReadOnlyList<string?> SniAttempts(Preset p, CoreOptions options, string? lastGood = null, HashSet<string>? tried = null,
        IReadOnlyList<string>? suggestions = null, bool auto = true)
    {
        if (!options.AutoMasqueSni || options.HasMasqueSniOverride || !UsesMasque(p)) return [null];
        if (auto)
        {
            // Names that connected on this network lead; the rest of the personal and published names are shuffled.
            var personal = CoreOptions.NormalizeMasqueSni(options.MasqueSni).Split(',', StringSplitOptions.RemoveEmptyEntries);
            var pool = personal.Union(suggestions ?? CoreOptions.MasqueSniSuggestions).ToArray();
            if (pool.Length == 0) return [null];
            Random.Shared.Shuffle(pool);
            pool = CoreOptions.NormalizeMasqueSni(lastGood).Split(',').Intersect(pool).Union(pool).ToArray();
            var ordered = pool.Where(n => tried?.Contains(n) != true).Take(10).ToList();
            if (ordered.Count < 10 && tried is { Count: > 0 })
            {
                ordered.AddRange(pool.Where(tried.Contains).Take(10 - ordered.Count));
                tried.Clear();
            }
            // One comma-separated list per core scan. Rotate the lead even for short feeds.
            var offset = ordered.Count > 5 ? 5 : 1;
            var second = ordered.Skip(offset).Concat(ordered.Take(offset));
            return [string.Join(",", ordered.Take(5)), string.Join(",", second.Take(5))];
        }
        var names = SniCandidates(lastGood, options.MasqueSni, tried, suggestions: suggestions);
        if (names.Count == 0 && tried is { Count: > 0 })
        {
            tried.Clear();
            names = SniCandidates(lastGood, options.MasqueSni, suggestions: suggestions);
        }
        return [names.Count == 0 ? null : string.Join(",", names.Take(5))];
    }

    // Last known working names first, then custom names, then a shuffled suggestion list.
    public static List<string> SniCandidates(string? lastGood, string configured = "", IReadOnlyCollection<string>? exclude = null, Random? random = null, IReadOnlyList<string>? suggestions = null)
    {
        exclude ??= [];
        var list = new List<string>();
        void Add(string name)
        {
            if (name.Length != 0 && !exclude.Contains(name) && !list.Contains(name)) list.Add(name);
        }
        var personal = CoreOptions.NormalizeMasqueSni(configured).Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var last in CoreOptions.NormalizeMasqueSni(lastGood).Split(','))
            if (suggestions is null || suggestions.Contains(last) || personal.Contains(last)) Add(last);
        foreach (var name in personal) Add(name);
        var rest = (suggestions ?? CoreOptions.MasqueSniSuggestions).Where(n => !exclude.Contains(n) && !list.Contains(n)).ToList();
        for (var i = rest.Count - 1; i > 0; i--)
        {
            var j = (random ?? Random.Shared).Next(i + 1);
            (rest[i], rest[j]) = (rest[j], rest[i]);
        }
        list.AddRange(rest);
        return list;
    }

    // "[-] the scan reached gateways only with the server name X; switching to it" (core 2.5.0 prober).
    public static string? SwitchedSni(string line)
    {
        const string marker = "only with the server name ";
        var at = line.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var name = line[(at + marker.Length)..].Split(';', ' ')[0];
        try { return CoreOptions.NormalizeMasqueSni(name) is { Length: > 0 } n && !n.Contains(',') ? n : null; }
        catch (FormatException) { return null; }
    }

    public static bool MasqueTunnelValidated(string line) =>
        line.Contains("tunnel validated", StringComparison.Ordinal) &&
        !line.Contains("wireguard tunnel validated", StringComparison.Ordinal);

    public static ProcessStartInfo CreateStartInfo(Preset p, CoreOptions options, string scan = "turbo", bool freshScan = false, string? masqueSniOverride = null)
    {
        var args = p.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(a => a is not ("--turbo" or "-4" or "--quick-reconnect")).ToList();
        bool tor = args.Contains("--tor"), psiphon = args.Contains("--psiphon");
        bool usesPsiphon = args.Any(a => a is "--psiphon" or "--psiphon-only" or "--psiphon-reverse");
        bool usesMasque = args.Any(a => a is "--masque" or "--mim" or "--masque-in-masque" or "--gool");
        var region = CoreOptions.NormalizePsiphonRegion(options.PsiphonRegion);
        var sni = CoreOptions.NormalizeMasqueSni(masqueSniOverride ?? options.MasqueSni);
        // Explicit expert arguments/environment retain precedence; never add a competing flag.
        if (usesPsiphon && region.Length != 0 && !options.HasPsiphonRegionOverride)
            args.AddRange(["--psiphon-region", region]);
        if (usesMasque && sni.Length != 0 && !options.HasMasqueSniOverride)
            args.AddRange(["--masque-sni", sni]);
        args.AddRange(options.Arguments);
        if (DirectIran && !options.Arguments.Any(a => a.StartsWith("--route", StringComparison.Ordinal))
            && !options.EnvironmentVariables.Keys.Any(k => k.StartsWith("AETHER_ROUTE", StringComparison.OrdinalIgnoreCase)))
            args.AddRange(["--route-direct", IranDirectRoutes]);
        args.AddRange(["--bind", $"127.0.0.1:{(tor || psiphon ? InnerPort : SocksPort)}"]);
        if (tor) args.AddRange(["--tor-bind", $"127.0.0.1:{SocksPort}"]);
        if (psiphon) args.AddRange(["--psiphon-bind", $"127.0.0.1:{SocksPort}"]);
        args.AddRange([p.HttpFlag, $"127.0.0.1:{CoreHttpPort}"]);
        var state = StateDir;
        Directory.CreateDirectory(state);
        var info = new ProcessStartInfo(Exe)
        {
            WorkingDirectory = state, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["AETHER_SCAN"] = scan;
        info.Environment["AETHER_IP"] = "v4"; // the core accepts v4, v6 or both
        // The core tries every remembered gateway (5s each) before scanning, so dead ones can use up the whole try time.
        info.Environment["AETHER_QUICK_RECONNECT"] = freshScan ? "0" : "1";
        foreach (var (key, value) in options.EnvironmentVariables) info.Environment[key] = value;
        return info;
    }

    // Both listeners use the selected exit, including forward Tor/Psiphon modes.
    public static Process? Start(Preset p, Action<string> log, CoreOptions options, string scan = "turbo", bool freshScan = false, string? masqueSniOverride = null)
    {
        try
        {
            var proc = new Process { StartInfo = CreateStartInfo(p, options, scan, freshScan, masqueSniOverride) };
            if (proc.StartInfo.WorkingDirectory == UserStateDir)
                log("Core files beside the app are locked by an earlier administrator (TUN mode) run; using this user's own core folder.");
            try { proc.Start(); }
            catch { proc.Dispose(); throw; }
            _ = PumpOutputAsync(proc.StandardOutput, log);
            _ = PumpOutputAsync(proc.StandardError, log);
            return proc;
        }
        catch { log("Core start failed. Check the executable and core settings."); return null; }
    }

    private static async Task PumpOutputAsync(StreamReader reader, Action<string> log)
    {
        try
        {
            var buffer = new char[2048];
            int count;
            // Unlike ReadLine, this displays prompts that have no trailing newline.
            while ((count = await reader.ReadAsync(buffer)) > 0)
                foreach (var line in new string(buffer, 0, count).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    log(line);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public static async Task<string> ReadHelpAsync(CancellationToken ct)
    {
        using var proc = new Process { StartInfo = new ProcessStartInfo(Exe, "--help")
        {
            WorkingDirectory = Dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        } };
        proc.Start();
        try
        {
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return await stdout + Environment.NewLine + await stderr;
        }
        finally { if (!proc.HasExited) proc.Kill(true); }
    }

    // Keep ownership on failure: callers must not replace a core whose exit is unconfirmed.
    internal static bool StopProcess(Process process, Action<string> log, int timeoutMs = 2000)
    {
        try
        {
            if (!process.HasExited)
            {
                log($"Stopping core PID {process.Id}.");
                process.Kill(true);
                if (!process.WaitForExit(timeoutMs))
                {
                    log($"Core PID {process.Id}: exit not confirmed after {timeoutMs} ms; replacement blocked.");
                    return false;
                }
            }
            log($"Core PID {process.Id} exited (code {process.ExitCode}).");
            return true;
        }
        catch (Exception ex)
        {
            log($"Core cleanup failed ({ex.GetType().Name}): {ex.Message}; replacement blocked.");
            return false;
        }
    }

    // Waits for the proxy and, unless disabled, a passing internet test. Gives up once the startup budget is spent
    // and the proxy has been up for ConnectTimeoutMs without passing (tor opens its port long before it can carry traffic).
    // Without the internet test, isReady (the core's ready line, see ReadyMarker) must also pass.
    public static async Task<(bool Connected, int? DelayMs)> WaitConnectedAsync(
        Process proc, int startupSecs, CancellationToken ct, bool realDelayTest = DefaultRealDelayTest,
        Func<bool>? isReady = null, int? validationTimeoutMs = null, Func<bool>? validated = null,
        Func<CancellationToken, Task<bool>>? firstPingFailed = null, bool autoSni = false,
        Action<ConnectionStage>? progress = null)
    {
        // The deadline covers readiness and the internet probe, never the connected session.
        using var deadline = autoSni ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        deadline?.CancelAfter(TimeSpan.FromSeconds(startupSecs));
        try
        {
            var result = await WaitForProxyAsync(proc, startupSecs, deadline?.Token ?? ct, realDelayTest,
                isReady, validationTimeoutMs, validated, firstPingFailed, progress);
            ct.ThrowIfCancellationRequested();
            return deadline?.IsCancellationRequested == true ? (false, null) : result;
        }
        catch (OperationCanceledException) when (deadline?.IsCancellationRequested == true && !ct.IsCancellationRequested)
        {
            return (false, null);
        }
    }

    private static async Task<(bool Connected, int? DelayMs)> WaitForProxyAsync(
        Process proc, int startupSecs, CancellationToken ct, bool realDelayTest,
        Func<bool>? isReady, int? validationTimeoutMs, Func<bool>? validated,
        Func<CancellationToken, Task<bool>>? firstPingFailed, Action<ConnectionStage>? progress)
    {
        var sw = Stopwatch.StartNew();
        long? upAt = null;
        while (!proc.HasExited)
        {
            if (upAt is null && await PortOpenAsync(ct))
            {
                upAt = sw.ElapsedMilliseconds;
                progress?.Invoke(ConnectionStage.Proxy);
            }
            var tunnelValidated = validationTimeoutMs is null || validated?.Invoke() == true;
            if (upAt is not null && tunnelValidated && !realDelayTest)
            {
                if (isReady?.Invoke() ?? true)
                {
                    if (firstPingFailed is not null) progress?.Invoke(ConnectionStage.Internet);
                    var failed = firstPingFailed is not null && await firstPingFailed(ct);
                    ct.ThrowIfCancellationRequested();
                    return (!failed && !proc.HasExited, null);
                }
            }
            else if (upAt is not null && tunnelValidated)
            {
                progress?.Invoke(ConnectionStage.Internet);
                progress = null; // retries are still the same stage
                if (await PingAsync(ct) is int ms) return (true, ms);
            }
            var t = sw.ElapsedMilliseconds;
            if (!tunnelValidated && t > validationTimeoutMs) return (false, null);
            if (t > startupSecs * 1000 && (upAt is null || t - upAt > ConnectTimeoutMs)) return (false, null);
            await Task.Delay(500, ct);
        }
        return (false, null);
    }

    // Tor/Psiphon exits listen on the SOCKS port before they can carry traffic, so without the internet test
    // only the core's own "is ready" line proves them. Warp exits open the port only after end-to-end validation.
    // Reverse modes exit through warp, so they count as warp.
    public static string? ReadyMarker(Preset p)
    {
        var args = p.Args.Split(' ');
        if (args.Contains("--psiphon") || args.Contains("--psiphon-only")) return "psiphon is ready";
        if (args.Contains("--tor") || args.Contains("--tor-only")) return "tor is ready";
        return null;
    }

    // The core logs "[-] MASQUE tunnel ended: ...; reconnecting" (and similar) when a live tunnel drops.
    public static bool IsTunnelDrop(string line) => line.Contains("[-]") && line.Contains("reconnecting");

    public static int? BusyCorePort(Preset p)
    {
        var ports = p.Args.Split(' ').Any(a => a is "--tor" or "--psiphon")
            ? new[] { SocksPort, CoreHttpPort, InnerPort } : [SocksPort, CoreHttpPort];
        foreach (var port in ports)
        {
            using var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            try { listener.Start(); }
            catch (SocketException) { return port; }
        }
        return null;
    }

    private static async Task<bool> PortOpenAsync(CancellationToken ct)
    {
        try { using var c = new TcpClient(); await c.ConnectAsync("127.0.0.1", SocksPort, ct); return true; }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    // "[+] masque-in-masque exit: 104.28.214.161, IR via FRA, 448ms to cloudflare, warp on"
    // Null when the line is not an exit line (or the IP part is not a dotted IPv4).
    public static int? TorBootstrapProgress(string line)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, @"\b(?:Bootstrapped\s+|tor\s+reaching\s+the\s+network:\s*)(\d{1,3})%", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var percent) && percent <= 100 ? percent : null;
    }

    public static ExitInfo? ParseExit(string line)
    {
        var marker = line.IndexOf(" exit: ", StringComparison.Ordinal);
        if (marker < 0) return null;
        var parts = line[(marker + 7)..].Split(", ");
        if (parts.Length < 2) return null;
        var ip = parts[0].Trim();
        if (ip.Length == 0 || ip.Count(c => c == '.') != 3) return null;
        var seg = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var code = seg.Length > 0 ? seg[0].ToUpperInvariant() : "";
        if (code.Length != 2 || !code.All(char.IsAsciiLetter)) return null;
        string? colo = seg.Length > 2 && seg[1].Equals("via", StringComparison.OrdinalIgnoreCase) ? seg[2] : null;
        int? latency = null;
        if (parts.Length > 2)
        {
            var t = parts[2];
            var m = t.IndexOf("ms", StringComparison.Ordinal);
            if (m > 0 && int.TryParse(t.AsSpan(0, m), out var ms)) latency = ms;
        }
        bool warp = parts.Length > 3 && parts[3].Contains("warp on", StringComparison.OrdinalIgnoreCase);
        return new ExitInfo(ip, code, colo, latency, warp);
    }

    // Two-letter ISO code -> English name; falls back to the code when unknown.
    public static string CountryName(string code)
    {
        try { return new RegionInfo(code).EnglishName; }
        catch (ArgumentException) { return code; }
    }

    // Embedded flag image for a country the selector ships; null for others (the display falls back to text).
    public static Image? CountryFlag(string code) => Psiphon.Countries.FirstOrDefault(c => c.Code == code)?.Flag;

    public static async Task<int?> PingAsync(CancellationToken ct, bool slow = false)
    {
        var client = slow ? SlowHttp : Http;
        foreach (var url in HealthCheckUrls(TestUrl))
        {
            if (await PingAsync(client, url, ct) is int ms) return ms;
            ct.ThrowIfCancellationRequested();
        }
        return null;
    }

    internal static async Task<int?> PingAsync(HttpClient client, string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.ConnectionClose = true;
            using var res = await client.SendAsync(req, ct);
            ct.ThrowIfCancellationRequested();
            // Any success counts, since user URLs may answer 200 rather than 204.
            return (int)res.StatusCode < 400 ? (int)sw.ElapsedMilliseconds : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }
}
