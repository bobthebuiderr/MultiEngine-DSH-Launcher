using System.Diagnostics;
using System.Text;

namespace DSHLauncher;

internal static class Palette
{
    public static readonly Color Background = Color.FromArgb(15, 17, 23);
    public static readonly Color Surface = Color.FromArgb(22, 25, 34);
    public static readonly Color SurfaceAlt = Color.FromArgb(30, 34, 46);
    public static readonly Color Border = Color.FromArgb(44, 50, 66);
    public static readonly Color Text = Color.FromArgb(237, 240, 247);
    public static readonly Color Muted = Color.FromArgb(142, 151, 171);
    public static readonly Color Accent = Color.FromArgb(79, 140, 255);
    public static readonly Color AccentSoft = Color.FromArgb(27, 45, 78);
    public static readonly Color Success = Color.FromArgb(52, 211, 153);
    public static readonly Color Warning = Color.FromArgb(251, 191, 36);
    public static readonly Color Danger = Color.FromArgb(248, 113, 113);
}

internal static class UiTheme
{
    public static bool KeepOnTop { get; set; }

    private static Icon? _applicationIcon;
    // Keep the manifest stream alive for the lifetime of the icon; this mirrors the
    // original launcher's resource lifetime and avoids GDI+ depending on a closed stream.
    private static Stream? _applicationIconStream;

    static UiTheme()
    {
        // Mirror the original launcher's dark native menu/scrollbar preference.
        // These Windows theme APIs are optional and must never prevent startup.
        try { _ = SetPreferredAppMode(2); FlushMenuThemes(); } catch { }
    }

    public static void Apply(Control root)
    {
        root.BackColor = Palette.Background;
        root.ForeColor = Palette.Text;
        foreach (Control c in root.Controls) ApplyControl(c);
    }

    private static void ApplyControl(Control c)
    {
        switch (c)
        {
            case ModernButton:
            case RoundedCard:
            case StatusPill:
            case ModernProgressBar:
            case EngineOptionCard:
            case ModernTabStrip:
            case ModernComboBox:
            case ModernCheckBox:
                break;
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Palette.Border;
                b.FlatAppearance.MouseOverBackColor = Palette.SurfaceAlt;
                b.BackColor = Palette.Surface;
                b.ForeColor = Palette.Text;
                b.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
                b.Cursor = Cursors.Hand;
                break;
            case TextBox t:
                t.BackColor = Palette.SurfaceAlt;
                t.ForeColor = Palette.Text;
                t.BorderStyle = BorderStyle.FixedSingle;
                t.Font = new Font("Segoe UI", 9F);
                ApplyDarkControlTheme(t);
                t.HandleCreated += (_, _) => ApplyDarkControlTheme(t);
                break;
            case ComboBox cb:
                cb.Font = new Font("Segoe UI", 9.25F);
                DarkChrome.StyleDarkComboBox(cb);
                break;
            case CheckBox chk:
                chk.ForeColor = Palette.Text;
                chk.BackColor = Palette.Background;
                break;
            case RadioButton rb:
                rb.ForeColor = Palette.Text;
                rb.BackColor = Palette.Background;
                break;
            case Label l:
                if (l.Tag is Color labelColor) l.ForeColor = labelColor;
                l.BackColor = Palette.Background;
                break;
            case Panel p:
                if (p.Tag is Color color) p.BackColor = color;
                break;
            case TabControl tab:
                tab.BackColor = Palette.Background;
                tab.ForeColor = Palette.Text;
                break;
        }
        foreach (Control child in c.Controls) ApplyControl(child);
    }

    public static Label Label(string text, bool muted = false, bool title = false)
    {
        return new Label
        {
            Text = text,
            AutoSize = false,
            ForeColor = muted ? Palette.Muted : Palette.Text,
            BackColor = Palette.Background,
            Font = new Font("Segoe UI", title ? 17F : 9F, title ? FontStyle.Bold : FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft
        };
    }

    public static Button Button(string text, bool primary = false, bool danger = false)
    {
        return new ModernButton
        {
            Text = text,
            Height = 36,
            Width = 118,
            IsPrimary = primary,
            IsDanger = danger,
            Font = new Font("Segoe UI", 9.25F, primary ? FontStyle.Bold : FontStyle.Regular)
        };
    }

    private static void ApplyDarkTitleBar(Form f)
    {
        try
        {
            int useDark = 1;
            var result = DwmSetWindowAttribute(f.Handle, 20, ref useDark, sizeof(int));
            int captionColor = (Palette.Background.B << 16) | (Palette.Background.G << 8) | Palette.Background.R;
            _ = DwmSetWindowAttribute(f.Handle, 35, ref captionColor, sizeof(int));
            int roundPref = 2;
            _ = DwmSetWindowAttribute(f.Handle, 33, ref roundPref, sizeof(int));
            if (result != 0) _ = DwmSetWindowAttribute(f.Handle, 19, ref useDark, sizeof(int));
        }
        catch { }
    }

    private static void ApplyDarkControlTheme(Control control)
    {
        try { _ = SetWindowTheme(control.Handle, "DarkMode_Explorer", null); control.Invalidate(); } catch { }
    }

    private static Icon? GetApplicationIcon()
    {
        if (_applicationIcon != null) return _applicationIcon;
        try
        {
            _applicationIconStream = typeof(UiTheme).Assembly.GetManifestResourceStream("DSHLauncher.app.ico");
            if (_applicationIconStream != null) _applicationIcon = new Icon(_applicationIconStream);
        }
        catch { }
        return _applicationIcon;
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "SetWindowTheme", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int mode);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    public static void ConfigureForm(Form f, string title, Size size, Size? minimum = null)
    {
        // Layouts are authored at 96 DPI. With these two settings WinForms scales every control, location and font to the monitor's
        // DPI (150% / 200% displays, Windows font scaling) instead of leaving fixed-pixel layouts tiny or clipped.
        f.AutoScaleDimensions = new SizeF(96F, 96F);
        f.AutoScaleMode = AutoScaleMode.Dpi;
        f.Text = title;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.ClientSize = size;
        f.MinimumSize = minimum ?? size;
        f.BackColor = Palette.Background;
        f.ForeColor = Palette.Text;
        f.Font = new Font("Segoe UI", 9F);
        f.ShowIcon = true;
        f.Icon = GetApplicationIcon();
        f.TopMost = KeepOnTop;
        f.HandleCreated += (_, _) => ApplyDarkTitleBar(f);
    }
}
