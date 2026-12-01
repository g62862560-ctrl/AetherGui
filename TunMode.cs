using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace AetherGui;

// Best-effort full-device TUN: tun2socks feeds every app's traffic into aether's SOCKS port.
// Windows cannot mark aether's own sockets (SO_MARK is Linux-only), so Cloudflare's ranges are
// routed straight out the physical adapter to stop tunnel setup looping back into the TUN.
static class TunMode
{
    private const string Adapter = "AetherTun";
    private const string Ip = "198.18.0.1";
    private const string Mask = "255.254.0.0";
    private const string Dns = "1.1.1.1";
    internal static readonly string[] TunRoutes = ["0.0.0.0/1", "128.0.0.0/1"];
    private const string KeyPath = @"Software\AetherGui";
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "tun2socks");
    private static readonly string Exe = Path.Combine(Dir, "tun2socks.exe");
    private static readonly string Dll = Path.Combine(Dir, "wintun.dll");

    // aether's API and WARP endpoints are Cloudflare anycast; they must stay outside the TUN.
    private static readonly string[] Bypass =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.182.0/23", "103.31.4.0/22",
        "141.101.64.0/18", "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20",
        "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13",
        "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
    ];

    // Set on the copy restarted with --tun, so the form reconnects and starts the TUN.
    public static bool ElevatedForTun;

    public static bool Available => File.Exists(Exe) && File.Exists(Dll);

    public static bool Enabled
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(KeyPath); return k?.GetValue("TunMode") is 1; }
        set { using var k = Registry.CurrentUser.CreateSubKey(KeyPath); k.SetValue("TunMode", value ? 1 : 0); }
    }

    public static bool IsAdmin
    {
        get { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
    }

    private const string JournalKey = @"SOFTWARE\AetherGui.TunRecovery";
    private const int InvalidParameter = 87;
    private const int NotFound = 1168;
    private const int AlreadyExists = 5010;
    private const int StaticProtocol = 3; // MIB_IPPROTO_NETMGMT
    private static Process? _proc;
    private static RouteSession? _session;

    internal sealed record OwnedRoute(Guid AdapterId, string Prefix, string Gateway, long AddStarted, long AddFinished,
        uint? ObservedProtocol = null, uint? ObservedOrigin = null)
    {
        public bool IsValid => AdapterId != Guid.Empty && AddStarted >= 0 && AddFinished >= AddStarted
            && (TunRoutes.Contains(Prefix) ? Gateway == "0.0.0.0" : Bypass.Contains(Prefix)
                && IPAddress.TryParse(Gateway, out var address) && address.AddressFamily == AddressFamily.InterNetwork
                && address.ToString() == Gateway && !address.Equals(IPAddress.Any));

        internal bool Matches(uint metric, uint protocol, uint origin, uint age, long now)
        {
            // shortcut: the stack exposes only a seconds-resolution age, not a unique route owner ID.
            var ageMs = age * 1000L;
            return metric == 1 && protocol == ObservedProtocol && origin == ObservedOrigin && now >= AddFinished
                && ageMs >= now - AddFinished - 2000 && ageMs <= now - AddStarted + 1000;
        }
    }

    private sealed record RouteSession(int OwnerPid, long OwnerStarted, int HelperPid, long HelperStarted, List<OwnedRoute> Routes);

    // MIB_IPFORWARD_ROW2 with only the IPv4 parts of the two SOCKADDR_INET unions exposed.
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct RouteRow
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(12)] public ushort PrefixFamily;
        [FieldOffset(16)] public uint PrefixAddress;
        [FieldOffset(40)] public byte PrefixLength;
        [FieldOffset(44)] public ushort NextHopFamily;
        [FieldOffset(48)] public uint NextHopAddress;
        [FieldOffset(72)] public byte SitePrefixLength;
        [FieldOffset(84)] public uint Metric;
        [FieldOffset(88)] public uint Protocol;
        [FieldOffset(92)] public byte Loopback;
        [FieldOffset(93)] public byte AutoconfigureAddress;
        [FieldOffset(94)] public byte Publish;
        [FieldOffset(96)] public uint Age;
        [FieldOffset(100)] public uint Origin;
    }

    [DllImport("iphlpapi.dll")]
    private static extern int ConvertInterfaceGuidToLuid(in Guid interfaceGuid, out ulong luid);
    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpForwardEntry(out RouteRow row);
    [DllImport("iphlpapi.dll")]
    private static extern int GetIpForwardEntry2(ref RouteRow row);
    [DllImport("iphlpapi.dll")]
    private static extern int CreateIpForwardEntry2(in RouteRow row);
    [DllImport("iphlpapi.dll")]
    private static extern int DeleteIpForwardEntry2(in RouteRow row);

    internal static string PowerShell(string script)
    {
        // EncodedCommand preserves quotes inside the script across Windows argument parsing.
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        using var p = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + encoded)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        var error = errors.GetAwaiter().GetResult();
        if (p.ExitCode != 0) throw new InvalidOperationException("TUN PowerShell query failed: " + error.Trim());
        return output;
    }

    // Interface and next hop of the active default route on a real adapter: another TUN
    // (sing-box, a VPN) must not be mistaken for the physical one.
    private static (Guid Id, string Gateway)? PhysicalRoute()
    {
        const string cmd =
            "$r = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -PolicyStore ActiveStore | Sort-Object RouteMetric; " +
            "foreach ($x in $r) { $a = Get-NetAdapter -InterfaceIndex $x.InterfaceIndex -ErrorAction SilentlyContinue; " +
            "if (-not $a -or $x.NextHop -eq '0.0.0.0') { continue }; " +
            "if ($a.InterfaceDescription -match 'Wintun' -or $a.Name -match 'tun') { continue }; " +
            "Write-Output ($a.InterfaceGuid.ToString() + '|' + $x.NextHop); break }";
        var parts = PowerShell(cmd).Trim().Split('|');
        return parts.Length == 2 && Guid.TryParse(parts[0], out var guid) && guid != Guid.Empty
            ? (guid, parts[1]) : null;
    }

    internal static string PsLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    private static RouteRow ToRow(OwnedRoute route, ulong luid)
    {
        InitializeIpForwardEntry(out var row);
        var prefix = route.Prefix.Split('/');
        row.InterfaceLuid = luid;
        row.PrefixFamily = row.NextHopFamily = (ushort)AddressFamily.InterNetwork;
        row.PrefixAddress = BitConverter.ToUInt32(IPAddress.Parse(prefix[0]).GetAddressBytes());
        row.PrefixLength = byte.Parse(prefix[1]);
        row.NextHopAddress = BitConverter.ToUInt32(IPAddress.Parse(route.Gateway).GetAddressBytes());
        row.SitePrefixLength = row.PrefixLength;
        row.Metric = 1;
        row.Protocol = StaticProtocol;
        row.Loopback = row.AutoconfigureAddress = row.Publish = 0;
        return row;
    }

    private static void AddRoutes(Guid adapter, string gateway, string[] prefixes, RegistryKey journal, RouteSession session)
    {
        var status = ConvertInterfaceGuidToLuid(adapter, out var luid);
        if (status != 0) throw new Win32Exception(status);
        foreach (var prefix in prefixes)
        {
            var route = new OwnedRoute(adapter, prefix, gateway, 0, 0);
            if (!route.IsValid) throw new InvalidOperationException("Invalid TUN route target.");
            var row = ToRow(route, luid);
            status = GetIpForwardEntry2(ref row);
            if (status == 0) continue; // An existing route belongs to whoever installed it.
            if (status != NotFound) throw new Win32Exception(status);
            row = ToRow(route, luid);
            var started = Environment.TickCount64;
            var created = CreateIpForwardEntry2(row);
            var finished = Environment.TickCount64;
            if (created != 0 && created != AlreadyExists) throw new Win32Exception(created);
            status = GetIpForwardEntry2(ref row);
            if (status != 0) throw new Win32Exception(status);
            if (created != 0) continue;
            // shortcut: death before confirmation can leave one route, until Windows provides transactional route ownership.
            // Origin is set by the stack and ignored on create, so retain what the read returned.
            route = route with { AddStarted = started, AddFinished = finished, ObservedProtocol = row.Protocol, ObservedOrigin = row.Origin };
            if (!route.Matches(row.Metric, row.Protocol, row.Origin, row.Age, Environment.TickCount64))
                throw new InvalidOperationException("Could not confirm the newly created TUN route.");
            session.Routes.Add(route);
            SaveSession(journal, session);
        }
    }

    // Wintun never answers duplicate-address detection, so the address lingers Tentative for a moment;
    // a route added before it turns Preferred is silently ignored.
    private static bool AddressPreferred() =>
        PowerShell("Get-NetIPAddress -InterfaceAlias " + Adapter + " -AddressFamily IPv4 -ErrorAction SilentlyContinue | " +
                   "Select-Object -First 1 -ExpandProperty AddressState").Trim() == "Preferred";

    private static NetworkInterface? FindAdapter() => NetworkInterface.GetAllNetworkInterfaces()
        .SingleOrDefault(n => string.Equals(n.Name, Adapter, StringComparison.OrdinalIgnoreCase));

    private static bool AdapterUp() => FindAdapter()?.OperationalStatus == OperationalStatus.Up;

    // netsh writes its errors to stdout, not stderr.
    private static bool Netsh(string args, Action<string> log)
    {
        using var p = Process.Start(new ProcessStartInfo("netsh.exe", "interface ipv4 " + args)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode == 0) return true;
        log($"TUN setup failed: netsh {args}: {output.Trim()}");
        return false;
    }

    private static readonly object Sync = new();

    private static void WithJournal(Action<RegistryKey> action)
    {
        // Unlike the GUI's single-instance mutex, this also serializes an exiting watchdog.
        using var mutex = new Mutex(false, @"Global\AetherGui.TunRecovery");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("TUN recovery is busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            // Admin-only, and tied to the boot like the ActiveStore routes it records.
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.CreateSubKey(JournalKey,
                RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
            action(key);
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static RouteSession? ReadSession(RegistryKey key)
    {
        var value = key.GetValue("Session");
        if (value is null) return null;
        if (value is string json && JsonSerializer.Deserialize<RouteSession>(json) is { } session
            && session.OwnerPid > 0 && session.OwnerStarted > 0 && session.HelperPid > 0 && session.HelperStarted > 0
            && session.Routes is not null && session.Routes.Count <= Bypass.Length + TunRoutes.Length
            && session.Routes.All(r => r is { IsValid: true, ObservedProtocol: not null, ObservedOrigin: not null })) return session;
        throw new InvalidOperationException("Invalid TUN recovery journal; no routes were removed.");
    }

    private static void SaveSession(RegistryKey key, RouteSession session) =>
        key.SetValue("Session", JsonSerializer.Serialize(session), RegistryValueKind.String);

    private static Process? GetOwnedProcess(int pid, long started)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        try
        {
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == started) return process;
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch { process.Dispose(); throw; }
        process.Dispose();
        return null;
    }

    public static Task EnableAsync(int port, Action<string> log, CancellationToken ct) => Task.Run(() =>
    {
        lock (Sync)
        {
            ct.ThrowIfCancellationRequested();
            Enable(port, log);
            if (ct.IsCancellationRequested) { Disable(); ct.ThrowIfCancellationRequested(); }
        }
    }, ct);

    public static void Enable(int port, Action<string> log)
    {
        lock (Sync)
        {
            try
            {
                if (_proc is { HasExited: false }) return;
                if (!IsAdmin) { log("TUN mode needs 'Run as administrator'."); return; }
                WithJournal(key =>
                {
                    DisableCore(key);
                    if (!Recover(key)) throw new InvalidOperationException("Another Aether process owns TUN mode.");
                    if (!Available) { log("TUN mode unavailable: tun2socks.exe / wintun.dll missing beside the app."); return; }
                    try { EnableCore(port, log, key); }
                    catch
                    {
                        try { DisableCore(key); }
                        catch (Exception cleanup) { log("TUN cleanup failed: " + cleanup.Message); }
                        throw;
                    }
                });
            }
            catch (Exception ex) { log("TUN setup failed: " + ex.Message); }
        }
    }

    private static void EnableCore(int port, Action<string> log, RegistryKey journal)
    {
        var route = PhysicalRoute() ?? throw new InvalidOperationException("No physical default route found.");
        // Never reconfigure an existing adapter by alias, or take over an unjournaled helper.
        if (FindAdapter() is not null) throw new InvalidOperationException($"An unowned {Adapter} adapter already exists.");
        var psi = new ProcessStartInfo(Exe)
        {
            WorkingDirectory = Dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-d", Adapter, "-p", $"socks5://127.0.0.1:{port}", "--loglevel", "silent" })
            psi.ArgumentList.Add(arg);
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("tun2socks did not start.");
        using var owner = Process.GetCurrentProcess();
        _session = new(owner.Id, owner.StartTime.ToUniversalTime().Ticks, _proc.Id, _proc.StartTime.ToUniversalTime().Ticks, []);
        SaveSession(journal, _session);

        for (var i = 0; i < 20 && !_proc.HasExited && !AdapterUp(); i++) Thread.Sleep(250);
        if (_proc.HasExited) throw new InvalidOperationException($"tun2socks exited ({_proc.ExitCode}).");
        if (!AdapterUp()) throw new InvalidOperationException("The Wintun adapter never came up.");

        if (!Netsh($"set address name=\"{Adapter}\" static {Ip} {Mask}", log)
            || !Netsh($"set dnsservers name=\"{Adapter}\" static {Dns} primary", log)
            || !Netsh($"set interface \"{Adapter}\" metric=1", log))
        { DisableCore(journal); return; }
        for (var i = 0; i < 20 && !AddressPreferred(); i++) Thread.Sleep(250);
        if (!AddressPreferred()) throw new InvalidOperationException("The adapter address never became usable.");

        var adapterId = NetworkInterface.GetAllNetworkInterfaces().Single(n => n.Name == Adapter).Id;
        AddRoutes(route.Id, route.Gateway, Bypass, journal, _session);
        // On-link /1 routes beat the physical default without replacing it.
        AddRoutes(Guid.Parse(adapterId), "0.0.0.0", TunRoutes, journal, _session);
        log("TUN mode on: IPv4 routes configured (Cloudflare ranges bypass the tunnel; IPv6 is not tunneled).");
    }

    public static void Disable()
    {
        lock (Sync)
        {
            if (_proc is null && _session is null) return;
            try { WithJournal(DisableCore); }
            catch (Exception ex) { Trace.TraceWarning("TUN cleanup failed: " + ex.Message); }
        }
    }

    private static void DisableCore(RegistryKey key)
    {
        if (_proc is not null)
        {
            if (!Aether.StopProcess(_proc, message => Trace.WriteLine(message)))
                throw new InvalidOperationException("Could not stop the owned tun2socks process.");
            _proc.Dispose();
            _proc = null;
        }
        if (_session is null) return;
        RemoveRoutes(_session.Routes);
        key.DeleteValue("Session", throwOnMissingValue: false);
        _session = null;
    }

    // The watchdog may be late. A live journal owner always wins, even across login sessions.
    public static void Cleanup()
    {
        try { if (IsAdmin) WithJournal(key => Recover(key)); }
        catch (Exception ex) { Trace.TraceWarning("TUN recovery failed: " + ex.Message); }
    }

    private static bool Recover(RegistryKey key)
    {
        var session = ReadSession(key);
        if (session is null) return true;
        using var owner = GetOwnedProcess(session.OwnerPid, session.OwnerStarted);
        if (owner is not null) return false;
        using var helper = GetOwnedProcess(session.HelperPid, session.HelperStarted);
        if (helper is not null && (!ProcessOwnership.MatchesExecutable(helper, Exe)
            || !Aether.StopProcess(helper, message => Trace.WriteLine(message))))
            throw new InvalidOperationException("Could not confirm and stop the journaled tun2socks process.");
        RemoveRoutes(session.Routes);
        key.DeleteValue("Session", throwOnMissingValue: false);
        return true;
    }

    private static void RemoveRoutes(IEnumerable<OwnedRoute> routes)
    {
        foreach (var route in routes.Reverse())
        {
            // A missing adapter is safer to skip than substituting the current default.
            var status = ConvertInterfaceGuidToLuid(route.AdapterId, out var luid);
            if (status is NotFound or InvalidParameter) continue; // Unknown interface GUID.
            if (status != 0) throw new Win32Exception(status);
            var row = ToRow(route, luid);
            status = GetIpForwardEntry2(ref row);
            if (status == NotFound) continue;
            if (status != 0) throw new Win32Exception(status);
            if (!route.Matches(row.Metric, row.Protocol, row.Origin, row.Age, Environment.TickCount64)) continue;
            // The kernel deletes by route key, not by age; concurrent exact replacements cannot be locked out.
            status = DeleteIpForwardEntry2(row);
            if (status != 0 && status != NotFound) throw new Win32Exception(status);
        }
    }
}
