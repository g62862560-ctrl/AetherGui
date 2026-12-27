using System.Reflection;
using AetherGui;
using Microsoft.Win32;

static class AppearanceChecks
{
    public static void Run(Action<bool, string> check)
    {
        using var settings = Registry.CurrentUser.CreateSubKey(@"Software\AetherGui");
        var savedTheme = settings.GetValue("Theme");
        var savedKind = savedTheme is null ? RegistryValueKind.Unknown : settings.GetValueKind("Theme");
        try
        {
            settings.DeleteValue("Theme", throwOnMissingValue: false);
            using var form = new Form1();
            var theme = (CheckBox)form.Controls.Find("chkTheme", searchAllChildren: true).Single();
            var log = GetField<RichTextBox>(form, "txtMiniLog");
            var status = GetField<Label>(form, "lblStatus");
            typeof(Form1).GetMethod("Log", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)])!
                .Invoke(form, ["Could not start the core"]);
            var logText = log.Text;

            check(!theme.Checked && theme.AccessibleName == "Dark theme" && theme.TabStop && form.BackColor == SystemColors.Control,
                "Appearance defaults to Windows light and exposes a keyboard-focusable Dark theme checkbox");
            theme.Checked = true;
            check(settings.GetValue("Theme") is 1, "Dark theme selection is persisted");
            if (!SystemInformation.HighContrast)
            {
                check(form.BackColor == Palette.DarkBackground && log.BackColor == Palette.DarkLogBackground
                    && status.ForeColor == Palette.DarkDisconnected && log.Text == logText,
                    "Dark mode updates the form, status and log without clearing activity");
                log.Select(0, 1);
                check(log.SelectionColor.ToArgb() == Palette.DarkText.ToArgb(), "Existing log text remains readable in Dark mode");
            }
            else check(form.BackColor == SystemColors.Control, "Windows contrast theme overrides the saved Dark choice");

            using var reopened = new Form1();
            check(((CheckBox)reopened.Controls.Find("chkTheme", true).Single()).Checked, "A new window restores the saved Dark preference");
            theme.Checked = false;
            check(form.BackColor == SystemColors.Control && log.BackColor == SystemColors.Window
                && log.Text == logText && settings.GetValue("Theme") is 0, "The toggle restores Windows light without clearing activity");

            var notice = GetField<ToolStripMenuItem>(form, "btnUpdateNotice");
            check(!notice.Available, "No update notice before a check finds one");
            var core = Aether.PinnedCoreVersion;
            form.ShowUpdateNotice(new(core, core, new Version(99, 0, 0), null));
            check(notice.Available && notice.Text == "Update 99.0.0" && notice.Image is not null
                && notice.Alignment == ToolStripItemAlignment.Right && notice.AccessibleName!.Contains("available"),
                "A newer release shows an update icon with its version in the menu bar");
            form.ShowUpdateNotice(new(core, core, Aether.AppVersion, null));
            check(!notice.Available, "The notice goes away once everything is up to date");

            using var toggle = new ToggleSwitch("Paint check")
            {
                Size = new Size(180, 22),
                BackColor = Color.FromArgb(31, 47, 63)
            };
            using var bitmap = new Bitmap(toggle.Width, toggle.Height);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.Magenta);
            toggle.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            check(bitmap.GetPixel(0, 0).ToArgb() == toggle.BackColor.ToArgb(),
                "Toggle repaint clears pixels exposed by scrolling");
        }
        finally
        {
            if (savedTheme is null) settings.DeleteValue("Theme", throwOnMissingValue: false);
            else settings.SetValue("Theme", savedTheme, savedKind);
        }
    }

    private static T GetField<T>(Form1 form, string name) =>
        (T)typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
}
