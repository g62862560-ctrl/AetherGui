namespace AetherGui;

sealed class CoreSettingsForm : Form
{
    public CoreOptions Options { get; private set; }
    private readonly ComboBox _psiphonRegion = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, AccessibleName = "Psiphon server country", DisplayMember = nameof(Psiphon.Country.Label) };
    private readonly ComboBox _masqueSni = new() { DropDownStyle = ComboBoxStyle.DropDown, Dock = DockStyle.Top, AccessibleName = "MASQUE server name (SNI)" };
    private readonly CheckBox _autoMasqueSni = new() { Text = "Auto random SNI", AutoSize = true };
    private readonly TextBox _arguments = Editor();
    private readonly TextBox _environment = Editor();
    private readonly NumericUpDown _timeout = new() { Minimum = 30, Maximum = 3600, Width = 120 };
    private readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Width = 100, Value = Aether.ProxyPort, AccessibleName = "Proxy port (HTTP and SOCKS5)" };
    private readonly ComboBox _testUrl = new() { DropDownStyle = ComboBoxStyle.DropDown, Dock = DockStyle.Top, Text = Aether.TestUrl, AccessibleName = "Delay test URL" };
    private readonly IReadOnlyDictionary<int, int> _connectMs;
    private readonly IReadOnlyDictionary<int, ProtocolStat> _stats;
    // Drawn by hand so each row can show how the protocol did next to its name.
    private readonly StatsListBox _order = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, DisplayMember = nameof(Preset.Label), AccessibleName = "Auto protocol order", AllowDrop = true };

    // CheckedListBox ignores DrawMode and never raises DrawItem; overriding OnDrawItem is the only hook.
    internal sealed class StatsListBox : CheckedListBox
    {
        public Action<DrawItemEventArgs>? Draw;
        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (Draw is null) base.OnDrawItem(e); else Draw(e);
        }
    }
    private readonly int[] _menuOrder;
    private int[] _checkedOrder = [];
    public int[] MenuOrder { get; private set; } = [];
    private int _dragIndex = -1;
    private Point _dragStart;
    private readonly CancellationTokenSource _helpCancellation = new(TimeSpan.FromSeconds(10));

    private static TextBox Editor() => new()
    {
        Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Both,
        WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Courier New", 9F)
    };

    // Windows does not draw Unicode flag emoji, so the selector paints real embedded flag images.
    private static void DrawCountry(object? sender, DrawItemEventArgs e)
    {
        if (sender is not ComboBox box || e.Index < 0 || e.Index >= box.Items.Count) return;
        if (box.Items[e.Index] is not Psiphon.Country country) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var bg = new SolidBrush(selected ? SystemColors.Highlight : e.BackColor);
        e.Graphics.FillRectangle(bg, e.Bounds);
        var fg = selected ? SystemColors.HighlightText : e.ForeColor;

        const int FlagW = 26, FlagH = 16, Gap = 4;
        var area = new Rectangle(e.Bounds.X + Gap, e.Bounds.Y + (e.Bounds.Height - FlagH) / 2, FlagW, FlagH);
        if (country.Flag is Image flag)
        {
            var scale = Math.Min((float)FlagW / flag.Width, (float)FlagH / flag.Height);
            var w = (int)Math.Round(flag.Width * scale);
            var h = (int)Math.Round(flag.Height * scale);
            e.Graphics.DrawImage(flag, new Rectangle(area.X + (FlagW - w) / 2, area.Y + (FlagH - h) / 2, w, h));
        }
        else
        {
            using var pen = new Pen(fg);
            var r = FlagH / 2f;
            var c = new PointF(area.X + FlagW / 2f, area.Y + FlagH / 2f);
            e.Graphics.DrawEllipse(pen, c.X - r, c.Y - r, r * 2, r * 2);
            e.Graphics.DrawEllipse(pen, c.X - r, c.Y - r / 2, r * 2, r);
            e.Graphics.DrawLine(pen, c.X - r, c.Y, c.X + r, c.Y);
        }
        var size = TextRenderer.MeasureText(country.Label, box.Font);
        var text = new Point(area.Right + Gap, e.Bounds.Y + (e.Bounds.Height - size.Height) / 2);
        TextRenderer.DrawText(e.Graphics, country.Label, box.Font, text, fg);
    }

    public CoreSettingsForm(CoreOptions options, IReadOnlyDictionary<int, int>? connectMs = null, int[]? menuOrder = null, IReadOnlyDictionary<int, ProtocolStat>? stats = null,
        IReadOnlyList<string>? sniSuggestions = null)
    {
        Options = options;
        _stats = stats ?? new Dictionary<int, ProtocolStat>();
        _connectMs = connectMs ?? new Dictionary<int, int>();
        _checkedOrder = Aether.SavedOrder is { Length: > 0 } saved
            ? saved : Aether.AutoOrder(_connectMs).Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        _menuOrder = menuOrder is { Length: > 0 } order ? order : Aether.MenuPresetIndexes;
        MenuOrder = _menuOrder;
        Text = "Core settings";
        // Same normal Windows look as the main window.
        Font = new Font("Segoe UI", 9F);
        BackColor = Palette.Background;
        AutoScaleDimensions = new SizeF(96F, 96F); // scale controls and fonts with display DPI
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(800, 650);
        MinimumSize = new Size(520, 460);
        StartPosition = FormStartPosition.CenterParent;
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var settings = new TabPage("Settings") { Padding = new Padding(12), BackColor = Palette.Background };
        var helpTab = new TabPage("Bundled core help") { BackColor = Palette.Background };
        var help = Editor(); help.ReadOnly = true; help.Text = "Loading...";
        helpTab.Controls.Add(help);
        var orderTab = new TabPage("Auto order") { Padding = new Padding(12), BackColor = Palette.Background };
        orderTab.Controls.Add(OrderLayout());
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control control, float percent = 0)
        {
            layout.RowStyles.Add(percent > 0 ? new RowStyle(SizeType.Percent, percent) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, layout.RowCount++);
        }
        // A white line between sections.
        void Separator() => Add(new Panel { Height = 1, Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(0, 6, 0, 6) });
        var warning = new Label { AutoSize = true, Dock = DockStyle.Fill, Text =
            "Expert options apply to every protocol. Use a manual protocol for protocol-specific flags. " +
            "Protocols are app-managed; set the port below, not as arguments. Settings are stored in LocalAppData, NOT encrypted. " +
            "Direct routes bypass the tunnel; Gateway/debug logs can expose browsing or secrets. " +
            "SO_MARK is not a Windows feature. File options require existing accessible files." };
        Add(warning);
        Separator();
        Add(new Label { Text = "Arguments (JSON array): [\"--scan\", \"balanced\", \"--stats\"]", AutoSize = true });
        _arguments.Text = options.ArgumentsJson;
        Add(_arguments, 55);
        Separator();
        Add(new Label { Text = "Environment (JSON object): {\"AETHER_ROUTE_SNIFF_MS\":\"600\"}", AutoSize = true });
        _environment.Text = options.EnvironmentJson;
        Add(_environment, 45);
        Separator();
        var timeRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        timeRow.Controls.Add(new Label { Text = "Advanced startup timeout (seconds)", AutoSize = true });
        _timeout.Value = options.StartupSeconds; timeRow.Controls.Add(_timeout);
        Add(timeRow);
        var portRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        portRow.Controls.AddRange([new Label { Text = "Proxy port (HTTP + SOCKS5)", AutoSize = true }, _port]);
        Add(portRow);
        _testUrl.Items.AddRange(Aether.TestUrlSuggestions); // editable: pick one or type your own
        var urlRow = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        urlRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        urlRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        urlRow.Controls.AddRange([new Label { Text = "Delay test URL", AutoSize = true }, _testUrl]);
        Add(urlRow);
        var psiphonTab = new TabPage("Psiphon") { Padding = new Padding(12), BackColor = Palette.Background };
        var countryLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true };
        countryLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _psiphonRegion.Items.AddRange(Psiphon.Countries.Cast<object>().ToArray());
        _psiphonRegion.SelectedItem = Psiphon.Countries.First(c => c.Code == CoreOptions.NormalizePsiphonRegion(options.PsiphonRegion));
        _psiphonRegion.DrawMode = DrawMode.OwnerDrawFixed;
        _psiphonRegion.ItemHeight = 22;
        _psiphonRegion.DrawItem += DrawCountry;
        countryLayout.Controls.Add(new Label { Text = "Psiphon server country", AutoSize = true });
        countryLayout.Controls.Add(_psiphonRegion);
        countryLayout.Controls.Add(new Label { AutoSize = true, Dock = DockStyle.Top, Text =
            "Applies on the next connection to core Psiphon-only, forward and reverse modes. In reverse mode this selects the Psiphon carrier, not the final WARP exit.\n\n" +
            "Common country requests, not guaranteed servers. Availability changes: check AvailableEgressRegions in the activity log. An unavailable country may prevent connection; try Automatic. Netify IP inventory is not a selectable-server list.\n\n" +
            "Automatic adds no region override. Advanced --psiphon-region / AETHER_PSIPHON_REGION settings take precedence and are preserved. Custom configs may also specify a region.\n\n" +
            Psiphon.ExternalCountryNotice + "\n\nFlags are drawn from embedded images; Automatic is shown as a globe." });
        psiphonTab.Controls.Add(countryLayout);
        var masqueTab = new TabPage("MASQUE SNI") { Padding = new Padding(12), BackColor = Palette.Background };
        var masqueLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true };
        masqueLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _masqueSni.Items.AddRange((sniSuggestions ?? CoreOptions.MasqueSniSuggestions).Cast<object>().ToArray());
        _masqueSni.Text = options.MasqueSni;
        _autoMasqueSni.Checked = options.AutoMasqueSni;
        masqueLayout.Controls.Add(new Label { Text = "MASQUE server name (SNI)", AutoSize = true });
        masqueLayout.Controls.Add(_masqueSni);
        masqueLayout.Controls.Add(_autoMasqueSni);
        masqueLayout.Controls.Add(new Label { AutoSize = true, Dock = DockStyle.Top, Text =
            "Enter domains separated by commas, or leave blank for automatic choices.\n\n" +
            "Auto tries up to five random names together per MASQUE protocol, then retries with a second batch (up to 30s each). Manual mode uses one batch. Expert SNI overrides take precedence." });
        masqueTab.Controls.Add(masqueLayout);
        // Under the tabs, so the one Save also saves the Auto order tab.
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(6) };
        var save = new Button { Text = "Save", AutoSize = true, MinimumSize = new Size(75, 23), Font = new Font("Segoe UI", 9F, FontStyle.Bold) }; // bold like the main window's primary button
        var reset = new Button { Text = "Reset fields", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += (_, _) => SaveOptions();
        reset.Click += (_, _) =>
        {
            _psiphonRegion.SelectedIndex = 0; _masqueSni.Text = ""; _autoMasqueSni.Checked = true; _arguments.Text = "[]"; _environment.Text = "{}"; _timeout.Value = 300;
            _port.Value = Aether.DefaultProxyPort; _testUrl.Text = Aether.DefaultTestUrl; ResetOrder();
        };
        buttons.Controls.AddRange([save, reset, cancel]);
        settings.Controls.Add(layout); tabs.TabPages.AddRange([settings, orderTab, helpTab, psiphonTab, masqueTab]); Controls.AddRange([tabs, buttons]);
        CancelButton = cancel;
        Shown += async (_, _) =>
        {
            try
            {
                var text = await Aether.ReadHelpAsync(_helpCancellation.Token);
                if (!IsDisposed) help.Text = text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            }
            catch { if (!IsDisposed) help.Text = "Could not read aether.exe --help. Check the core executable beside the GUI."; }
        };
        FormClosed += (_, _) => _helpCancellation.Cancel();
    }

    // Checked protocols are tried top to bottom, then the unchecked rest are skipped.
    // The app keeps this order current after each connect; the user may move or uncheck any of them.
    private TableLayoutPanel OrderLayout()
    {
        FillOrder(_menuOrder);
        _order.Draw = DrawOrderItem;
        _order.MouseDown += OrderMouseDown;
        _order.MouseMove += OrderMouseMove;
        _order.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(typeof(int)) == true ? DragDropEffects.Move : DragDropEffects.None;
        _order.DragOver += (_, e) => e.Effect = e.Data?.GetDataPresent(typeof(int)) == true ? DragDropEffects.Move : DragDropEffects.None;
        _order.DragDrop += OrderDragDrop;
        _order.ItemCheck += (_, _) => { if (IsHandleCreated) BeginInvoke(NotifyOrder); }; // fires before the new state is set
        var resetOrder = new Button { Text = "Reset order", AutoSize = true, AccessibleName = "Reset Auto order to the speed ranking" };
        resetOrder.Click += (_, _) => ResetOrder();
        var note = new Label { AutoSize = true, Dock = DockStyle.Fill, Text =
            "Auto tries the checked protocols from the top. After each try the app puts the protocols that worked on top " +
            "(best success rate, then fastest) and the ones that only failed at the bottom; your own moves stay otherwise. Drag a protocol to reorder. " +
            "Reset order restores the speed ranking (only this list); then Save. " +
            "Each row shows how the protocol did on this device: successful connects, failures, average connect time and when it last worked." };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(note, 0, 0); layout.SetColumnSpan(note, 2);
        layout.Controls.Add(_order, 0, 1); layout.Controls.Add(resetOrder, 1, 1);
        return layout;
    }

    internal static string Ago(long epochSeconds)
    {
        var s = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - epochSeconds;
        return s < 60 ? "just now" : s < 3600 ? $"{s / 60}m ago" : s < 86400 ? $"{s / 3600}h ago" : $"{s / 86400}d ago";
    }

    // Each number in its own meaning color: ok green, failures red, success rate and speed by thresholds.
    internal static List<(string Text, Color Color)> StatParts(ProtocolStat st)
    {
        List<(string, Color)> parts = [];
        if (st.Tries == 0) return parts;
        var rate = st.Ok * 100 / st.Tries;
        parts.Add(($"{st.Ok} ok", st.Ok > 0 ? Palette.Connected : Palette.MutedText));
        parts.Add(($"{st.Fail} failed", st.Fail > 0 ? Palette.Disconnected : Palette.MutedText));
        parts.Add(($"{rate}% success", rate >= 60 ? Palette.Connected : rate >= 30 ? Palette.Connecting : Palette.Disconnected));
        if (st.Ok > 0) parts.Add(($"avg {st.AvgMs / 1000.0:0.0}s", st.AvgMs < 5000 ? Palette.Connected : st.AvgMs < 15000 ? Palette.Connecting : Palette.Disconnected));
        if (st.LastOk > 0) parts.Add(($"last ok {Ago(st.LastOk)}", Palette.MutedText));
        return parts;
    }

    // The answer in words and color; shared with the main window's connected line.
    internal static (string Text, Color Color) Verdict(ProtocolStat st) => st.Verdict switch
    {
        "good" => ("Works for you", Palette.Connected),
        "bad" => ("Often fails", Palette.Disconnected),
        "maybe" => ("Too few tries", Palette.Connecting),
        _ => ("Not tried yet", Palette.MutedText)
    };

    // Name, then the verdict (the answer) in color, then the numbers behind it.
    private Color Readable(Color color) => SystemInformation.HighContrast ? SystemColors.WindowText :
        BackColor != Palette.DarkBackground ? color :
        color == Palette.Connected ? Palette.DarkConnected : color == Palette.Disconnected ? Palette.DarkDisconnected : Palette.DarkMutedText;

    internal void DrawOrderItem(DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index < 0) return;
        var preset = (Preset)_order.Items[e.Index];
        var st = _stats.GetValueOrDefault(Array.IndexOf(Aether.Presets, preset)) ?? new ProtocolStat();
        bool on = _order.GetItemChecked(e.Index);
        int height = Math.Min(LogicalToDeviceUnits(18), e.Bounds.Height - 2);
        ToggleSwitch.DrawTrack(e.Graphics, e.Bounds, height, on, true, on ? 1 : 0);
        int right = e.Bounds.Right - 2 * height - 6;
        var selected = (e.State & DrawItemState.Selected) != 0;
        var (verdict, color) = Verdict(st);
        const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        int x = e.Bounds.X + 4, nameWidth = Math.Max(140, e.Bounds.Width * 2 / 5), verdictWidth = TextRenderer.MeasureText("Works for you  ", e.Font).Width; // the longest verdict
        TextRenderer.DrawText(e.Graphics, preset.Label, e.Font, new Rectangle(x, e.Bounds.Y, nameWidth, e.Bounds.Height), e.ForeColor, flags);
        TextRenderer.DrawText(e.Graphics, verdict, e.Font, new Rectangle(x + nameWidth, e.Bounds.Y, verdictWidth, e.Bounds.Height), selected ? e.ForeColor : Readable(color), flags);
        // Numbers are drawn piece by piece so each gets its own color (the selection color overrides them for contrast).
        var px = x + nameWidth + verdictWidth;
        foreach (var (text, partColor) in StatParts(st).SelectMany((p, i) => i == 0 ? new[] { p } : new[] { (" · ", Palette.MutedText), p }))
        {
            var width = TextRenderer.MeasureText(e.Graphics, text, e.Font, new Size(int.MaxValue, e.Bounds.Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
            if (px + width > right) break;
            TextRenderer.DrawText(e.Graphics, text, e.Font, new Rectangle(px, e.Bounds.Y, width, e.Bounds.Height), selected ? e.ForeColor : Readable(partColor), flags | TextFormatFlags.NoPadding);
            px += width;
        }
        e.DrawFocusRectangle();
    }

    private void OrderMouseDown(object? sender, MouseEventArgs e)
    {
        _dragIndex = _order.IndexFromPoint(e.Location);
        _dragStart = e.Location;
    }

    private void OrderMouseMove(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || _dragIndex < 0 ||
            (Math.Abs(e.X - _dragStart.X) < 5 && Math.Abs(e.Y - _dragStart.Y) < 5)) return;
        var index = _dragIndex;
        _dragIndex = -1;
        if (index < _order.Items.Count) _order.DoDragDrop(index, DragDropEffects.Move);
    }

    private void OrderDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(typeof(int)) is not int from) return;
        var to = _order.IndexFromPoint(_order.PointToClient(new Point(e.X, e.Y)));
        if (to < 0) to = _order.Items.Count - 1;
        if (to == from) return;
        var item = _order.Items[from];
        var on = _order.GetItemChecked(from);
        _order.Items.RemoveAt(from);
        _order.Items.Insert(to, item);
        _order.SetItemChecked(to, on);
        _order.SelectedIndex = to;
        NotifyOrder();
    }

    private void ResetOrder()
    {
        _checkedOrder = Aether.AutoOrder(_connectMs).Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        FillOrder([.. _checkedOrder, .. Aether.MenuPresetIndexes.Except(_checkedOrder)]);
        NotifyOrder();
    }

    // Raised on every edit so the main window's list follows at once, not only on Save.
    public event Action<int[], int[]>? OrderChanged;

    private void NotifyOrder()
    {
        var checkedOrder = _order.CheckedItems.Cast<Preset>().Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        if (checkedOrder.Length == 0) return; // Auto needs at least one; Save explains
        OrderChanged?.Invoke(_order.Items.Cast<Preset>().Select(p => Array.IndexOf(Aether.Presets, p)).ToArray(), checkedOrder);
    }

    private void FillOrder(int[] fullOrder)
    {
        var checkedSet = _checkedOrder.ToHashSet();
        _order.Items.Clear();
        foreach (var i in fullOrder)
            if (i >= 0 && i < Aether.Presets.Length && !_order.Items.Cast<Preset>().Any(p => p == Aether.Presets[i]))
                _order.Items.Add(Aether.Presets[i], checkedSet.Contains(i));
        foreach (var i in Aether.MenuPresetIndexes.Except(fullOrder))
            _order.Items.Add(Aether.Presets[i], checkedSet.Contains(i));
    }

    private void SaveOptions()
    {
        var port = (int)_port.Value;
        if (Aether.ValidPort(port) is string error) { MessageBox.Show(this, error, Text); return; }
        if (Aether.ValidTestUrl(_testUrl.Text) is string urlError) { MessageBox.Show(this, urlError, Text); return; }
        var order = _order.CheckedItems.Cast<Preset>().Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        if (order.Length == 0) { MessageBox.Show(this, "Check at least one protocol for Auto.", Text); return; }
        MenuOrder = _order.Items.Cast<Preset>().Select(p => Array.IndexOf(Aether.Presets, p)).ToArray();
        _checkedOrder = order;
        try
        {
            var options = CoreOptions.Parse(_arguments.Text, _environment.Text, (int)_timeout.Value,
                (_psiphonRegion.SelectedItem as Psiphon.Country)?.Code, _masqueSni.Text, _autoMasqueSni.Checked);
            options.Save(); Aether.ProxyPort = port; Aether.TestUrl = _testUrl.Text.Trim(); Aether.SavedOrder = order; Options = options; DialogResult = DialogResult.OK; Close();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
        { MessageBox.Show(this, "Invalid JSON/settings: " + ex.Message, Text); }
        catch { MessageBox.Show(this, "Could not save settings to LocalAppData.", Text); }
    }
}
