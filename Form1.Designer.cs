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
    internal static readonly Color DarkAccent = ColorTranslator.FromHtml("#70BFFF");
    internal static readonly Color DarkConnected = ColorTranslator.FromHtml("#86EFAC");
    internal static readonly Color DarkConnecting = ColorTranslator.FromHtml("#FCD34D");
    internal static readonly Color DarkDisconnected = ColorTranslator.FromHtml("#FCA5A5");

    // The light palette also supplies semantic colors before the home window applies its appearance.
    public static Color Background => SystemColors.Control;
    public static Color LogBackground => SystemColors.Window;
    public static Color MutedText { get; } = ColorTranslator.FromHtml("#777777");
    public static Color Accent { get; } = ColorTranslator.FromHtml("#0078D4");
    public static Color Connected { get; } = ColorTranslator.FromHtml("#008000");
    public static Color Connecting { get; } = ColorTranslator.FromHtml("#D66B00");
    public static Color Disconnected { get; } = ColorTranslator.FromHtml("#C42B1C");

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
    private ToolStripMenuItem btnUpdateNotice = null!;
    private Label lblStatus = null!;
    private TableLayoutPanel statCards = null!; // shown only while connected
    private Label statPing = null!, statHistory = null!;
    private Button btnPing = null!, btnNewScan = null!; // under the stats, only while connected
    private Label lblLastReason = null!; // why the last connection ended
    private ToolStripMenuItem chkShareLan = null!, btnClearCache = null!, btnResetIdentity = null!;
    private PictureBox exitFlag = null!;
    private Label exitText = null!;
    private FlowLayoutPanel exitPanel = null!;
    private ToolStripStatusLabel lblProxyInfo = null!;
    private ToolStripMenuItem btnReset = null!;
    private Label lblProtocol = null!;
    private ComboBox cboProtocol = null!;
    private Label lblScan = null!;
    private ComboBox cboScan = null!;
    private RichTextBox txtMiniLog = null!;
    private Button btnCopyLog = null!;
    private ToolStripMenuItem chkStartup = null!;
    private CheckBox chkSysProxy = null!, chkDirectIran = null!;
    private CheckBox chkTun = null!;
    private CheckBox chkShowLog = null!;
    private CheckBox chkTheme = null!;
    private ToolStripMenuItem chkPsiphon = null!;
    private ProgressBar prgConnecting = null!;
    private Label lblStage = null!;
    private TableLayoutPanel shell = null!, controlLayout = null!, logPanel = null!;
    private Panel connectionCard = null!;
    private MenuStrip menu = null!;
    private ToolStripMenuItem mnuOperator = null!;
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

    // Small card: a muted caption over a bold value; the value label is returned so its text and color can change.
    private static Label StatCard(TableLayoutPanel row, string caption, int column)
    {
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Margin = new Padding(3), Padding = new Padding(4), BackColor = Palette.LogBackground };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.Paint += (_, e) => ControlPaint.DrawBorder3D(e.Graphics, card.ClientRectangle, Border3DStyle.Etched);
        card.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Palette.MutedText, Tag = Palette.MutedText });
        var value = new Label { Text = "-", AutoSize = true, Anchor = AnchorStyles.Left, Font = new Font("Segoe UI", 11F, FontStyle.Bold), AccessibleName = caption };
        card.Controls.Add(value);
        row.Controls.Add(card, column, 0);
        return value;
    }

    private TableLayoutPanel Section(TableLayoutPanel parent, string title, int columns = 1)
    {
        var group = new GroupBox
        {
            Text = title, Font = new Font("Segoe UI Semibold", 9F), AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            Padding = new Padding(12, 6, 12, 10), Margin = new Padding(0, 0, 0, 10)
        };
        var rows = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            Font = Font, ColumnCount = columns, Margin = Padding.Empty
        };
        if (columns == 2) rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        group.Controls.Add(rows);
        parent.Controls.Add(group);
        return rows;
    }

    private static void AddSetting(TableLayoutPanel rows, Label label, Control input)
    {
        label.Anchor = AnchorStyles.Left;
        label.Margin = input.Margin = new Padding(0, 0, 0, 8);
        input.MinimumSize = new Size(0, 26);
        rows.Controls.Add(label);
        rows.Controls.Add(input);
    }

    private void InitializeComponent()
    {
        SuspendLayout();
        RightToLeft = RightToLeft.No;
        RightToLeftLayout = false;
        Font = new Font("Segoe UI", 9F);

        // One large, plain Windows Connect button in the middle; Next shows only while connecting.
        btnConnect = new Button
        {
            Text = "Connect", AccessibleName = "Connect securely", Height = 40, Dock = DockStyle.Top,
            Margin = new Padding(0, 8, 0, 0), Font = new Font("Segoe UI Semibold", 11F), UseVisualStyleBackColor = true
        };
        btnConnect.Click += btnConnect_Click;
        btnReset = new ToolStripMenuItem("&Reset order and connect") { AccessibleDescription = "Forget the learned speeds and order, then connect with Auto" };
        btnReset.Click += btnReset_Click;
        btnNextProtocol = ClassicButton("Skip to &next protocol");
        btnNextProtocol.AccessibleName = "Next protocol";
        btnNextProtocol.Anchor = AnchorStyles.None;
        btnNextProtocol.Margin = new Padding(0, 8, 0, 0);
        btnNextProtocol.Enabled = btnNextProtocol.Visible = false;
        btnNextProtocol.AccessibleDescription = "Stop the current protocol attempt and try the next one";
        btnNextProtocol.Click += btnNextProtocol_Click;
        var actionRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actionRow.Controls.Add(btnConnect, 0, 0);
        actionRow.Controls.Add(btnNextProtocol, 0, 1);
        numTrySeconds = new NumericUpDown
        {
            Minimum = 5, Maximum = 3600, AutoSize = false, Size = new Size(82, 26), Margin = Padding.Empty,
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
        btnUpdates.Click += async (_, _) => await CheckUpdatesAsync();
        btnUpdateNotice = new ToolStripMenuItem { Alignment = ToolStripItemAlignment.Right, Available = false, ImageScaling = ToolStripItemImageScaling.None };
        btnUpdateNotice.Click += async (_, _) => { if (_updates is { } found) await OfferUpdatesAsync(found); };

        // The connected protocol's history on this device; empty while not connected.
        lblStatus = new Label { Text = "●  Disconnected", ForeColor = Palette.Disconnected, AutoSize = true, Margin = new Padding(0, 0, 0, 0), AccessibleName = "Connection status: Disconnected" };
        lblProxyInfo = new ToolStripStatusLabel($"Local proxy: 127.0.0.1:{Aether.ProxyPort}") { Spring = false, TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "Local proxy information" };
        statusBar = new StatusStrip { RenderMode = ToolStripRenderMode.System, BackColor = Palette.Background, SizingGrip = false };
        statusBar.Items.Add(lblProxyInfo);
        statusBar.Items.Add(new ToolStripStatusLabel($"v{Aether.AppVersion}  ") { Spring = true, TextAlign = ContentAlignment.MiddleRight });
        var lnkGitHub = new ToolStripStatusLabel("GitHub") { IsLink = true, ToolTipText = "Source code on GitHub", AccessibleName = "Source code on GitHub" };
        lnkGitHub.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://github.com/{Aether.GuiRepo}") { UseShellExecute = true });
        statusBar.Items.Add(lnkGitHub);
        prgConnecting = new ProgressBar
        {
            Style = ProgressBarStyle.Continuous, Maximum = (int)ConnectionStage.Connected,
            MarqueeAnimationSpeed = 30, Dock = DockStyle.Top, Height = 8, Visible = false,
            Margin = new Padding(0, 5, 0, 0)
        };
        lblStage = new Label
        {
            AutoSize = true, Dock = DockStyle.Top, Visible = false, Margin = new Padding(0, 4, 0, 0),
            AccessibleRole = AccessibleRole.StatusBar, UseMnemonic = false
        };

        lblProtocol = new Label { Text = "Protocol", AutoSize = true, Margin = new Padding(0, 8, 0, 2) };
        cboProtocol = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, DropDownWidth = 360, Margin = new Padding(0, 0, 0, 4), AccessibleName = "Connection protocol", DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 20 };
        cboProtocol.DrawItem += DrawProtocolItem;
        lblScan = new Label { Text = "Server search", AutoSize = true, Margin = new Padding(0, 6, 0, 2) };
        cboScan = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, DropDownWidth = 360, Margin = new Padding(0, 0, 0, 4), AccessibleName = "Server search mode" };
        cboScan.DrawMode = DrawMode.OwnerDrawFixed;
        cboScan.ItemHeight = cboProtocol.ItemHeight;
        cboScan.DrawItem += (_, e) =>
        {
            e.DrawBackground();
            if (e.Index >= 0)
                TextRenderer.DrawText(e.Graphics, cboScan.GetItemText(cboScan.Items[e.Index]), e.Font, e.Bounds,
                    e.ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            e.DrawFocusRectangle();
        };

        chkSysProxy = new ToggleSwitch("Windows system proxy");
        chkStartup = new ToolStripMenuItem("&Connect on startup") { CheckOnClick = true };
        chkPsiphon = new ToolStripMenuItem("Open &Psiphon after connecting") { CheckOnClick = true };
        chkShareLan = new ToolStripMenuItem("Share proxy on local &network")
        { AccessibleDescription = "Other devices on your network can use this PC's proxy; it has no password" };
        btnClearCache = new ToolStripMenuItem("&Clear cache") { AccessibleDescription = "Forget saved gateways and the Tor/Psiphon caches" };
        btnResetIdentity = new ToolStripMenuItem("Reset WARP &identity...") { AccessibleDescription = "Delete the WARP accounts; a new one is registered on the next connect" };

        mnuOperator = new ToolStripMenuItem("Internet pro&vider") { AccessibleDescription = "Auto starts with the protocols that usually work on this provider" };
        mnuOperator.DropDownOpening += (_, _) => FillOperatorMenu();
        menu = new MenuStrip { RenderMode = ToolStripRenderMode.System, BackColor = Palette.Background, Dock = DockStyle.Top, ShowItemToolTips = true };
        menu.Items.AddRange([
            new ToolStripMenuItem("&Options", null, mnuOperator, chkStartup, chkPsiphon, chkShareLan),
            new ToolStripMenuItem("&Tools", null, btnReset, new ToolStripSeparator(), btnCoreSettings, btnCoreInput, btnInfo, new ToolStripSeparator(), btnClearCache, btnResetIdentity),
            new ToolStripMenuItem("&Help", null, btnUpdates), btnUpdateNotice]);

        var status = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        status.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        status.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        lblStatus.Anchor = AnchorStyles.Left;
        status.Controls.Add(lblStatus, 0, 0);

        var tryRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = false, Margin = Padding.Empty };
        // NumericUpDown forces its native font height. Center its borderless editor
        // in a DPI-scaled frame matching the two combo boxes.
        var retryFrame = new TableLayoutPanel { Size = new Size(82, 26), Margin = Padding.Empty, Padding = new Padding(3, 0, 3, 0), ColumnCount = 1, RowCount = 1 };
        numTrySeconds.BorderStyle = BorderStyle.None;
        retryFrame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        retryFrame.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        numTrySeconds.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        retryFrame.Paint += (_, e) => ControlPaint.DrawBorder(e.Graphics, retryFrame.ClientRectangle,
            SystemInformation.HighContrast ? SystemColors.WindowText : DarkAppearance ? Palette.DarkMutedText : Color.FromArgb(181, 181, 181),
            ButtonBorderStyle.Solid);
        retryFrame.Controls.Add(numTrySeconds);

        tryRow.Controls.Add(retryFrame);
        tryRow.Controls.Add(new Label { Text = "seconds", AutoSize = true, Margin = new Padding(8, 5, 0, 0) });
        chkRealDelayTest = new ToggleSwitch("Real delay test")
        {
            AccessibleDescription = "Verify internet access and measure delay through the tunnel. When off, only the local proxy is checked."
        };

        // One card, like the Android app: the ping, with the protocol's history on a muted line under it.
        statCards = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 6), Visible = false, AccessibleName = "Connected protocol stats" };
        for (var i = 0; i < 2; i++) statCards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        statPing = StatCard(statCards, "Ping", 0);
        statCards.SetColumnSpan(statPing.Parent!, 2);
        statHistory = new Label { Text = "-", AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Palette.MutedText, Tag = Palette.MutedText, AccessibleName = "Protocol history" };
        statPing.Parent!.Controls.Add(statHistory);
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
        statCards.Controls.Add(btnNewScan, 1, 1);
        lblLastReason = new Label { AutoSize = true, Dock = DockStyle.Top, Visible = false, ForeColor = Palette.MutedText, Tag = Palette.MutedText, Margin = new Padding(0, 0, 0, 6), AccessibleName = "Last disconnect" };

        // Exit location: only the country flag, shown while connected. Never show the exit IP.
        exitPanel = new FlowLayoutPanel { Anchor = AnchorStyles.Right, AutoSize = true, WrapContents = false, Margin = new Padding(8, 0, 0, 0), Visible = false, AccessibleName = "Exit location" };
        exitFlag = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(22, 16), Margin = new Padding(0, 2, 4, 0) };
        exitText = new Label { AutoSize = true, Text = "-", Margin = Padding.Empty, AccessibleName = "Exit location text" };
        exitPanel.Controls.Add(exitFlag);
        exitPanel.Controls.Add(exitText);

        controlLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
        controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var connection = Section(controlLayout, "Connection");
        status.Controls.Add(exitPanel, 1, 0);
        connection.Controls.AddRange([status, prgConnecting, lblStage, actionRow, statCards, lblLastReason]);

        var settings = Section(controlLayout, "Connection Settings", 2);
        AddSetting(settings, lblProtocol, cboProtocol);
        AddSetting(settings, lblScan, cboScan);
        AddSetting(settings, new Label { Text = "Auto retry", AutoSize = true }, tryRow);
        settings.Controls.Add(chkRealDelayTest);
        settings.SetColumnSpan(chkRealDelayTest, 2);

        var network = Section(controlLayout, "Network");
        chkTun = new ToggleSwitch("TUN mode") { AccessibleName = "Full-device TUN mode" };
        chkSysProxy.Margin = new Padding(0, 0, 0, 8);
        network.Controls.Add(chkSysProxy);
        chkDirectIran = new ToggleSwitch("Iranian sites direct")
        {
            AccessibleDescription = ".ir sites, banks and common Iranian services skip the tunnel; not in TUN mode",
            Margin = Padding.Empty
        };
        network.Controls.Add(chkDirectIran);
        network.Controls.Add(new Label
        {
            Text = ".ir, banks and Iranian apps skip the tunnel · Not in TUN mode", AutoSize = true, Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 8.25F), Margin = new Padding(0, 0, 0, 8), Tag = Palette.MutedText
        });
        network.Controls.Add(chkTun);
        network.Controls.Add(new Label
        {
            Text = "All applications · Requires administrator", AutoSize = true, Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 8.25F), Margin = Padding.Empty, Tag = Palette.MutedText
        });

        var preferences = Section(controlLayout, "Preferences");
        chkShowLog = new ToggleSwitch("Show latest activity") { Margin = new Padding(0, 0, 0, 8) };
        chkTheme = new ToggleSwitch("&Dark theme")
        {
            Name = "chkTheme", AccessibleName = "Dark theme",
            AccessibleDescription = "Checked uses Dark; unchecked uses Light. Windows contrast themes take priority."
        };
        preferences.Controls.AddRange([chkShowLog, chkTheme]);

        // Small sunken log of the latest lines that fills the space left under the controls.
        txtMiniLog = new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.Fixed3D, BackColor = Palette.LogBackground,
            Font = Font, ScrollBars = RichTextBoxScrollBars.Vertical, MinimumSize = new Size(0, 40),
            DetectUrls = false, // RichEdit's fixed link color is unreadable on a dark background.
            AccessibleName = "Latest activity", Visible = false // hidden until Show latest activity is ticked
        };

        var controlScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty }; // scrollbar only when needed
        connectionCard = controlScroll;
        connectionCard.Name = "connectionPanel";
        shell = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 10, 12, 2), ColumnCount = 2 };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 0)); // the log's column in a wide window, see FitLog
        shell.Controls.Add(controlLayout, 0, 0);
        txtMiniLog.Margin = new Padding(0, 0, 0, 6);
        logPanel = new TableLayoutPanel { Name = "logPanel", Dock = DockStyle.Top, Height = MinLogHeight, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Visible = false };
        logPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        logPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        logPanel.Controls.Add(txtMiniLog, 0, 0);
        btnCopyLog = ClassicButton("Copy log");
        btnCopyLog.AccessibleDescription = "Copy the activity log with passwords and tokens removed";
        btnCopyLog.Visible = false;
        btnCopyLog.Anchor = AnchorStyles.Right;
        logPanel.Controls.Add(btnCopyLog, 0, 1);
        shell.Controls.Add(logPanel, 0, 1);
        controlScroll.Controls.Add(shell);
        Resize += (_, _) => FitLog(); // raised after the form's own layout, so the log can change columns safely
        controlLayout.SizeChanged += (_, _) => FitLogHeight();

        Text = "Aether — Private network client";
        AutoScaleDimensions = new SizeF(96F, 96F); // without this, AutoScaleMode.Dpi does nothing and text renders tiny on high-DPI screens
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Palette.Background;
        ClientSize = new Size(440, 544);
        MinimumSize = new Size(400, 360);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        // Docked controls lay out last-added first: the menu takes the top, then the shell fills the rest.
        Controls.Add(connectionCard);
        Controls.Add(statusBar);
        Controls.Add(menu);
        MainMenuStrip = menu;
        ResumeLayout(true);
    }
}
