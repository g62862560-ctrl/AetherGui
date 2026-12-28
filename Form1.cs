using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AetherGui;

public partial class Form1 : Form
{
    private const int StartupDelayMs = 1000; // pause before the automatic connect on startup
    private const int UpdateCheckDelayMs = 5000; // lets the window settle and an automatic connect start first
    private const string SettingsKey = @"Software\AetherGui";

    private readonly ConnectionService _connection = new();
    private Process? _process;
    private Task? _mixedProxy;
    private bool _connected;
    private int _droppedPreset = -1; // its last session dropped, so its next attempt scans fresh
    // "network" or "rescan": the connected session's monitor stops and the same protocol starts again, scanning fresh.
    private volatile string? _restart;
    private volatile bool _networkDirty; // set by Windows on any address change; checked against the saved signature
    private string? _lastReason; // why the last connection ended, shown under the buttons
    private bool _tunPrompting;
    private CoreOptions _coreOptions = new();
    private int[] _protocolIndexes = [-1, .. Aether.MenuPresetIndexes];
    private static readonly string[] ScanModes = ["turbo", "balanced"]; // saved as an index into this
    private Dictionary<int, int> _connectMs = []; // last connection time by preset; negative = failures in a row
    private Dictionary<int, ProtocolStat> _stats = []; // history shown in Core settings > Auto order
    private Aether.Updates? _updates; // the last successful check
    private readonly Queue<Func<CancellationToken, Task>> _firstSteps = new(); // before the Auto rotation; emptied once connected
    private List<NetworkRoute> _routes = []; // what worked on each network
    private bool _newNetwork; // gateways and server names that worked on the old network may be blocked on this one
    private readonly SniFeed _sniFeed;
    private readonly SniFeed _operatorFeed;
    private string _operatorId = ""; // the internet provider the user picked; Windows cannot tell it
    private List<Operator> OperatorList => Operators.Parse(_operatorFeed.PublishedNames?[0] ?? Operators.Bundled);
    private Operator? CurrentOperator => OperatorList.Find(o => o.Id == _operatorId);
    private readonly CancellationTokenSource _feedStop = new();

