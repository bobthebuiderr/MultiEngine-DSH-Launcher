using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DSHLauncher;

internal static class RoundedGraphics
{
    public static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(2, radius * 2);
        var r = new Rectangle(bounds.X, bounds.Y, d, d);
        path.AddArc(r, 180, 90);
        r.X = bounds.Right - d;
        path.AddArc(r, 270, 90);
        r.Y = bounds.Bottom - d;
        path.AddArc(r, 0, 90);
        r.X = bounds.Left;
        path.AddArc(r, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal static class DarkChrome
{
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);

    public static void ApplyDarkScrollbars(Control control)
    {
        void Apply()
        {
            if (control.IsDisposed || !control.IsHandleCreated) return;
            try { _ = SetWindowTheme(control.Handle, "DarkMode_Explorer", null); } catch { }
        }
        if (control.IsHandleCreated) Apply();
        control.HandleCreated += (_, _) => Apply();
    }

    public static void StyleDarkComboBox(ComboBox cb)
    {
        cb.FlatStyle = FlatStyle.Flat;
        cb.BackColor = Palette.SurfaceAlt;
        cb.ForeColor = Palette.Text;
        cb.DrawMode = DrawMode.OwnerDrawFixed;
        cb.ItemHeight = 24;
        ApplyDarkScrollbars(cb);
        cb.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using var bg = new SolidBrush(selected ? Palette.AccentSoft : Palette.SurfaceAlt);
            e.Graphics.FillRectangle(bg, e.Bounds);
            var text = cb.GetItemText(cb.Items[e.Index]) ?? "";
            var rect = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(10, e.Bounds.Width - 14), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, text, cb.Font, rect, selected ? Color.White : Palette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
    }
}

internal sealed class RoundedCard : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 10;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = Palette.Surface;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Palette.Border;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int BorderThickness { get; set; } = 1;

    public RoundedCard()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Background;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Palette.Background);

        var rect = new Rectangle(1, 1, Math.Max(4, Width - 3), Math.Max(4, Height - 3));
        using var path = RoundedGraphics.CreateRoundedRect(rect, CornerRadius);
        using var fill = new SolidBrush(FillColor);
        g.FillPath(fill, path);
        if (BorderThickness > 0)
        {
            using var pen = new Pen(BorderColor, BorderThickness);
            g.DrawPath(pen, path);
        }
    }
}

internal sealed class ModernButton : Button
{
    private bool _hover;
    private bool _pressed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsPrimary { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsDanger { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 8;

    public ModernButton()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Height = 36;
        Width = 118;
        Font = new Font("Segoe UI", 9.25F, FontStyle.Regular);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs mevent) { _pressed = true; Invalidate(); base.OnMouseDown(mevent); }
    protected override void OnMouseUp(MouseEventArgs mevent) { _pressed = false; Invalidate(); base.OnMouseUp(mevent); }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Palette.Background);

        Color fill, border, text;
        if (!Enabled)
        {
            fill = Palette.Surface;
            border = Palette.Border;
            text = Palette.Muted;
        }
        else if (IsPrimary)
        {
            fill = _pressed ? Color.FromArgb(45, 108, 224) : _hover ? Color.FromArgb(72, 136, 255) : Palette.Accent;
            border = fill;
            text = Color.White;
        }
        else if (IsDanger)
        {
            fill = _pressed ? Color.FromArgb(148, 38, 46) : _hover ? Color.FromArgb(186, 48, 58) : Color.FromArgb(62, 27, 33);
            border = Palette.Danger;
            text = Color.FromArgb(255, 224, 226);
        }
        else
        {
            fill = _pressed ? Palette.Surface : _hover ? Color.FromArgb(39, 44, 58) : Palette.SurfaceAlt;
            border = _hover ? Color.FromArgb(75, 85, 108) : Palette.Border;
            text = Palette.Text;
        }

        var rect = new Rectangle(1, 1, Math.Max(4, Width - 3), Math.Max(4, Height - 3));
        using var path = RoundedGraphics.CreateRoundedRect(rect, CornerRadius);
        using var fillBrush = new SolidBrush(fill);
        using var borderPen = new Pen(border, 1f);
        g.FillPath(fillBrush, path);
        g.DrawPath(borderPen, path);

        TextRenderer.DrawText(
            g,
            Text.Replace("&&", "&"),
            Font,
            rect,
            text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class ModernTabStrip : Control
{
    private readonly List<string> _titles = [];
    private readonly List<Rectangle> _rects = [];
    private int _selectedIndex;
    private int _hoverIndex = -1;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value < 0 || value >= _titles.Count || value == _selectedIndex) return;
            _selectedIndex = value;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? SelectedIndexChanged;

    public ModernTabStrip()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 42;
        Cursor = Cursors.Hand;
        BackColor = Palette.Surface;
    }

    public void AddTab(string title)
    {
        _titles.Add(title);
        RecalcRects();
        Invalidate();
    }

