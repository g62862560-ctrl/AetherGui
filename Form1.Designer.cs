using Microsoft.Win32;

namespace AetherGui;

// Normal Windows look: system colors, themed controls, Segoe UI, white log, status bar.
static class Palette
{
    private const string ThemeKey = @"Software\AetherGui";

    internal static readonly Color DarkBackground = ColorTranslator.FromHtml("#202124");
    internal static readonly Color DarkLogBackground = ColorTranslator.FromHtml("#292B30");
    internal static readonly Color DarkText = ColorTranslator.FromHtml("#F4F4F5");
    internal static readonly Color DarkMutedText = ColorTranslator.FromHtml("#B8BAC2");
    internal static readonly Color DarkAccent = ColorTranslator.FromHtml("#D8B4FE");
    internal static readonly Color DarkConnected = ColorTranslator.FromHtml("#86EFAC");
    internal static readonly Color DarkConnecting = ColorTranslator.FromHtml("#FCD34D");
    internal static readonly Color DarkDisconnected = ColorTranslator.FromHtml("#FCA5A5");

    // The light palette also supplies semantic colors before the home window applies its appearance.
    public static Color Background => SystemColors.Control;
    public static Color LogBackground => SystemColors.Window;
    public static Color MutedText { get; } = ColorTranslator.FromHtml("#404040");
    public static Color Accent { get; } = ColorTranslator.FromHtml("#000080");
    public static Color Connected { get; } = ColorTranslator.FromHtml("#008000");
    public static Color Connecting { get; } = ColorTranslator.FromHtml("#806000");
    public static Color Disconnected { get; } = ColorTranslator.FromHtml("#800000");

    public static bool UseDarkTheme
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(ThemeKey);
            return k?.GetValue("Theme") is 1; // 0 = light, 1 = dark; missing means light
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(ThemeKey);
            k.SetValue("Theme", value ? 1 : 0);
        }
    }
}

partial class Form1
{
    private Button btnConnect = null!;
    private Button btnNextProtocol = null!;
    private NumericUpDown numTrySeconds = null!;
    private CheckBox chkRealDelayTest = null!;
    private ToolStripMenuItem btnInfo = null!;
    private ToolStripMenuItem btnCoreSettings = null!;
    private ToolStripMenuItem btnCoreInput = null!;
    private ToolStripMenuItem btnUpdates = null!;
    private Label lblStatus = null!;
    private TableLayoutPanel statCards = null!; // shown only while connected
    private Label statPing = null!, statSuccess = null!, statAvg = null!, statTries = null!;
    private Button btnPing = null!, btnNewScan = null!; // under the stats, only while connected
    private Label lblLastReason = null!; // why the last connection ended
    private ToolStripMenuItem chkShareLan = null!, btnClearCache = null!, btnResetIdentity = null!;
    private PictureBox exitFlag = null!;
    private Label exitText = null!;
    private FlowLayoutPanel exitPanel = null!;
    private ToolStripStatusLabel lblProxyInfo = null!;
    private Button btnReset = null!;
    private Label lblProtocol = null!;
    private ComboBox cboProtocol = null!;
    private Label lblScan = null!;
    private ComboBox cboScan = null!;
    private RichTextBox txtMiniLog = null!;
    private ToolStripMenuItem chkStartup = null!;
    private CheckBox chkSysProxy = null!;
    private CheckBox chkTun = null!;
    private CheckBox chkShowLog = null!;
    private CheckBox chkTheme = null!;
    private ToolStripMenuItem chkPsiphon = null!;
    private ProgressBar prgConnecting = null!;
    private TableLayoutPanel shell = null!;
    private Panel connectionCard = null!;
    private MenuStrip menu = null!;
    private StatusStrip statusBar = null!;

