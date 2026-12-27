namespace AetherGui;

public partial class Form1
{
    private static readonly Color NextButtonFill = ColorTranslator.FromHtml("#D6ECF8");
    private bool DarkAppearance => chkTheme.Checked && !SystemInformation.HighContrast;
    private Color AppearanceText => DarkAppearance ? Palette.DarkText : SystemInformation.HighContrast ? SystemColors.ControlText : Color.FromArgb(23, 23, 23);
    private Color AppearanceBackground => DarkAppearance ? Palette.DarkBackground : Palette.Background;
    private Color AppearanceSurface => DarkAppearance ? Palette.DarkLogBackground : Palette.LogBackground;

    private void InitializeAppearance()
    {
        chkTheme.Checked = Palette.UseDarkTheme;
        chkTheme.CheckedChanged += (_, _) =>
        {
            Palette.UseDarkTheme = chkTheme.Checked;
            ApplyAppearance();
        };
        SystemColorsChanged += (_, _) => ApplyAppearance();
        ApplyAppearance();
    }

    private Color AppearanceColor(Color color)
    {
        if (SystemInformation.HighContrast) return SystemColors.WindowText;
        if (color == Color.DarkOrange) color = Palette.Connecting;
        if (color == Color.Blue) color = Palette.Accent;
        if (!DarkAppearance) return color;
        return color == Palette.Connected ? Palette.DarkConnected
            : color == Palette.Connecting ? Palette.DarkConnecting
            : color == Palette.Disconnected ? Palette.DarkDisconnected
            : color == Palette.MutedText ? Palette.DarkMutedText
            : color == Palette.Accent ? Palette.DarkAccent
            : Palette.DarkText;
    }

    private void ApplyAppearance()
    {
        if (Disposing || IsDisposed) return;
        bool dark = DarkAppearance;
        BackColor = shell.BackColor = connectionCard.BackColor = AppearanceBackground;
        ForeColor = AppearanceText;
        StyleControls(this);
        numTrySeconds.Parent!.BackColor = AppearanceSurface;
        menu.Renderer = dark ? new DarkRenderer() : new ToolStripSystemRenderer();
        menu.BackColor = AppearanceBackground;
        menu.ForeColor = AppearanceText;
        foreach (var link in statusBar.Items.OfType<ToolStripStatusLabel>().Where(item => item.IsLink))
            link.LinkColor = link.VisitedLinkColor = AppearanceColor(Palette.Accent);
        statusBar.BackColor = AppearanceBackground;
        statusBar.ForeColor = AppearanceText;
        ApplyUpdateNoticeAppearance();
        ApplyStatusAppearance();
        foreach (var card in statCards.Controls.OfType<TableLayoutPanel>())
        {
            card.BackColor = AppearanceSurface;
            foreach (Label label in card.Controls)
                label.ForeColor = label.Tag is Color color ? AppearanceColor(color) : AppearanceText;
        }
        foreach (var control in new Control[] { numTrySeconds, cboProtocol, cboScan })
        {
            control.BackColor = AppearanceSurface;
            control.ForeColor = dark ? Palette.DarkText : SystemColors.WindowText;
        }
        cboProtocol.FlatStyle = cboScan.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.Standard;
        ApplyActionAppearance(btnNextProtocol, NextButtonFill);
        ApplyConnectAppearance();
        ApplyLogAppearance();
        Invalidate(true);
    }

