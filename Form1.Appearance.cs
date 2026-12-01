namespace AetherGui;

public partial class Form1
{
    private static readonly Color ResetButtonFill = ColorTranslator.FromHtml("#E6DCFA");
    private static readonly Color NextButtonFill = ColorTranslator.FromHtml("#D6ECF8");
    private bool DarkAppearance => chkTheme.Checked && !SystemInformation.HighContrast;
    private Color AppearanceText => DarkAppearance ? Palette.DarkText : SystemColors.ControlText;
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
        // Keep the native menu's selection and dropdown colors paired with Windows text colors.
        menu.BackColor = SystemColors.Menu;
        menu.ForeColor = SystemColors.MenuText;
        statusBar.BackColor = AppearanceBackground;
        statusBar.ForeColor = AppearanceText;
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
        ApplyActionAppearance(btnReset, ResetButtonFill);
        ApplyActionAppearance(btnNextProtocol, NextButtonFill);
        ApplyConnectAppearance();
        ApplyLogAppearance();
        Invalidate(true);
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

    private void ApplyConnectAppearance()
    {
        ApplyActionAppearance(btnConnect, Color.Empty);
        if (SystemInformation.HighContrast) _buttonTimer.Stop();
        else if (_buttonClock.IsRunning)
        {
            btnConnect.BackColor = LightColors[0];
            btnConnect.ForeColor = Color.Black;
            btnConnect.UseVisualStyleBackColor = false;
            if (SystemInformation.UIEffectsEnabled) _buttonTimer.Start();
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