    // Normal themed Windows button; the primary one is bold.
    private static Button ClassicButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true, MinimumSize = new Size(90, 23), Margin = new Padding(0, 0, 6, 6)
        };
        if (primary) button.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        return button;
    }

    // Same-size action button: a symbol over a short caption, filling its column.
    private static Button ActionButton(string glyph, string caption, string accessibleName) => new()
    {
        Text = glyph + "\n" + caption, AccessibleName = accessibleName, Dock = DockStyle.Fill,
        MinimumSize = new Size(0, 56), Margin = new Padding(3), UseVisualStyleBackColor = true
    };

    // Small card: a muted caption over a bold value; the value label is returned so its text and color can change.
    private static Label StatCard(TableLayoutPanel row, string caption, int column)
    {
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Margin = new Padding(3), Padding = new Padding(4), BackColor = Palette.LogBackground };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.Paint += (_, e) => ControlPaint.DrawBorder3D(e.Graphics, card.ClientRectangle, Border3DStyle.Etched);
        card.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.None, ForeColor = Palette.MutedText, Tag = Palette.MutedText });
        var value = new Label { Text = "-", AutoSize = true, Anchor = AnchorStyles.None, Font = new Font("Segoe UI", 11F, FontStyle.Bold), AccessibleName = caption };
        card.Controls.Add(value);
        row.Controls.Add(card, column, 0);
        return value;
    }

    // Gray panel with an etched 3D frame, named so tests can find it.
    private static Panel Card(string name)
    {
        var card = new Panel { Name = name, Dock = DockStyle.Fill, BackColor = Palette.Background, Padding = new Padding(8) };
        card.Paint += (_, e) => ControlPaint.DrawBorder3D(e.Graphics, card.ClientRectangle, Border3DStyle.Etched);
        card.Resize += (_, _) => card.Invalidate();
        return card;
    }

    private void InitializeComponent()
    {
        Font = new Font("Segoe UI", 9F);
        var bold = new Font("Segoe UI", 9F, FontStyle.Bold);

        // Three same-size buttons in one row; the caption sits inside, under a symbol.
        btnConnect = ActionButton("▶", "Connect", "Connect securely");
        btnConnect.Font = new Font("Segoe UI", 9F, FontStyle.Bold); // the primary one is bold
        btnConnect.Click += btnConnect_Click;
        btnReset = ActionButton("↻", "Reset", "Reset order and connect");
        btnReset.AccessibleDescription = "Forget the learned speeds and order, then connect with Auto";
        btnReset.Click += btnReset_Click;
        btnNextProtocol = ActionButton("»", "Next", "Next protocol");
        btnNextProtocol.Enabled = false;
        btnNextProtocol.AccessibleDescription = "Stop the current protocol attempt and try the next one";
        btnNextProtocol.Click += btnNextProtocol_Click;
        var actionRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 6, 0, 6) };
        for (var i = 0; i < 3; i++) actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3)); // equal width at any window size
        actionRow.Controls.Add(btnConnect, 0, 0);
        actionRow.Controls.Add(btnReset, 1, 0);
        actionRow.Controls.Add(btnNextProtocol, 2, 0);
        numTrySeconds = new NumericUpDown
        {
            Minimum = 5, Maximum = 3600, Width = 60, Margin = new Padding(0, 0, 0, 6),
            AccessibleName = "Auto protocol try seconds",
            AccessibleDescription = "Seconds Auto waits for each protocol before trying the next one"
        };

        // Rarely used actions and options live in a classic menu bar so the window shows only what connecting needs.
        btnInfo = new ToolStripMenuItem("&Proxy info") { AccessibleDescription = "Write proxy ports and security recommendations to the activity log" };
        btnInfo.Click += (_, _) => ShowProxyInfo();
        btnCoreSettings = new ToolStripMenuItem("Core &settings...");
        btnCoreSettings.Click += (_, _) => ShowCoreSettings();
        btnCoreInput = new ToolStripMenuItem("Core &input...") { Enabled = false };
        btnCoreInput.Click += async (_, _) => await SendCoreInputAsync();
        btnUpdates = new ToolStripMenuItem("Check for &updates...") { AccessibleDescription = "Check for a new AetherGui release and a newer core" };
        btnUpdates.Click += async (_, _) => await CheckUpdatesAsync(interactive: true);

        // The connected protocol's history on this device; empty while not connected.
        lblStatus = new Label { Text = "●  Disconnected", ForeColor = Palette.Disconnected, AutoSize = true, Font = new Font("Segoe UI", 10F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 0), AccessibleName = "Connection status: Disconnected" };
        // Status bar along the bottom, with a sunken pane; no sizing grip since the size is locked.
        lblProxyInfo = new ToolStripStatusLabel($"Local proxy: 127.0.0.1:{Aether.ProxyPort} (HTTP + SOCKS5)") { Spring = false, TextAlign = ContentAlignment.MiddleLeft, BorderSides = ToolStripStatusLabelBorderSides.All, BorderStyle = Border3DStyle.SunkenOuter, AccessibleName = "Local proxy information" };
        statusBar = new StatusStrip { RenderMode = ToolStripRenderMode.System, BackColor = Palette.Background, SizingGrip = false };
        statusBar.Items.Add(lblProxyInfo);
        statusBar.Items.Add(new ToolStripStatusLabel($"AetherGui {Aether.AppVersion}") { Spring = true, TextAlign = ContentAlignment.MiddleRight });
        var lnkGitHub = new ToolStripStatusLabel("GitHub") { IsLink = true, ToolTipText = "Source code on GitHub", AccessibleName = "Source code on GitHub" };
        lnkGitHub.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://github.com/{Aether.GuiRepo}") { UseShellExecute = true });
        statusBar.Items.Add(lnkGitHub);
        // Tall enough to show the classic chunky blocks.
        prgConnecting = new ProgressBar
        {
            Style = SystemInformation.UIEffectsEnabled ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous,
            Value = 100, MarqueeAnimationSpeed = 30, Dock = DockStyle.Top, Height = 14, Visible = false,
            Margin = new Padding(0, 4, 0, 0)
        };

        lblProtocol = new Label { Text = "Protocol", Font = bold, AutoSize = true, Margin = new Padding(0, 8, 0, 2) };
        cboProtocol = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, DropDownWidth = 360, Margin = new Padding(0, 0, 0, 4), AccessibleName = "Connection protocol", DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 17 };
        cboProtocol.DrawItem += DrawProtocolItem;
        lblScan = new Label { Text = "Server search", Font = bold, AutoSize = true, Margin = new Padding(0, 6, 0, 2) };
        cboScan = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, DropDownWidth = 360, Margin = new Padding(0, 0, 0, 4), AccessibleName = "Server search mode" };

        chkSysProxy = new CheckBox { Text = "Set Windows system proxy", AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        chkStartup = new ToolStripMenuItem("&Connect on startup") { CheckOnClick = true };
        chkPsiphon = new ToolStripMenuItem("Open &Psiphon after connecting") { CheckOnClick = true };
        chkShareLan = new ToolStripMenuItem("Share proxy on local &network")
        { AccessibleDescription = "Other devices on your network can use this PC's proxy; it has no password" };
        btnClearCache = new ToolStripMenuItem("&Clear cache") { AccessibleDescription = "Forget saved gateways and the Tor/Psiphon caches" };
        btnResetIdentity = new ToolStripMenuItem("Reset WARP &identity...") { AccessibleDescription = "Delete the WARP accounts; a new one is registered on the next connect" };

        menu = new MenuStrip { RenderMode = ToolStripRenderMode.System, BackColor = Palette.Background, Dock = DockStyle.Top };
        menu.Items.AddRange([
            new ToolStripMenuItem("&Options", null, chkStartup, chkPsiphon, chkShareLan),
            new ToolStripMenuItem("&Tools", null, btnCoreSettings, btnCoreInput, btnInfo, new ToolStripSeparator(), btnClearCache, btnResetIdentity),
            new ToolStripMenuItem("&Help", null, btnUpdates)]);

        var status = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        status.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        status.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        lblStatus.Anchor = AnchorStyles.Left;
        status.Controls.Add(lblStatus, 0, 0);

        var tryRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = Padding.Empty };
        tryRow.Controls.Add(new Label { Text = "Auto try (seconds)", AutoSize = true, Margin = new Padding(0, 5, 4, 0) });
        tryRow.Controls.Add(numTrySeconds);
        chkRealDelayTest = new CheckBox
        {
            Text = "Real delay test", AutoSize = true, Margin = new Padding(12, 3, 0, 6),
            AccessibleDescription = "Verify internet access and measure delay through the tunnel. When off, only the local proxy is checked."
        };
        tryRow.Controls.Add(chkRealDelayTest);

        // The connected protocol's numbers as four small cards, like the Android app.
        statCards = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, RowCount = 2, Margin = new Padding(0, 0, 0, 6), Visible = false, AccessibleName = "Connected protocol stats" };
        for (var i = 0; i < 4; i++) statCards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        statPing = StatCard(statCards, "Ping", 0);
        statSuccess = StatCard(statCards, "Success", 1);
        statAvg = StatCard(statCards, "Avg time", 2);
        statTries = StatCard(statCards, "Tries", 3);
        btnPing = ClassicButton("&Ping test");
        btnPing.Dock = DockStyle.Fill;
        btnPing.Margin = new Padding(3);
        btnPing.AccessibleDescription = "Measure the delay through the tunnel once";
        btnPing.Click += async (_, _) => await PingTestAsync();
        btnNewScan = ClassicButton("&New scan");
        btnNewScan.Dock = DockStyle.Fill;
        btnNewScan.Margin = new Padding(3);
        btnNewScan.AccessibleDescription = "Look for a new gateway for this protocol";
        btnNewScan.Click += (_, _) => NewScan();
        statCards.Controls.Add(btnPing, 0, 1);
        statCards.SetColumnSpan(btnPing, 2);
        statCards.Controls.Add(btnNewScan, 2, 1);
        statCards.SetColumnSpan(btnNewScan, 2);
        lblLastReason = new Label { AutoSize = true, Visible = false, ForeColor = Palette.MutedText, Tag = Palette.MutedText, Margin = new Padding(0, 0, 0, 6), AccessibleName = "Last disconnect" };

        // Exit location: only the country flag, shown while connected. Never show the exit IP.
        exitPanel = new FlowLayoutPanel { Anchor = AnchorStyles.Right, AutoSize = true, WrapContents = false, Margin = new Padding(8, 0, 0, 0), Visible = false, AccessibleName = "Exit location" };
        exitFlag = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(22, 16), Margin = new Padding(0, 2, 4, 0) };
        exitText = new Label { AutoSize = true, Text = "-", Margin = Padding.Empty, AccessibleName = "Exit location text" };
        exitPanel.Controls.Add(exitFlag);
        exitPanel.Controls.Add(exitText);

        var controlLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 14, Margin = Padding.Empty };
        controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); // fit the panel, never the content
        for (var i = 0; i < 13; i++) controlLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        // The buttons sit right under the status so they stay in view; the rest scrolls if large text needs more room.
        controlLayout.Controls.Add(status, 0, 0);
        controlLayout.Controls.Add(prgConnecting, 0, 1);
        controlLayout.Controls.Add(actionRow, 0, 2);
        controlLayout.Controls.Add(statCards, 0, 3);
        status.Controls.Add(exitPanel, 1, 0);
        controlLayout.Controls.Add(lblLastReason, 0, 4);
        controlLayout.Controls.Add(tryRow, 0, 5);
        controlLayout.Controls.Add(lblProtocol, 0, 6);
        controlLayout.Controls.Add(cboProtocol, 0, 7);
        controlLayout.Controls.Add(lblScan, 0, 8);
        controlLayout.Controls.Add(cboScan, 0, 9);
        controlLayout.Controls.Add(chkSysProxy, 0, 10);
        chkTun = new CheckBox { Text = "TUN mode: all apps (needs admin)", AutoSize = true, Margin = new Padding(0, 4, 0, 0), AccessibleName = "Full-device TUN mode" };
        controlLayout.Controls.Add(chkTun, 0, 11);
        chkShowLog = new CheckBox { Text = "Show latest activity", AutoSize = true, Margin = new Padding(0, 4, 0, 2) };
        controlLayout.Controls.Add(chkShowLog, 0, 12);
        chkTheme = new CheckBox
        {
            Name = "chkTheme", Text = "&Dark theme", AutoSize = true, Margin = new Padding(0, 4, 0, 6),
            AccessibleName = "Dark theme", AccessibleDescription = "Checked uses Dark; unchecked uses Light. Windows contrast themes take priority."
        };
        controlLayout.Controls.Add(chkTheme, 0, 13);

        // Small sunken log of the latest lines that fills the space left under the controls.
        txtMiniLog = new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.Fixed3D, BackColor = Palette.LogBackground,
            Font = new Font("Courier New", 8.25F), ScrollBars = RichTextBoxScrollBars.Vertical, MinimumSize = new Size(0, 40),
            DetectUrls = false, // RichEdit's fixed link color is unreadable on a dark background.
            TabStop = false, AccessibleName = "Latest activity", Visible = false // hidden until Show latest activity is ticked
        };

        var controlScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty }; // scrollbar only when needed
        // Docked controls lay out last-added first: the controls take the top, the mini log fills the rest.
        controlScroll.Controls.Add(txtMiniLog);
        controlScroll.Controls.Add(controlLayout);

        connectionCard = Card("connectionPanel");
        connectionCard.Controls.Add(controlScroll);

        shell = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8), ColumnCount = 1, RowCount = 1, BackColor = Palette.Background };
        shell.Controls.Add(connectionCard, 0, 0);

        Text = "Aether — Private network client";
        AutoScaleDimensions = new SizeF(96F, 96F); // without this, AutoScaleMode.Dpi does nothing and text renders tiny on high-DPI screens
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Palette.Background;
        Size = new Size(520, 720);
        FormBorderStyle = FormBorderStyle.FixedSingle; // size is locked; only Show latest activity changes the height
        MaximizeBox = false;
        MinimumSize = new Size(460, 540); // sized for the hidden log; ShowLog grows it
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        // Docked controls lay out last-added first: the menu takes the top, then the shell fills the rest.
        Controls.Add(shell);
        Controls.Add(statusBar);
        Controls.Add(menu);
        MainMenuStrip = menu;
    }
}