    public Form1()
    {
        // Read before the constructor can write default settings for a fresh install.
        using var startupSettings = Registry.CurrentUser.OpenSubKey(SettingsKey);
        var lastSeenVersion = startupSettings?.GetValue("LastSeenAppVersion") as string;
        var hadSettings = startupSettings?.GetValue("OrderVersion") is int;
        InitializeComponent();
        _sniFeed = new SniFeed(Log);
        _operatorFeed = new SniFeed(Log, cachePath: Operators.CachePath, url: Operators.Url, label: "Provider list",
            validate: text => { Operators.Parse(text); return [text]; });
        FillOperatorMenu(); // an empty submenu would not open
        chkRealDelayTest.Checked = Aether.RealDelayTest;
        chkRealDelayTest.CheckedChanged += (_, _) => Aether.RealDelayTest = chkRealDelayTest.Checked;
        cboScan.Items.AddRange(["Fast: first server that answers", "Balanced: tries a few, keeps the fastest"]);
        var savedProtocol = 0;
        string? savedMenuText = null;
        using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey))
        {
            chkStartup.Checked = key?.GetValue("AutoConnect") is 1;
            chkSysProxy.Checked = key?.GetValue("SetSystemProxy") is not 0; // on unless the user turns it off
            chkTun.Checked = key?.GetValue("TunMode") is 1 && TunMode.Available && TunMode.IsAdmin;
            if (!TunMode.Available)
            {
                chkTun.Enabled = false;
                chkTun.AccessibleDescription = "tun2socks.exe / wintun.dll not found beside the app.";
            }
            else chkTun.AccessibleDescription = "Needs administrator: Aether asks for elevation and reconnects when you turn this on.";
            chkPsiphon.Checked = key?.GetValue("RunPsiphon") is not 0; // on unless turned off, as before this option
            chkShareLan.Checked = key?.GetValue("ShareLan") is 1;
            chkDirectIran.Checked = key?.GetValue("DirectIran") is 1;
            chkShowLog.Checked = key?.GetValue("ShowActivity") is not 0; // on unless turned off
            savedProtocol = key?.GetValue("Protocol") is int i && i >= 0 && i <= Aether.Presets.Length ? i : 0;
            _stats = Aether.ParseStats(key?.GetValue("Stats") as string);
            savedMenuText = key?.GetValue("MenuOrder") as string;
            cboScan.SelectedIndex = key?.GetValue("Scan") is 1 ? 1 : 0;
            numTrySeconds.Value = key?.GetValue("TrySeconds") is int seconds && seconds >= numTrySeconds.Minimum && seconds <= numTrySeconds.Maximum
                ? Aether.MigrateTrySecs(seconds, key.GetValue("TryVersion") is 2) : Aether.DefaultTrySecs;
            if (key?.GetValue("TryVersion") is not 2)
            {
                SaveSetting("TrySeconds", (int)numTrySeconds.Value);
                SaveSetting("TryVersion", 2);
            }
            _connectMs = Aether.ParseConnectMs(key?.GetValue("ConnectMs") as string);
            // Before 1.0.40 one route was saved for all networks.
            _operatorId = key?.GetValue("Operator") as string ?? "";
            var oldSni = key?.GetValue("LastMasqueSni") as string ?? "";
            _routes = RouteMemory.Parse(key?.GetValue("Routes") as string
                ?? RouteMemory.Format([new("", key?.GetValue("LastProtocol") as string, oldSni, oldSni)]));
            if (key?.GetValue("OrderVersion") is not 6)
            {
                Aether.SavedOrder = []; // apply the new preferred order once
                SaveSetting("OrderVersion", 6);
            }
        }
        var autoOrder = Aether.AutoOrder(_connectMs, Aether.SavedOrder).Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        var savedMenu = Aether.ParseOrder(savedMenuText);
        var menuOrder = savedMenu.Length == Aether.Presets.Length
            ? savedMenu : [.. autoOrder, .. Aether.MenuPresetIndexes.Except(autoOrder)];
        Aether.SavedOrder = Aether.SortByStats(Aether.SavedOrder, _stats);
        _protocolIndexes = [-1, .. Aether.SortByStats(menuOrder, _stats)];
        cboProtocol.Items.Add("Auto (order in Core settings)");
        cboProtocol.Items.AddRange(_protocolIndexes.Skip(1).Select(i => (object)Aether.Presets[i].Label).ToArray());
        cboProtocol.SelectedIndex = Math.Max(0, Array.IndexOf(_protocolIndexes, savedProtocol - 1));
        try { _coreOptions = CoreOptions.Load(); }
        catch { chkStartup.Checked = false; Log("Could not load core settings. Review settings before connecting."); }
        cboProtocol.SelectedIndexChanged += (_, _) => SaveSetting("Protocol", _protocolIndexes[cboProtocol.SelectedIndex] + 1);
        cboScan.SelectedIndexChanged += (_, _) => SaveSetting("Scan", cboScan.SelectedIndex);
        numTrySeconds.ValueChanged += (_, _) => SaveSetting("TrySeconds", (int)numTrySeconds.Value);
        chkStartup.CheckedChanged += (_, _) => SaveSetting("AutoConnect", chkStartup.Checked);
        btnCopyLog.Click += (_, _) =>
        {
            if (txtMiniLog.TextLength == 0) return;
            try
            {
                Clipboard.SetText(Diagnostics.Redact(txtMiniLog.Text));
                btnCopyLog.Text = "Copied";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Log("Could not copy activity log: Windows clipboard is busy. Try again.");
            }
        };
        if (chkShowLog.Checked) ShowLog(true); // starts hidden
        // Restore after ShowLog so its initial height adjustment isn't added on every launch.
        if (startupSettings?.GetValue("WindowWidth") is int width && width > 0 &&
            startupSettings.GetValue("WindowHeight") is int height && height > 0 &&
            startupSettings.GetValue("WindowDpi") is int dpi && dpi > 0)
        {
            Size = RestoredSize(new Size(width, height), dpi, DeviceDpi, Screen.FromControl(this).WorkingArea.Size);
            if (startupSettings.GetValue("WindowMaximized") is 1) WindowState = FormWindowState.Maximized;
        }
        ResizeEnd += (_, _) => SaveWindowSize();
        FormClosed += (_, _) => SaveWindowSize();
        chkShowLog.CheckedChanged += (_, _) =>
        {
            SaveSetting("ShowActivity", chkShowLog.Checked);
            ShowLog(chkShowLog.Checked);
        };
        InitializeAppearance();
        chkDirectIran.CheckedChanged += (_, _) =>
        {
            SaveSetting("DirectIran", chkDirectIran.Checked);
            if (_connection.IsRunning) Log("Iranian sites direct: applies from the next connection.");
        };
        chkSysProxy.CheckedChanged += (_, _) =>
        {
            SaveSetting("SetSystemProxy", chkSysProxy.Checked);
            if (!chkSysProxy.Checked) SystemProxy.Disable();
            else if (_connected && _process is { HasExited: false }) SystemProxy.Enable();
        };
        chkTun.CheckedChanged += async (_, _) =>
        {
            if (_tunPrompting) return;
            TunMode.Enabled = chkTun.Checked;
            if (!chkTun.Checked) { TunMode.Disable(); return; }
            if (!TunMode.IsAdmin) { _tunPrompting = true; try { PromptTunElevation(); } finally { _tunPrompting = false; } return; }
            if (_connected && _process is { HasExited: false } && _connection.AttemptToken is { } ct)
            {
                try { await StartTunAsync(ct); }
                catch (OperationCanceledException) { }
            }
        };
        chkShareLan.Click += (_, _) =>
        {
            if (!chkShareLan.Checked && MessageBox.Show(this,
                    "Other devices on the same network will be able to use this PC's proxy. It has no password: anyone on " +
                    "that network can use it.\n\nTurn on sharing? It applies on the next connection.",
                    "Share proxy", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            chkShareLan.Checked = !chkShareLan.Checked;
            SaveSetting("ShareLan", chkShareLan.Checked);
            if (chkShareLan.Checked) Log("LAN sharing on: " + LanProxyText() + " (from the next connection).");
        };
        btnClearCache.Click += (_, _) =>
        {
            if (_connection.IsRunning) { Log("Disconnect before clearing the cache."); return; }
            Log($"Cleared {Aether.DeleteEntries(Aether.IsCacheEntry)} saved gateway/cache entries.");
        };
        btnResetIdentity.Click += (_, _) =>
        {
            if (_connection.IsRunning) { Log("Disconnect before resetting the WARP identity."); return; }
            if (MessageBox.Show(this, "This deletes the WARP accounts stored beside the app. A new one is registered on the next " +
                    "connect. A Zero Trust team sign-in must be done again. This cannot be undone.\n\nReset the WARP identity?",
                    "Reset WARP identity", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Log($"Deleted {Aether.DeleteEntries(Aether.IsIdentityFile)} WARP identity file(s).");
        };
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        chkPsiphon.CheckedChanged += (_, _) =>
        {
            SaveSetting("RunPsiphon", chkPsiphon.Checked);
            if (chkPsiphon.Checked) return;
            Psiphon.Kill();
            SystemProxy.Disable(); // the proxy Psiphon set is dead now
            if (chkSysProxy.Checked && _connected && _process is { HasExited: false }) SystemProxy.Enable();
        };
        Shown += async (_, _) =>
        {
            _ = ScheduleFeedChecksAsync(_sniFeed);
            _ = ScheduleFeedChecksAsync(_operatorFeed);
            var current = Aether.AppVersion;
            if (ReleaseNotes.ShouldShow(current, lastSeenVersion, hadSettings)) ShowReleaseNotes();
            if (IsDisposed || Disposing) return;
            if (Aether.ParseVersion(lastSeenVersion) is not { } previous || current > previous)
                SaveSetting("LastSeenAppVersion", current.ToString());
            _ = CheckUpdatesQuietlyAsync(UpdateCheckDelayMs);
            // Restarted as admin for TUN: resume the connection the user had running.
            if (TunMode.ElevatedForTun)
            {
                Log("Administrator rights granted; reconnecting to start the TUN.");
                await Task.Delay(StartupDelayMs);
                if (!_connection.IsRunning && btnConnect.Enabled) btnConnect_Click(null, EventArgs.Empty);
                return;
            }
            if (!chkStartup.Checked) return;
            Log($"Auto-connecting in {StartupDelayMs / 1000}s...");
            await Task.Delay(StartupDelayMs);
            if (chkStartup.Checked && !_connection.IsRunning && btnConnect.Enabled) btnConnect_Click(null, EventArgs.Empty); // not while a core update installs
        };
        FormClosing += (_, _) => { _feedStop.Cancel(); NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; _connection.Disconnect(); TunMode.Disable(); KillProcess(); Psiphon.Kill(); SystemProxy.Disable(); };
    }

    private static readonly Bitmap PsiphonIcon = new(typeof(Form1).Assembly.GetManifestResourceStream("psiphon.png")!);

    // Psiphon presets get Psiphon's logo; every item is indented the same so the names line up.
    private void DrawProtocolItem(object? sender, DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index < 0) return;
        var text = cboProtocol.GetItemText(cboProtocol.Items[e.Index]) ?? "";
        int size = e.Bounds.Height - 2, x = e.Bounds.X + 2;
        if (text.Contains("Psiphon")) e.Graphics.DrawImage(PsiphonIcon, x, e.Bounds.Y + 1, size, size);
        var textBounds = Rectangle.FromLTRB(x + size + 4, e.Bounds.Top, e.Bounds.Right, e.Bounds.Bottom);
        TextRenderer.DrawText(e.Graphics, text, e.Font, textBounds, e.ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        e.DrawFocusRectangle();
    }

    // The status bar identifies the stable local endpoint applications should use.
    private void UpdateProxyInfo()
    {
        if (IsDisposed || Disposing) return;
        lblProxyInfo.Text = $"Local proxy: 127.0.0.1:{Aether.ProxyPort}";
        lblProxyInfo.ToolTipText = "HTTP and SOCKS5 are multiplexed on this local port. The proxy is available while connected.";
    }

    internal static Size RestoredSize(Size saved, int savedDpi, int dpi, Size workArea) => new(
        (int)Math.Min(workArea.Width, Math.Round(saved.Width * (double)dpi / savedDpi)),
        (int)Math.Min(workArea.Height, Math.Round(saved.Height * (double)dpi / savedDpi)));

    private void SaveWindowSize()
    {
        var size = WindowState == FormWindowState.Normal ? Size : RestoreBounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
        key.SetValue("WindowWidth", size.Width);
        key.SetValue("WindowHeight", size.Height);
        key.SetValue("WindowDpi", DeviceDpi);
        if (WindowState != FormWindowState.Minimized)
            key.SetValue("WindowMaximized", WindowState == FormWindowState.Maximized ? 1 : 0);
    }

    private const int MinLogHeight = 140, WideWindow = 760; // at 100% scaling
    private bool WideLayout => connectionCard.Width >= LogicalToDeviceUnits(WideWindow);

    // The log takes the space left under the controls, or the right side of a wide window at full height.
    private void FitLog()
    {
        if (!chkShowLog.Checked || WindowState == FormWindowState.Minimized) return;
        var wide = WideLayout;
        if (shell.GetColumn(logPanel) != (wide ? 1 : 0))
        {
            shell.SuspendLayout();
            shell.ColumnStyles[0].Width = wide ? 45 : 100;
            shell.ColumnStyles[1].Width = wide ? 55 : 0;
            logPanel.Margin = wide ? new Padding(LogicalToDeviceUnits(12), 0, 0, 0) : Padding.Empty;
            shell.SetCellPosition(logPanel, wide ? new TableLayoutPanelCellPosition(1, 0) : new TableLayoutPanelCellPosition(0, 1));
            shell.ResumeLayout(true);
        }
        FitLogHeight();
    }

    private void FitLogHeight()
    {
        var free = connectionCard.ClientSize.Height - shell.Padding.Vertical - (shell.GetColumn(logPanel) == 1 ? 0 : controlLayout.Height);
        logPanel.Height = Math.Max(LogicalToDeviceUnits(MinLogHeight), free);
    }

    private void ShowLog(bool show)
    {
        int delta = LogicalToDeviceUnits(MinLogHeight);
        logPanel.Visible = txtMiniLog.Visible = btnCopyLog.Visible = show;
        if (!show)
        {
            btnCopyLog.Text = "Copy log";
            // The controls take the whole width again.
            shell.ColumnStyles[0].Width = 100;
            shell.ColumnStyles[1].Width = 0;
            shell.SetCellPosition(logPanel, new TableLayoutPanelCellPosition(0, 1));
        }
        FitLog();
        if (WindowState != FormWindowState.Normal || WideLayout) return;
        var area = Screen.FromControl(this).WorkingArea;
        Height = Math.Min(Height + (show ? delta : -delta), area.Height);
        if (Visible && Bottom > area.Bottom) Top = area.Bottom - Height;
    }

    private static void SaveSetting(string name, bool value) => SaveSetting(name, value ? 1 : 0);

    private static void SaveSetting(string name, object value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
        key.SetValue(name, value);
    }

    private void SaveRoutes(List<NetworkRoute> routes)
    {
        _routes = routes;
        SaveSetting("Routes", RouteMemory.Format(routes));
    }

    private async void btnConnect_Click(object? sender, EventArgs e)
    {
        if (_connection.IsRunning) { _connection.Disconnect(); return; }
        btnConnect.Text = "Disconnect";
        btnConnect.AccessibleName = "Disconnect";
        btnCoreSettings.Enabled = btnReset.Enabled = cboProtocol.Enabled = cboScan.Enabled = numTrySeconds.Enabled = chkRealDelayTest.Enabled = btnUpdates.Enabled = btnClearCache.Enabled = btnResetIdentity.Enabled = chkShareLan.Enabled = false;
        btnNextProtocol.Enabled = true;
        btnCoreInput.Enabled = true;
        var chosen = _protocolIndexes[cboProtocol.SelectedIndex];
        var scan = ScanModes[cboScan.SelectedIndex];
        var startupSeconds = _coreOptions.IsConfigured ? _coreOptions.StartupSeconds : (int)numTrySeconds.Value;
        Aether.DirectIran = chkDirectIran.Checked && !chkTun.Checked;
        if (chkDirectIran.Checked && chkTun.Checked) Log("Iranian sites direct is off in TUN mode: those connections would loop back into the tunnel.");
        try
        {
            StartWatchdog();
            var triedSnis = new Dictionary<Preset, HashSet<string>>();
            Task Connect(Preset p, bool once, CancellationToken ct)
            {
                if (!triedSnis.TryGetValue(p, out var tried)) triedSnis[p] = tried = [];
                return ConnectAndMonitorAsync(p, scan, startupSeconds, tried, chosen < 0, once, ct);
            }
            string? planned = null;
            // Start with what worked on this network, at connect and again whenever the network changes.
            async Task PlanAsync(int current, CancellationToken ct)
            {
                await WaitForNetworkAsync(ct);
                var network = Aether.NetworkSignature();
                if (network.Length == 0 || network == planned) return;
                planned = network;
                _firstSteps.Clear();
                triedSnis.Clear();
                // The core's remembered gateways belong to the network that connected last.
                if (_routes.Count > 0 && _routes[0].Network is { Length: > 0 } last && last != network) _newNetwork = true;
                var route = RouteMemory.Find(_routes, network);
                var enabled = current < 0 ? Aether.AutoOrder(_connectMs, Aether.SavedOrder) : [Aether.Presets[current]];
                var saved = Aether.ResumePreset(route.Protocol, route.Sni, enabled, _coreOptions, _sniFeed.PublishedNames);
                foreach (var p in current < 0 ? Operators.Plan(saved, enabled, CurrentOperator) : saved is null ? [] : [saved])
                    _firstSteps.Enqueue(p == saved ? ct => ResumeAsync(p, route.Sni, network, scan, ct) : ct => Connect(p, true, ct));
            }
            _firstSteps.Clear();
            await _connection.RunAsync(chosen, (p, ct) => Connect(p, false, ct),
                PrepareConnectionAsync, () => Aether.AutoOrder(_connectMs, Aether.SavedOrder),
                next =>
                {
                    KillProcess();
                    Log($"Next protocol: {(next < 0 ? "Auto order" : Aether.Presets[next].Name)}.");
                }, _firstSteps, PlanAsync);
        }
        catch (Exception ex) { Log($"Connection loop stopped ({ex.GetType().Name}): {ex.Message}"); }
        finally
        {
            KillProcess();
            if (_mixedProxy is { } proxy)
            {
                if (!IsDisposed && !Disposing) btnConnect.Enabled = false;
                try { await proxy; }
                catch (Exception ex) { Log($"Local proxy stopped ({ex.GetType().Name})."); }
                _mixedProxy = null;
            }
            if (!IsDisposed && !Disposing)
            {
                SetStatus("Disconnected", Palette.Disconnected);
                statCards.Visible = exitPanel.Visible = false;
                ShowLastReason();
                _exitInfo = null;
                UpdateProxyInfo();
                btnCoreSettings.Enabled = btnReset.Enabled = cboProtocol.Enabled = cboScan.Enabled = numTrySeconds.Enabled = chkRealDelayTest.Enabled = btnUpdates.Enabled = btnClearCache.Enabled = btnResetIdentity.Enabled = chkShareLan.Enabled = true;
                btnNextProtocol.Enabled = btnCoreInput.Enabled = false;
                btnConnect.Enabled = true;
                btnConnect.Text = "Connect";
                btnConnect.AccessibleName = "Connect securely";
            }
        }
    }

    // Forget the learned speeds and the saved order, go back to Auto, then connect.
    private void btnReset_Click(object? sender, EventArgs e)
    {
        if (_connection.IsRunning) return;
        _connectMs.Clear();
        SaveRoutes([]);
        Aether.SavedOrder = [];
        var auto = Aether.AutoOrder(_connectMs).Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        RefreshProtocolMenu([.. auto, .. Aether.MenuPresetIndexes.Except(auto)]);
        cboProtocol.SelectedIndex = 0; // back to Auto
        SaveSetting("ConnectMs", "");
        btnConnect_Click(null, EventArgs.Empty);
    }

    private void btnNextProtocol_Click(object? sender, EventArgs e) => _connection.Next();

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _networkDirty = true;

    private string LanProxyText() => Aether.LanAddresses() is { Count: > 0 } ips
        ? string.Join(", ", ips.Select(ip => $"{ip}:{Aether.ProxyPort}")) + " (HTTP + SOCKS5)"
        : "no local network address found";

    private void ShowLastReason()
    {
        lblLastReason.Text = _lastReason is null ? "" : $"Last disconnect: {_lastReason}";
        lblLastReason.Visible = _lastReason is not null && !_connected;
    }

    private void ShowHistory(int index)
    {
        var st = _stats[index];
        SetStat(statHistory, $"{st.Ok * 100 / st.Tries}% success · {st.AvgMs / 1000.0:0.0}s avg · {st.Ok}/{st.Tries} tries", Palette.MutedText);
    }

    private async Task PingTestAsync()
    {
        if (!_connected || _connection.AttemptToken is not { } ct) return;
        SetStat(statPing, "testing", Palette.MutedText);
        try
        {
            var ms = await Aether.PingAsync(ct, slow: true);
            SetStat(statPing, ms is null ? "timeout" : $"{ms} ms", PingColor(ms));
        }
        catch (OperationCanceledException) { }
    }

    private void NewScan()
    {
        if (!_connected) return;
        _restart = "rescan";
        Log("New scan requested.", Palette.Connecting);
    }

    // Offline: wait instead of spending protocols on a network that is not there.
    private async Task WaitForNetworkAsync(CancellationToken ct)
    {
        if (Aether.NetworkSignature().Length != 0) return;
        SetStatus("Waiting for network", Palette.Connecting);
        Log("No network; waiting for it to come back...", Palette.Connecting);
        while (Aether.NetworkSignature().Length == 0) await Task.Delay(2000, ct);
    }

    // True once the physical network differs from the one the session connected on.
    private bool NetworkChanged(string connectedOn)
    {
        if (!_networkDirty) return false;
        _networkDirty = false;
        var now = Aether.NetworkSignature();
        return now.Length != 0 && now != connectedOn;
    }

    // Filled when opened: the list may have been updated since the start.
    private void FillOperatorMenu()
    {
        mnuOperator.DropDownItems.Clear();
        mnuOperator.DropDown.BackColor = AppearanceBackground;
        foreach (var (id, name) in OperatorList.Select(o => (o.Id, o.Name)).Prepend(("", "Auto (learns after first connect)")))
        {
            var item = new ToolStripMenuItem(name.Replace("&", "&&")) { Checked = id == (CurrentOperator?.Id ?? ""), ForeColor = mnuOperator.ForeColor };
            item.Click += (_, _) => { _operatorId = id; SaveSetting("Operator", id); };
            mnuOperator.DropDownItems.Add(item);
        }
    }

    private async Task ScheduleFeedChecksAsync(SniFeed feed)
    {
        await feed.CheckAsync(token: _feedStop.Token);
        while (!_feedStop.IsCancellationRequested)
        {
            var delay = feed.NextCheck;
            if (delay == TimeSpan.Zero) delay = TimeSpan.FromHours(6);
            try { await Task.Delay(delay, _feedStop.Token); }
            catch (OperationCanceledException) { return; }
            await feed.CheckAsync(_connected, _feedStop.Token);
        }
    }

    private async Task<bool> PrepareConnectionAsync(CancellationToken ct)
    {
        SetStatus("Preparing connection...", Palette.Connecting);
        if (!await Aether.EnsureInstalledAsync(Log, ct)) return false;
        ct.ThrowIfCancellationRequested();
        try
        {
            _mixedProxy = MixedProxy.Start(Aether.ProxyPort, ct, chkShareLan.Checked);
            if (chkShareLan.Checked) Log("Sharing the proxy on the local network: " + LanProxyText() + ". It has no password.", Palette.Connecting);
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            Log($"Port {Aether.ProxyPort} is in use. Pick another in Core settings.");
            return false;
        }
    }

    // Returns when the preset fails to connect within the timeout, or after a connected session drops.
    private async Task ResumeAsync(Preset p, string savedSni, string network, string scan, CancellationToken ct)
    {
        var sni = savedSni.Length == 0 ? null : savedSni;
        while (true)
        {
            await WaitForNetworkAsync(ct);
            if (Aether.NetworkSignature() != network) return; // another network: its own route comes next
            Log($"Trying saved route: {p.Name} {sni} ({Aether.ResumeSeconds}s).", Palette.Connecting);
            var result = await ConnectAttemptAsync(p, scan, Aether.ResumeSeconds, ct, sni, true, "Saved route");
            ct.ThrowIfCancellationRequested();
            if (result == AttemptResult.Offline) continue;
            if (result == AttemptResult.Failed && Aether.NetworkSignature() == network)
            {
                SaveRoutes(RouteMemory.Failed(_routes, network));
                _droppedPreset = Array.IndexOf(Aether.Presets, p);
                Log("Saved route failed. Starting a fresh search.", Palette.Connecting);
            }
            return;
        }
    }

    private async Task ConnectAndMonitorAsync(Preset p, string scan, int startupSeconds, HashSet<string> tried, bool auto, bool once, CancellationToken ct)
    {
        var runs = Aether.SniAttempts(p, _coreOptions, Operators.Names(RouteMemory.Find(_routes, Aether.NetworkSignature()).Names, CurrentOperator), tried, _sniFeed.PublishedNames, auto);
        var autoSni = auto && runs[0] is not null;
        if (once) runs = [runs[0]];
        await WaitForNetworkAsync(ct);
        var network = Aether.NetworkSignature();
        for (var i = 0; i < runs.Count;)
        {
            ct.ThrowIfCancellationRequested();
            await WaitForNetworkAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (Aether.NetworkSignature() is { Length: > 0 } now && now != network)
            {
                if (!once) _connection.Retry = p; // after the new network's own route
                return;
            }
            var sni = runs[i];
            var seconds = autoSni || once ? Aether.AutoSniSeconds(startupSeconds) : startupSeconds;
            if (sni is not null) Log($"{p.Name}: SNI {sni} ({i + 1}/{runs.Count}, {seconds}s).", Palette.Connecting);
            var result = await ConnectAttemptAsync(p, scan, seconds, ct, sni, autoSni || once,
                once ? "First choice" : autoSni ? $"SNI {i + 1}/{runs.Count}" : null);
            ct.ThrowIfCancellationRequested();
            if (result == AttemptResult.Offline) continue;
            if (result != AttemptResult.Failed || sni is null) return;
            tried.UnionWith(sni.Split(','));
            i++;
        }
    }

    private enum AttemptResult { Done, Failed, Offline }

    private async Task<AttemptResult> ConnectAttemptAsync(Preset p, string scan, int startupSeconds, CancellationToken ct,
        string? activeSni, bool strictDeadline, string? attempt)
    {
        ct.ThrowIfCancellationRequested();
        Log($"Trying {p.Name}...");
        SetStatus($"Connecting: {p.Name}", Palette.Connecting, staged: true);
        ShowStage(ConnectionStage.Starting, "Starting core...");
        exitPanel.Visible = false;
        _exitInfo = null;
        if (_process is not null)
        {
            KillProcess();
            if (_process is not null)
                throw new InvalidOperationException("Previous core has not exited; reconnect blocked.");
        }
        if (Aether.BusyCorePort(p) is int busyPort)
        {
            Log($"Core port {busyPort} is in use. Close the other app before reconnecting.", Palette.Disconnected);
            _connection.Disconnect();
            ct.ThrowIfCancellationRequested();
        }
        var readyMarker = Aether.ReadyMarker(p);
        bool coreReady = readyMarker is null, dropped = false;
        var masqueValidated = false;
        var gatewaySelected = false;
        int? torProgress = null;
        var workingSni = activeSni?.Split(',')[0]; // the core leads with the first name
        // Remembered gateways failed twice in a row or dropped here: scan for a new one instead of retrying them.
        var presetIndex = Array.IndexOf(Aether.Presets, p);
        var freshScan = _newNetwork || _droppedPreset == presetIndex || Aether.NeedsFreshScan(_connectMs.GetValueOrDefault(presetIndex));
        var proc = _process = Aether.Start(p, line =>
        {
            if (!coreReady && line.Contains(readyMarker!)) coreReady = true;
            if (!masqueValidated && Aether.MasqueTunnelValidated(line)) masqueValidated = true;
            if (line.Contains("selected MASQUE gateway")) gatewaySelected = true;
            if (!coreReady && Aether.TorBootstrapProgress(line) is int percent) torProgress = percent;
            if (Aether.SwitchedSni(line) is { } switched) workingSni = switched;
            if (_connected && Aether.IsTunnelDrop(line)) dropped = true;
            Log(line);
        }, _coreOptions, scan, freshScan, activeSni);
        if (proc is null) return AttemptResult.Failed;

        var took = Stopwatch.StartNew();
        var realDelayTest = Aether.RealDelayTest;
        var probeBeforeConnect = activeSni is not null || strictDeadline;
        var stage = ConnectionStage.Searching;
        void RefreshStage()
        {
            if (ct.IsCancellationRequested || IsDisposed || Disposing) return;
            if (stage < ConnectionStage.Tunnel && masqueValidated) stage = ConnectionStage.Tunnel;
            if (stage < ConnectionStage.Gateway && gatewaySelected) stage = ConnectionStage.Gateway;
            var detail = stage switch
            {
                _ when torProgress is int percent && percent < 100 && !coreReady => $"Tor bootstrap: {percent}%",
                ConnectionStage.Internet => "Testing internet access",
                ConnectionStage.Proxy when activeSni is not null && !masqueValidated => "Validating tunnel",
                ConnectionStage.Proxy or ConnectionStage.Tunnel when !coreReady =>
                    readyMarker == "psiphon is ready" ? "Waiting for Psiphon" : "Waiting for Tor",
                ConnectionStage.Proxy => "Local proxy ready",
                ConnectionStage.Tunnel => "Tunnel ready, waiting for proxy",
                ConnectionStage.Gateway => "Gateway found, opening tunnel",
                _ => Aether.UsesMasque(p) ? "Finding a gateway" : "Opening tunnel"
            };
            var elapsed = (int)took.Elapsed.TotalSeconds;
            var time = strictDeadline ? $"{elapsed}s / {startupSeconds}s" : $"{elapsed}s";
            ShowStage(stage, $"{(attempt is null ? "" : attempt + " · ")}{detail} · {time}");
        }
        // Only the elapsed time ticks. The bar advances on core output and readiness checks.
        RefreshStage();
        bool connected;
        int? ms;
        using (var ticker = new System.Windows.Forms.Timer { Interval = 1000 })
        {
            ticker.Tick += (_, _) => RefreshStage();
            ticker.Start();
            (connected, ms) = await Aether.WaitConnectedAsync(proc, startupSeconds, ct, realDelayTest, () => coreReady,
                activeSni is null ? null : startupSeconds * 1000, () => masqueValidated,
                probeBeforeConnect ? token => FirstPingFailedAsync(token, requireInternet: true) : null, strictDeadline,
                next => { stage = next; RefreshStage(); });
        }
        var index = presetIndex;
        var stat = _stats.GetValueOrDefault(index) ?? new ProtocolStat(); // before this try
        var msBefore = _connectMs.GetValueOrDefault(index);
        RecordTry(index, stat.After(connected, took.ElapsedMilliseconds), connected ? (int)took.ElapsedMilliseconds : -1);
        if (!connected)
        {
            if (Aether.NetworkSignature().Length == 0)
            {
                Log($"{p.Name}: network outage interrupted this attempt; retrying.", Palette.Connecting);
                KillProcess();
                return AttemptResult.Offline;
            }
            Log(proc.HasExited ? $"{p.Name}: process exited." : $"{p.Name}: no internet, switching.");
            SetStatus("Preparing next attempt...", Palette.Connecting);
            KillProcess();
            return AttemptResult.Failed;
        }

        ct.ThrowIfCancellationRequested();
        if (chkSysProxy.Checked) SystemProxy.Enable();
        if (chkTun.Checked)
        {
            ShowStage(ConnectionStage.Tun, "Configuring TUN adapter and routes...");
            await StartTunAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        _connected = true;
        _firstSteps.Clear();
        _ = _sniFeed.CheckAsync(connected: true, token: _feedStop.Token);
        _ = _operatorFeed.CheckAsync(connected: true, token: _feedStop.Token);
        _ = CheckUpdatesQuietlyAsync(0); // GitHub may be reachable only through the tunnel
        if (workingSni is not null) Log($"{p.Name}: server name {workingSni} connected.", Palette.Connected);
        var network = Aether.NetworkSignature();
        void RememberRoute() => SaveRoutes(RouteMemory.Connected(_routes, network, p.Name, activeSni is null ? "" : workingSni ?? ""));
        if (probeBeforeConnect || realDelayTest) RememberRoute();
        _droppedPreset = -1;
        _newNetwork = false;
        _restart = null;
        _lastReason = null;
        ShowLastReason();
        _networkDirty = false;
        var slow = Aether.IsSlowRoute(p);
        SetStatus($"Connected: {p.Name}", Palette.Connected);
        var (verdict, verdictColor) = CoreSettingsForm.Verdict(_stats[index]);
        ShowHistory(index);
        if (!probeBeforeConnect || realDelayTest) SetStat(statPing, "-", Palette.MutedText);
        statCards.Visible = true;
        Log($"{p.Name} on this device: {_stats[index].Summary}.", verdictColor);
        Log(realDelayTest
            ? $"Connected via {p.Name} in {took.Elapsed.TotalSeconds:0.0}s, delay {ms} ms."
            : $"Connected via {p.Name} in {took.Elapsed.TotalSeconds:0.0}s; local proxy ready{(probeBeforeConnect ? "" : ", internet not tested")}.");
        // The core's own psiphon modes already run Psiphon; a second one on top only slows it down.
        if (chkPsiphon.Checked && !p.Args.Contains("psiphon")) _ = StartPsiphonAsync(ct); // a download must not hold up the connection monitor below
        var noInternet = false;
        if (!realDelayTest)
        {
            UpdateProxyInfo();
            // One check right after connecting: an open local proxy alone does not prove the tunnel works.
            Task<bool>? firstPing = probeBeforeConnect ? null : FirstPingFailedAsync(ct, onSuccess: RememberRoute);
            while (!proc.HasExited)
            {
                await Task.Delay(1000, ct);
                if (NetworkChanged(network)) _restart = "network";
                if (_restart is not null) break;
                if (firstPing is { IsCompleted: true } && !dropped)
                {
                    noInternet = await firstPing;
                    firstPing = null;
                    if (noInternet)
                    {
                        _connectMs[index] = msBefore; // keep counting failures in a row
                        RecordTry(index, stat.After(false, 0), -1); // replaces the success recorded above
                        ShowHistory(index);
                        if (_protocolIndexes[cboProtocol.SelectedIndex] < 0) break;
                        // The user picked this protocol: keep it, but say that it carries nothing.
                        noInternet = false;
                        Log($"{p.Name}: no internet through the tunnel. Pick another protocol or Auto.", Palette.Disconnected);
                    }
                }
                if (!dropped) continue;
                // The core reconnects on its own, but a Psiphon exit may never print "ready" again,
                // so only a passing light check proves the tunnel is back.
                SetStatus($"Reconnecting: {p.Name}", Palette.Connecting);
                Log($"{p.Name}: tunnel dropped; waiting for the core to reconnect...", Palette.Connecting);
                var deadline = DateTime.UtcNow.AddSeconds(60);
                var back = false;
                while (!back && _restart is null && !proc.HasExited && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(5000, ct);
                    if (NetworkChanged(network)) { _restart = "network"; break; }
                    // Offline time does not count: the core cannot reconnect without a network.
                    if (Aether.NetworkSignature().Length == 0) { deadline = DateTime.UtcNow.AddSeconds(60); continue; }
                    back = await Aether.PingAsync(ct, slow) is not null;
                }
                if (_restart is not null) break;
                if (!back) break;
                dropped = false;
                firstPing = null; // the check that ended the drop already proved the tunnel
                SetStatus($"Connected: {p.Name}", Palette.Connected);
                Log($"{p.Name}: tunnel is back.", Palette.Connected);
            }
        }
        else
        {
            // Slow routes (Psiphon, Tor) get more patience: more failures and a longer timeout before a drop.
            for (int fails = 0; fails < (slow ? 5 : 2);)
            {
                UpdateProxyInfo();
                SetStat(statPing, ms is null ? "timeout" : $"{ms} ms", PingColor(ms));
                for (var i = 0; i < (slow ? 8 : 5) && _restart is null; i++)
                {
                    await Task.Delay(1000, ct);
                    if (NetworkChanged(network)) _restart = "network";
                }
                if (proc.HasExited || _restart is not null) break;
                ms = await Aether.PingAsync(ct, slow);
                // A failure while offline is the network's, not the tunnel's.
                fails = ms is null && Aether.NetworkSignature().Length != 0 ? fails + 1 : 0;
            }
        }
        _droppedPreset = presetIndex;
        if (_restart is { } restart)
        {
            _restart = null;
            _connection.Retry = p;
            if (restart == "network")
            {
                _lastReason = "The network changed";
                _newNetwork = true;
                Log("New network: starting with what worked there before, if anything did.", Palette.Connecting);
            }
            Log($"{p.Name}: {(restart == "network" ? "network changed" : "new scan")}; reconnecting with a fresh scan.", Palette.Connecting);
        }
        else
        {
            _lastReason = proc.HasExited ? "The core stopped"
                : noInternet ? $"{p.Name} had no internet"
                : realDelayTest ? "The delay test failed repeatedly" : "The tunnel dropped and did not come back";
            Log($"{p.Name}: connection lost, switching.");
        }
        KillProcess();
        ShowLastReason();
        return AttemptResult.Done;
    }

    private void RecordTry(int index, ProtocolStat stat, int connectMs)
    {
        _connectMs[index] = Aether.NextConnectMs(_connectMs.GetValueOrDefault(index), connectMs);
        SaveSetting("ConnectMs", Aether.FormatConnectMs(_connectMs));
        _stats[index] = stat;
        SaveSetting("Stats", Aether.FormatStats(_stats));
        var order = Aether.AutoOrder(_connectMs, Aether.SavedOrder).Select(x => Array.IndexOf(Aether.Presets, x)).ToArray();
        Aether.SavedOrder = Aether.Rerank(order, _connectMs, index);
        // Both lists follow the history: what worked on top, what only failed at the bottom.
        Aether.SavedOrder = Aether.SortByStats(Aether.SavedOrder, _stats);
        RefreshProtocolMenu(Aether.SortByStats(_protocolIndexes.Skip(1), _stats));
    }

    // The automatic ping after connecting, tried twice. True only when the tunnel itself carries nothing:
    // a missing network or a restart is not the protocol's failure.
    private async Task<bool> FirstPingFailedAsync(CancellationToken ct, bool requireInternet = false, Action? onSuccess = null)
    {
        SetStat(statPing, "testing", Palette.MutedText);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                if (i > 0) await Task.Delay(3000, ct);
                if (await Aether.PingAsync(ct, slow: true) is not { } ms) continue;
                ct.ThrowIfCancellationRequested();
                onSuccess?.Invoke();
                SetStat(statPing, $"{ms} ms", PingColor(ms));
                return false;
            }
            SetStat(statPing, "timeout", PingColor(null));
            return requireInternet || (_restart is null && Aether.NetworkSignature().Length != 0);
        }
        catch (OperationCanceledException) { return false; }
    }

    private bool _psiphonStarting;

    // Opens psiphon3.exe from beside this exe once per connection, downloading it first if missing; skipped if already running.
    private async Task StartPsiphonAsync(CancellationToken ct)
    {
        if (_psiphonStarting || Process.GetProcessesByName("psiphon3").Length > 0) return;
        _psiphonStarting = true;
        try
        {
            if (!await Psiphon.EnsureDownloadedAsync(Log, ct) || ct.IsCancellationRequested) return;
        }
        catch (OperationCanceledException) { return; }
        finally { _psiphonStarting = false; }
        Log(Psiphon.ExternalCountryNotice);
        var exe = Psiphon.Exe;
        // Psiphon reads its Upstream Proxy setting from here at startup: point it at our HTTP port.
        using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Psiphon3"))
        {
            key.SetValue("SSHParentProxyHost", "127.0.0.1");
            key.SetValue("SSHParentProxyPort", Aether.ProxyPort);
            key.SetValue("SSHParentProxySkip", 0);
        }
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory }); }
        catch (Exception ex) { Log($"psiphon3: {ex.Message}"); }
    }

    private bool _watchdogStarted;

    // If this GUI crashes or is killed, the watchdogs stop aether and clear the system proxy (two independent layers).
    private void StartWatchdog()
    {
        if (_watchdogStarted) return;
        _watchdogStarted = true;
        var args = $"--watchdog {Environment.ProcessId}";
        if (_process is { HasExited: false }) args += $" {_process.Id}";
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { CreateNoWindow = true, UseShellExecute = false });
        SystemProxy.StartIndependentGuard(Environment.ProcessId);
    }

    private async Task StartTunAsync(CancellationToken ct)
    {
        chkTun.Enabled = false;
        Log("Configuring TUN adapter and routes...");
        try { await TunMode.EnableAsync(Aether.ProxyPort, Log, ct); }
        finally { if (!IsDisposed && !Disposing) chkTun.Enabled = TunMode.Available; }
    }

    private void KillProcess()
    {
        _connected = false;
        TunMode.Disable(); // drop the TUN default route before the proxy it points at dies
        SystemProxy.Disable(); // never leave the system pointing at a dead proxy
        if (_process is null || !Aether.StopProcess(_process, message => Log(message))) return;
        _process.Dispose();
        _process = null;
    }

    // TUN needs elevation, so ask once and come back as administrator to resume the connection.
    private void PromptTunElevation()
    {
        chkTun.Checked = false; // stays off here; the elevated copy reads the saved setting
        if (MessageBox.Show(this, "TUN mode needs administrator rights.\n\nRestart Aether as administrator and reconnect?", "TUN mode",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) { SaveSetting("TunMode", 0); return; }
        SaveSetting("TunMode", 1);
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--tun") { UseShellExecute = true, Verb = "runas" }); }
        catch { SaveSetting("TunMode", 0); return; } // UAC declined
        Application.Exit();
    }

    private void ShowCoreSettings()
    {
        if (_connection.IsRunning) return;
        using var dialog = new CoreSettingsForm(_coreOptions, _connectMs, _protocolIndexes.Skip(1).ToArray(), _stats, _sniFeed.Names);
        dialog.OrderChanged += (menu, auto) => { Aether.SavedOrder = auto; RefreshProtocolMenu(menu); };
        StyleControls(dialog);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _coreOptions = dialog.Options;
            RefreshProtocolMenu(dialog.MenuOrder);
        }
    }

    // Keep the main list in the same order the user set in Core settings > Auto order.
    private void RefreshProtocolMenu(int[]? menuOrder = null)
    {
        var selected = cboProtocol.SelectedIndex >= 0 && cboProtocol.SelectedIndex < _protocolIndexes.Length
            ? _protocolIndexes[cboProtocol.SelectedIndex] : -1;
        var order = (menuOrder ?? _protocolIndexes.Skip(1).ToArray()).Where(i => i >= 0 && i < Aether.Presets.Length).Distinct().ToList();
        order.AddRange(Aether.MenuPresetIndexes.Except(order));
        _protocolIndexes = [-1, .. order];
        cboProtocol.Items.Clear();
        cboProtocol.Items.Add("Auto (order in Core settings)");
        cboProtocol.Items.AddRange(_protocolIndexes.Skip(1).Select(i => (object)Aether.Presets[i].Label).ToArray());
        cboProtocol.SelectedIndex = Math.Max(0, Array.IndexOf(_protocolIndexes, selected));
        SaveSetting("MenuOrder", string.Join(",", order));
    }

    private void ShowReleaseNotes()
    {
        var version = Aether.AppVersion;
        var notes = ReleaseNotes.ForVersion(version);
        if (notes.Length > 0)
            MessageBox.Show(this, notes, $"تازه‌های نسخهٔ {version}", MessageBoxButtons.OK, MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1, MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading);
    }

    // At startup, and again once connected if that failed: shows the menu bar notice, never a dialog.
    private async Task CheckUpdatesQuietlyAsync(int delayMs)
    {
        if (_updates is not null) return;
        try
        {
            await Task.Delay(delayMs, _feedStop.Token);
            var found = await Aether.CheckUpdatesAsync(_feedStop.Token, tunneled: _connected);
            if (IsDisposed || _updates is not null) return;
            ShowUpdateNotice(found);
            if (found.Notice is { } text) Log($"{text} is available. Click it in the menu bar.", Color.Blue);
        }
        catch (Exception) { } // offline or blocked: the next connect or launch tries again
    }

    internal void ShowUpdateNotice(Aether.Updates found)
    {
        _updates = found;
        btnUpdateNotice.Available = found.Notice is not null;
        btnUpdateNotice.Text = found.Notice;
        btnUpdateNotice.ToolTipText = btnUpdateNotice.AccessibleName = found.Notice is { } text ? $"{text} is available. Click to get it." : null;
    }

    private async Task CheckUpdatesAsync()
    {
        Log("Checking for updates...");
        Aether.Updates u;
        try { u = await Aether.CheckUpdatesAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            Log($"Update check failed: {ex.Message}");
            MessageBox.Show(this, $"Could not check for updates.\n\n{ex.Message}", "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (IsDisposed) return;
        ShowUpdateNotice(u);
        await OfferUpdatesAsync(u);
    }

    // The core is replaced only while disconnected, since a running aether.exe cannot be overwritten.
    private async Task OfferUpdatesAsync(Aether.Updates u)
    {
        if (u.GuiNewer)
        {
            Log($"AetherGui {u.LatestGui} is available (you have {Aether.AppVersion}).", Color.Blue);
            if (u.GuiPage?.StartsWith("https://github.com/") == true && MessageBox.Show(this, $"AetherGui {u.LatestGui} is available (you have {Aether.AppVersion}). Open the download page?", "Update available",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                Process.Start(new ProcessStartInfo(u.GuiPage!) { UseShellExecute = true });
        }
        if (u.CoreNewer)
        {
            Log($"Core {u.LatestCore} is available (you have {u.Core?.ToString() ?? "none"}).", Color.Blue);
            if (_connection.IsRunning) MessageBox.Show(this, $"Core {u.LatestCore} is available. Disconnect first, then try again.", "Update available");
            else if (MessageBox.Show(this, $"Update the core to {u.LatestCore}?", "Update available",
                         MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                if (_connection.IsRunning) { Log("Disconnect first to update the core."); return; } // auto-connect may have started while asking
                btnConnect.Enabled = btnUpdates.Enabled = btnUpdateNotice.Enabled = false;
                if (await Aether.InstallCoreAsync($"Updating the core to {u.LatestCore}...", Log, CancellationToken.None))
                {
                    var installed = await Aether.InstalledCoreVersionAsync(CancellationToken.None);
                    Log($"Core is now {installed}.");
                    ShowUpdateNotice(u with { Core = installed });
                }
                btnConnect.Enabled = btnUpdates.Enabled = btnUpdateNotice.Enabled = true;
            }
        }
        if (!u.GuiNewer && !u.CoreNewer)
        {
            var upToDate = $"Up to date: AetherGui {Aether.AppVersion}, core {u.Core?.ToString() ?? "not installed"}.";
            Log(upToDate);
            MessageBox.Show(this, upToDate, "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private async Task SendCoreInputAsync()
    {
        var proc = _process;
        if (proc is null || proc.HasExited) { Log("Core is not running yet."); return; }
        using var dialog = new Form
        {
            Text = "Core input", ClientSize = new Size(440, 140), MinimumSize = new Size(360, 180),
            StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Dpi,
            AutoScaleDimensions = new SizeF(96F, 96F),
            Font = Font, BackColor = Palette.Background
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), RowCount = 3, ColumnCount = 1 };
        layout.Controls.Add(new Label { Text = "Code or prompt response (not logged)", AutoSize = true });
        var input = new TextBox { UseSystemPasswordChar = true, Dock = DockStyle.Top };
        layout.Controls.Add(input);
        var send = new Button { Text = "Send", DialogResult = DialogResult.OK, AutoSize = true };
        layout.Controls.Add(send); dialog.Controls.Add(layout); dialog.AcceptButton = send;
        StyleControls(dialog);
        if (dialog.ShowDialog(this) != DialogResult.OK || input.Text.Length == 0) return;
        if (_process != proc) { Log("Core changed; input was not sent."); return; }
        try
        {
            if (proc.HasExited) { Log("Core exited; input was not sent."); return; }
            await proc.StandardInput.WriteLineAsync(input.Text);
            await proc.StandardInput.FlushAsync();
            Log("Input sent to core.");
        }
        catch { Log("Could not send input to core."); }
    }

    private void ShowProxyInfo()
    {
        chkShowLog.Checked = true; // the info is written to the log
        var secrets = Directory.Exists(Aether.StateDir) ? Directory.GetFiles(Aether.StateDir, "aether*.toml").Length : 0;
        var head = Color.Blue; Color? info = null; var tip = Color.DarkOrange;
        Log("=== Proxy info ===", head);
        Log($"System proxy: {SystemProxy.Status()}", info);
        Log($"TUN mode: {(chkTun.Checked ? "on" : "off")}{(TunMode.Available ? "" : " (tun2socks missing)")}{(TunMode.IsAdmin ? "" : " (not admin)")}", info);
        Log($"Proxy {Aether.ProxyPort} (HTTP + SOCKS5, system proxy) | core: SOCKS5 {Aether.SocksPort}, HTTP {Aether.CoreHttpPort}", info);
        Log($"LAN sharing: {(chkShareLan.Checked ? LanProxyText() : "off")}", info);
        Log($"aether.exe: {(_process is { HasExited: false } ? "running" : "stopped")} | {lblStatus.Text.TrimStart('●', ' ')} | Local proxy: 127.0.0.1:{Aether.ProxyPort} (HTTP + SOCKS5)", info);
        Log("Presets: " + string.Join(", ", Aether.Presets.Select(p => p.Name)), info);
        Log("Cleanup: form close, --watchdog copy, hidden PowerShell guard, reset on startup.", info);
        Log("=== Recommendations ===", head);
        Log($"1. {secrets} aether*.toml file(s) in {Aether.StateDir} hold private keys/tokens: keep this folder private, rotate keys if shared.", tip);
        Log("2. Enable 'Set system proxy' only when needed; anything with its own proxy settings can bypass it.", tip);
        Log($"3. Auto retries the last working route for {Aether.ResumeSeconds}s; if it does not use Psiphon, the two MASQUE Psiphon routes get one try first. A fresh search starts with MASQUE HTTP/2 → Psiphon and MASQUE-in-MASQUE → Psiphon if enabled. Automatic SNI: two batches of up to five names, up to {Aether.DefaultTrySecs}s each. Other protocols: {(int)numTrySeconds.Value}s each.", tip);
    }

    private void SetStat(Label value, string text, Color color)
    {
        value.Text = text;
        value.Tag = color;
        value.ForeColor = AppearanceColor(color);
    }

    private void ShowStage(ConnectionStage stage, string text)
    {
        prgConnecting.Value = (int)stage;
        prgConnecting.AccessibleName = "Connection progress: " + text;
        lblStage.Text = text;
        lblStage.Visible = true;
    }

    private void SetStatus(string text, Color color, bool staged = false)
    {
        lblStatus.Text = "\u25CF " + text;
        lblStatus.AccessibleName = "Connection status: " + text;
        lblStatus.Tag = color;
        ApplyStatusAppearance();
        lblStage.Visible = false;
        var connecting = color == Palette.Connecting;
        prgConnecting.Style = connecting && !staged && SystemInformation.UIEffectsEnabled
            ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        prgConnecting.Value = color == Palette.Connected ? prgConnecting.Maximum : 0;
        prgConnecting.AccessibleName = "Connection progress: " + text;
        prgConnecting.Visible = btnNextProtocol.Visible = connecting;
        ApplyConnectAppearance();
    }

    // Light colors the Connect button drifts through while connecting, same as the Android app; t runs 0..1.
    internal static readonly Color[] LightColors =
        [ColorTranslator.FromHtml("#FDE68A"), ColorTranslator.FromHtml("#FBCFE8"), ColorTranslator.FromHtml("#DDD6FE"),
         ColorTranslator.FromHtml("#BAE6FD"), ColorTranslator.FromHtml("#BBF7D0")];
    internal static Color LightColorAt(double t)
    {
        double x = (t - Math.Floor(t)) * LightColors.Length, f = x - Math.Floor(x);
        Color a = LightColors[(int)x % LightColors.Length], b = LightColors[((int)x + 1) % LightColors.Length];
        int Mix(int from, int to) => (int)Math.Round(from + (to - from) * f);
        return Color.FromArgb(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }

    private void Log(string msg) => Log(msg, null);

    private void Log(string msg, Color? color)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => Log(msg, color)); } catch (InvalidOperationException) { }
            return;
        }
        if (Aether.ParseExit(msg) is { } exit) ShowExit(exit);
        color ??= LogColor(msg);
        btnCopyLog.Text = "Copy log";
        txtMiniLog.SelectionStart = txtMiniLog.TextLength;
        txtMiniLog.SelectionColor = AppearanceColor(color.Value);
        txtMiniLog.AppendText($"{DateTime.Now:HH:mm} {msg}{Environment.NewLine}");
        txtMiniLog.SelectionColor = txtMiniLog.ForeColor;
        txtMiniLog.ScrollToCaret();
        if (txtMiniLog.Lines.Length > 60) // only the latest lines: drop the oldest half
        {
            txtMiniLog.ReadOnly = false;
            txtMiniLog.Select(0, txtMiniLog.GetFirstCharIndexFromLine(30));
            txtMiniLog.SelectedText = "";
            txtMiniLog.ReadOnly = true;
            txtMiniLog.SelectionStart = txtMiniLog.TextLength;
            txtMiniLog.ScrollToCaret();
        }
    }

    private ExitInfo? _exitInfo;

    // Home shows only the exit flag; technical exit details belong in the activity log.
    private void ShowExit(ExitInfo exit)
    {
        _exitInfo = exit;
        var flag = Aether.CountryFlag(exit.CountryCode);
        exitFlag.Image = flag;
        exitFlag.Visible = flag is not null;
        var accessibleName = $"Exit country: {Aether.CountryName(exit.CountryCode)}";
        exitFlag.AccessibleName = accessibleName;
        exitPanel.AccessibleName = accessibleName;
        exitText.Text = "";
        exitText.Visible = false;
        exitPanel.Visible = true;
    }

    // Green when fast, amber when slow, red when very slow or timed out.
    internal static Color PingColor(int? ms) =>
        ms is null || ms >= Aether.SlowPingMs ? Palette.Disconnected
        : ms < Aether.GoodPingMs ? Palette.Connected : Palette.Connecting;

    // Lines without their own color get one from what they say, in the classic palette.
    internal static Color LogColor(string msg) =>
        Regex.IsMatch(msg, @"\b(error|fail(ed|ure)?|could not|cannot|timeout|timed out|denied|refused)\b", RegexOptions.IgnoreCase) ? Palette.Disconnected
        : Regex.IsMatch(msg, @"\b(warn(ing)?|retry(ing)?|switching|reconnect(ing)?|slow)\b", RegexOptions.IgnoreCase) ? Palette.Connecting
        : Regex.IsMatch(msg, @"\b(connected|ready|success(ful)?|ok|started|listening)\b", RegexOptions.IgnoreCase) ? Palette.Connected
        : Color.Black;
}