    private void RecalcRects()
    {
        _rects.Clear();
        var x = 8;
        using var font = new Font("Segoe UI", 9.25F, FontStyle.Bold);
        foreach (var t in _titles)
        {
            var measured = TextRenderer.MeasureText(t, font);
            var w = Math.Max(104, measured.Width + 28);
            _rects.Add(new Rectangle(x, 6, w, Height - 12));
            x += w + 6;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        RecalcRects();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var idx = -1;
        for (var i = 0; i < _rects.Count; i++)
            if (_rects[i].Contains(e.Location)) { idx = i; break; }
        if (idx != _hoverIndex) { _hoverIndex = idx; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverIndex != -1) { _hoverIndex = -1; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        for (var i = 0; i < _rects.Count; i++)
            if (_rects[i].Contains(e.Location)) { SelectedIndex = i; break; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Palette.Surface);

        using var sepPen = new Pen(Palette.Border, 1f);
        g.DrawLine(sepPen, 0, Height - 1, Width, Height - 1);

        using var activeFont = new Font("Segoe UI", 9.25F, FontStyle.Bold);
        using var normalFont = new Font("Segoe UI", 9.25F, FontStyle.Regular);

        for (var i = 0; i < _titles.Count && i < _rects.Count; i++)
        {
            var r = _rects[i];
            var selected = i == _selectedIndex;
            var hover = i == _hoverIndex;

            if (selected || hover)
            {
                using var path = RoundedGraphics.CreateRoundedRect(r, 8);
                using var fill = new SolidBrush(selected ? Palette.AccentSoft : Palette.SurfaceAlt);
                g.FillPath(fill, path);
                if (selected)
                {
                    using var border = new Pen(Palette.Accent, 1f);
                    g.DrawPath(border, path);
                }
            }

            TextRenderer.DrawText(
                g,
                _titles[i],
                selected ? activeFont : normalFont,
                r,
                selected ? Color.White : hover ? Palette.Text : Palette.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }
}

internal sealed class StatusPill : Control
{
    private string _label = "";
    private Color _dotColor = Palette.Muted;
    private bool _showDot = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string PillText { get => _label; set { if (_label == value) return; _label = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DotColor { get => _dotColor; set { if (_dotColor == value) return; _dotColor = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowDot { get => _showDot; set { if (_showDot == value) return; _showDot = value; Invalidate(); } }

    public StatusPill()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular);
        Height = 30;
        Width = 200;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Palette.Surface);

        var rect = new Rectangle(1, 1, Math.Max(4, Width - 3), Math.Max(4, Height - 3));
        using var path = RoundedGraphics.CreateRoundedRect(rect, 14);
        using var fill = new SolidBrush(Palette.SurfaceAlt);
        using var border = new Pen(Palette.Border, 1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        var textLeft = 12;
        if (_showDot)
        {
            using var glow = new SolidBrush(Color.FromArgb(60, _dotColor));
            using var dot = new SolidBrush(_dotColor);
            var cy = Height / 2;
            g.FillEllipse(glow, 10, cy - 6, 12, 12);
            g.FillEllipse(dot, 12, cy - 4, 8, 8);
            textLeft = 28;
        }

        var textRect = new Rectangle(textLeft, 0, Math.Max(10, Width - textLeft - 10), Height);
        TextRenderer.DrawText(g, _label, Font, textRect, Palette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class ModernProgressBar : Control
{
    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 24 };
    private float _pos;

    public ModernProgressBar()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 8;
        _anim.Tick += (_, _) =>
        {
            _pos += 0.024f;
            if (_pos > 1.35f) _pos = -0.35f;
            Invalidate();
        };
        _anim.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Palette.Background);

        var track = new Rectangle(0, 0, Math.Max(6, Width - 1), Math.Max(6, Height - 1));
        using var trackPath = RoundedGraphics.CreateRoundedRect(track, Math.Max(2, Height / 2));
        using var trackBrush = new SolidBrush(Palette.SurfaceAlt);
        g.FillPath(trackBrush, trackPath);

        g.SetClip(trackPath);
        var barW = Math.Max(60, Width / 3);
        var x = (int)(_pos * Width) - barW / 2;
        var barRect = new Rectangle(x, 0, barW, Height);
        using var grad = new LinearGradientBrush(barRect, Color.FromArgb(30, Palette.Accent), Palette.Accent, LinearGradientMode.Horizontal);
        grad.InterpolationColors = new ColorBlend(3)
        {
            Colors = [Color.FromArgb(0, Palette.Accent), Palette.Accent, Color.FromArgb(0, Palette.Accent)],
            Positions = [0f, 0.5f, 1f]
        };
        g.FillRectangle(grad, barRect);
        g.ResetClip();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _anim.Stop(); _anim.Dispose(); }
        base.Dispose(disposing);
    }
}

internal sealed class EngineOptionCard : Control
{
    private bool _selected;
    private bool _hover;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string BadgeText { get; set; } = "";
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string TitleText { get; set; } = "";
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string DescriptionText { get; set; } = "";
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }

    public EngineOptionCard()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Height = 76;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Palette.Background);

        var rect = new Rectangle(1, 1, Math.Max(6, Width - 3), Math.Max(6, Height - 3));
        using var path = RoundedGraphics.CreateRoundedRect(rect, 10);
        var fill = _selected ? Palette.AccentSoft : _hover ? Palette.SurfaceAlt : Palette.Surface;
        var border = _selected ? Palette.Accent : _hover ? Color.FromArgb(72, 82, 104) : Palette.Border;
        using var fillBrush = new SolidBrush(fill);
        using var borderPen = new Pen(border, _selected ? 1.8f : 1f);
        g.FillPath(fillBrush, path);
        g.DrawPath(borderPen, path);

        var radioY = Height / 2 - 9;
        using var ringPen = new Pen(_selected ? Palette.Accent : Palette.Muted, 1.8f);
        g.DrawEllipse(ringPen, 18, radioY, 18, 18);
        if (_selected)
        {
            using var dotBrush = new SolidBrush(Palette.Accent);
            g.FillEllipse(dotBrush, 22, radioY + 4, 10, 10);
        }

        using var titleFont = new Font("Segoe UI", 10.5F, FontStyle.Bold);
        using var descFont = new Font("Segoe UI", 9F, FontStyle.Regular);
        using var badgeFont = new Font("Segoe UI", 8F, FontStyle.Bold);

        TextRenderer.DrawText(g, TitleText, titleFont, new Rectangle(50, 14, Width - 160, 24), Palette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, DescriptionText, descFont, new Rectangle(50, 40, Width - 70, 22), Palette.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        if (!string.IsNullOrWhiteSpace(BadgeText))
        {
            var badgeRect = new Rectangle(Width - 108, 15, 90, 22);
            using var bPath = RoundedGraphics.CreateRoundedRect(badgeRect, 11);
            using var bBrush = new SolidBrush(_selected ? Palette.Accent : Palette.SurfaceAlt);
            g.FillPath(bBrush, bPath);
            TextRenderer.DrawText(g, BadgeText, badgeFont, badgeRect, _selected ? Color.White : Palette.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}

internal sealed class ModernComboBox : ComboBox
{
    private const int WM_PAINT = 0x000F;

    public ModernComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        FlatStyle = FlatStyle.Flat;
        BackColor = Palette.SurfaceAlt;
        ForeColor = Palette.Text;
        DrawMode = DrawMode.OwnerDrawFixed;
        ItemHeight = 26;
        Font = new Font("Segoe UI", 9.25F);
        DarkChrome.ApplyDarkScrollbars(this);
        DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using var bg = new SolidBrush(selected ? Palette.AccentSoft : Palette.SurfaceAlt);
            e.Graphics.FillRectangle(bg, e.Bounds);
            var text = GetItemText(Items[e.Index]) ?? "";
            var rect = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(10, e.Bounds.Width - 14), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, text, Font, rect, selected ? Color.White : Palette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WM_PAINT) return;

        using var g = Graphics.FromHwnd(Handle);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var arrowW = SystemInformation.VerticalScrollBarWidth + 4;
        var arrowRect = new Rectangle(Width - arrowW - 1, 1, arrowW, Height - 2);
        using var arrowBg = new SolidBrush(Palette.SurfaceAlt);
        g.FillRectangle(arrowBg, arrowRect);

        // Draw crisp chevron
        var cx = arrowRect.Left + arrowRect.Width / 2;
        var cy = Height / 2;
        using var chevronPen = new Pen(Focused ? Palette.Accent : Palette.Muted, 1.6f);
        g.DrawLine(chevronPen, cx - 4, cy - 2, cx, cy + 2);
        g.DrawLine(chevronPen, cx, cy + 2, cx + 4, cy - 2);

        // Overpaint outer 2px border to eliminate white WinForms chrome
        using var outerPen = new Pen(Palette.Background, 2f);
        g.DrawRectangle(outerPen, 0, 0, Width - 1, Height - 1);
        using var borderPen = new Pen(Focused ? Palette.Accent : Palette.Border, 1f);
        g.DrawRectangle(borderPen, 1, 1, Width - 3, Height - 3);
    }
}

internal sealed class ModernCheckBox : CheckBox
{
    private bool _hover;

    public ModernCheckBox()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        AutoSize = false;
        Height = 26;
        Font = new Font("Segoe UI", 9.25F);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Palette.Background);

        var boxY = (Height - 18) / 2;
        var boxRect = new Rectangle(1, boxY, 18, 18);
        using var path = RoundedGraphics.CreateRoundedRect(boxRect, 5);
        using var fill = new SolidBrush(Checked ? Palette.Accent : _hover ? Palette.SurfaceAlt : Palette.Surface);
        using var border = new Pen(Checked ? Palette.Accent : _hover ? Palette.Muted : Palette.Border, 1.3f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        if (Checked)
        {
            using var checkPen = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(checkPen, [new Point(5, boxY + 9), new Point(8, boxY + 13), new Point(15, boxY + 5)]);
        }

        var textRect = new Rectangle(28, 0, Math.Max(10, Width - 30), Height);
        TextRenderer.DrawText(g, Text, Font, textRect, Palette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}