    // Drawn, because the UI font has no update glyph: an up arrow on an accent disc.
    private void ApplyUpdateNoticeAppearance()
    {
        var accent = AppearanceColor(Palette.Accent);
        float size = LogicalToDeviceUnits(16);
        var icon = new Bitmap((int)size, (int)size);
        using (var g = Graphics.FromImage(icon))
        using (var disc = new SolidBrush(accent))
        using (var arrow = new Pen(AppearanceBackground, size / 8))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(disc, 0, 0, size - 1, size - 1);
            float mid = (size - 1) / 2, top = size * 0.22f, wing = size * 0.22f;
            g.DrawLine(arrow, mid, top, mid, size * 0.74f);
            g.DrawLines(arrow, [new PointF(mid - wing, top + wing), new PointF(mid, top), new PointF(mid + wing, top + wing)]);
        }
        var old = btnUpdateNotice.Image;
        btnUpdateNotice.Image = icon;
        old?.Dispose();
        btnUpdateNotice.ForeColor = accent;
    }

    private void ApplyStatusAppearance() => lblStatus.ForeColor = SystemInformation.HighContrast
        ? SystemColors.ControlText
        : AppearanceColor(lblStatus.Tag is Color status ? status : Palette.Disconnected);

    private void ApplyActionAppearance(Button button, Color lightFill)
    {
        bool dark = DarkAppearance;
        bool systemFill = SystemInformation.HighContrast || (!dark && lightFill.IsEmpty);
        button.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.Standard;
        button.FlatAppearance.BorderColor = dark ? Palette.DarkMutedText : Color.Empty;
        button.BackColor = systemFill ? SystemColors.Control : dark ? Palette.DarkLogBackground : lightFill;
        button.ForeColor = AppearanceText;
        button.UseVisualStyleBackColor = systemFill;
    }

    private void ApplyConnectAppearance() => ApplyActionAppearance(btnConnect, Color.Empty);

    private void StyleControls(Control root)
    {
        root.RightToLeft = RightToLeft.No;
        if (root is Form form)
        {
            form.RightToLeftLayout = false;
            form.BackColor = AppearanceBackground;
            form.ForeColor = AppearanceText;
        }
        foreach (Control child in root.Controls)
        {
            if (child is Label label)
                label.ForeColor = label.Tag is Color tone ? AppearanceColor(tone) : AppearanceText;
            else if (child is Button button) ApplyActionAppearance(button, Color.Empty);
            else if (child is TextBoxBase or ListBox or ComboBox or NumericUpDown)
            {
                if (child == txtMiniLog) continue;
                child.BackColor = AppearanceSurface;
                child.ForeColor = AppearanceText;
                if (child is ComboBox box) box.FlatStyle = DarkAppearance ? FlatStyle.Flat : FlatStyle.Standard;
            }
            else if (child is ToolStrip strip)
            {
                foreach (ToolStripMenuItem item in strip.Items.OfType<ToolStripMenuItem>())
                {
                    item.ForeColor = AppearanceText;
                    item.DropDown.BackColor = AppearanceBackground;
                    item.DropDown.ForeColor = AppearanceText;
                    foreach (ToolStripItem entry in item.DropDownItems) entry.ForeColor = AppearanceText;
                }
            }
            else
            {
                if (child is TabPage or GroupBox) child.BackColor = AppearanceBackground;
                child.ForeColor = AppearanceText;
                StyleControls(child);
            }
        }
    }

    private sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) => RoundedEdges = false;
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            => e.Graphics.Clear(Palette.DarkBackground);
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected || e.Item.Pressed)
                e.Graphics.FillRectangle(SystemBrushes.Highlight, new Rectangle(Point.Empty, e.Item.Size));
        }
        private sealed class DarkColors : ProfessionalColorTable
        {
            public override Color ImageMarginGradientBegin => Palette.DarkLogBackground;
            public override Color ImageMarginGradientMiddle => Palette.DarkLogBackground;
            public override Color ImageMarginGradientEnd => Palette.DarkLogBackground;
            public override Color ToolStripDropDownBackground => Palette.DarkBackground;
        }
    }

    // Log colors are stored in the RichTextBox document, not inherited from the control.
    private void ApplyLogAppearance()
    {
        if (txtMiniLog.BackColor == AppearanceSurface && txtMiniLog.ForeColor == (DarkAppearance ? Palette.DarkText : SystemColors.WindowText)) return;
        int start = txtMiniLog.SelectionStart, length = txtMiniLog.SelectionLength;
        txtMiniLog.BackColor = AppearanceSurface;
        txtMiniLog.ForeColor = DarkAppearance ? Palette.DarkText : SystemColors.WindowText;
        if (txtMiniLog.TextLength > 0)
        {
            txtMiniLog.SelectAll();
            txtMiniLog.SelectionColor = txtMiniLog.ForeColor;
        }
        txtMiniLog.Select(start, length);
    }
}

// Retain the native CheckBox accessibility provider, mnemonic and Space handling.
internal sealed class ToggleSwitch : CheckBox
{
    private readonly System.Windows.Forms.Timer slide = new() { Interval = 15 };
    private float position;

    public ToggleSwitch(string caption)
    {
        Text = caption;
        AccessibleName = caption.Replace("&", "");
        Dock = DockStyle.Top;
        AutoSize = false;
        Height = 22;
        Margin = Padding.Empty;
        SetStyle(ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        slide.Tick += (_, _) =>
        {
            position = Math.Clamp(position + (Checked ? .2f : -.2f), 0, 1);
            if (position == 0 || position == 1) slide.Stop();
            Invalidate();
        };
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        if (Visible && IsHandleCreated && SystemInformation.UIEffectsEnabled && !SystemInformation.HighContrast)
            slide.Start();
        else { slide.Stop(); position = Checked ? 1 : 0; }
        base.OnCheckedChanged(e);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) slide.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // User-painted controls must erase their surface when an AutoScroll panel
        // moves them. Otherwise pixels from the controls that previously occupied
        // this screen position remain visible behind the switch.
        OnPaintBackground(e);
        int h = LogicalToDeviceUnits(18);
        var bounds = ClientRectangle;
        bounds.Inflate(-1, 0);
        DrawTrack(e.Graphics, bounds, h, Checked, Enabled, position);
        bounds.Width -= 2 * h + 8;
        TextRenderer.DrawText(e.Graphics, Text, Font, bounds, Enabled ? ForeColor : SystemColors.GrayText,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
            (ShowKeyboardCues ? 0 : TextFormatFlags.HidePrefix));
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle, ForeColor, BackColor);
    }

    internal static void DrawTrack(Graphics g, Rectangle row, int height, bool on, bool enabled, float offset)
    {
        int h = Math.Min(height, row.Height - 2);
        if (h < 4) return;
        int x = row.Right - 2 * h, y = row.Top + (row.Height - h) / 2, pad = Math.Max(2, h / 9);
        var old = g.SmoothingMode;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        bool contrast = SystemInformation.HighContrast;
        using var fill = new SolidBrush(contrast ? SystemColors.WindowText :
            !enabled ? Color.DarkGray : on ? Palette.Accent : Color.FromArgb(120, 120, 120));
        using var thumb = new SolidBrush(contrast ? SystemColors.Window : Color.White);
        g.FillEllipse(fill, x, y, h, h);
        g.FillEllipse(fill, x + h, y, h, h);
        g.FillRectangle(fill, x + h / 2f, y, h, h);
        g.FillEllipse(thumb, x + pad + offset * h, y + pad, h - 2 * pad, h - 2 * pad);
        g.SmoothingMode = old;
    }
}
