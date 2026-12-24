using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClaudeDamn.App.Shell;

namespace ClaudeDamn.App.Runtime;

/// <summary>The tray menu in the colours of the main window.</summary>
internal sealed class TrayMenu : ContextMenuStrip
{
    private readonly ShellPalette _palette;
    private bool _systemBorder;

    public TrayMenu(ShellPalette palette)
    {
        _palette = palette;
        ShowImageMargin = false;
        ShowCheckMargin = false;
        Renderer = new MenuRenderer(this);
        Font = PixelFont(13);
    }

    internal float Scaling => DeviceDpi / 96f;

    internal int Px(float value) => (int)Math.Round(value * Scaling);

    internal Color Tint(string key)
    {
        var color = _palette[key];
        return Color.FromArgb(color.A, color.R, color.G, color.B);
    }

    internal Font PixelFont(float size, FontStyle style = FontStyle.Regular, string family = "Microsoft YaHei UI") =>
        new(family, size * Scaling, style, GraphicsUnit.Pixel);

    protected override void OnOpening(System.ComponentModel.CancelEventArgs e)
    {
        BackColor = Tint("Card");
        Arrange();
        base.OnOpening(e);
    }

    /// <summary>WinForms sizes rows for its own drawing. These rows are all as wide as the widest one, with an even edge.</summary>
    private void Arrange()
    {
        var edge = Px(5);
        var width = Items.OfType<IMenuRow>().Max(row => row.Measure().Width);
        SuspendLayout();
        foreach (ToolStripItem item in Items)
        {
            item.AutoSize = false;
            item.Size = new(width, item is IMenuRow row ? row.Measure().Height : Px(9));
            item.Margin = new(edge, item == Items[0] ? edge - Padding.Top : 0, edge, item == Items[^1] ? edge - Padding.Bottom : 0);
        }
        ResumeLayout();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var rows = Items.Cast<ToolStripItem>().Where(item => item.Available).ToArray();
        if (rows.Length == 0) return base.GetPreferredSize(proposedSize);
        return new(rows.Max(item => item.Width + item.Margin.Horizontal), rows.Sum(item => item.Height + item.Margin.Vertical) + Padding.Vertical);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 11 rounds the corners and draws the edge. Earlier versions refuse, and the renderer draws a plain edge.
        var round = 2;
        _systemBorder = DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)) == 0;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var edge = ColorTranslator.ToWin32(Tint("CardEdge"));
        if (_systemBorder) _ = DwmSetWindowAttribute(Handle, 34, ref edge, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private sealed class MenuRenderer(TrayMenu menu) : ToolStripRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(menu.Tint("Card"));

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (menu._systemBorder) return;
            using var pen = new Pen(menu.Tint("CardEdge"));
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(menu.Tint("Divider"));
            var y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, menu.Px(12), y, e.Item.Width - menu.Px(12), y);
        }
    }
}

internal interface IMenuRow
{
    Size Measure();
}

/// <summary>One row: icon, text and, if it can be switched, a switch.</summary>
internal sealed class TrayMenuItem : ToolStripMenuItem, IMenuRow
{
    private static readonly string IconFont = FontFamily.Families.Any(family => family.Name == "Segoe Fluent Icons")
        ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    private readonly TrayMenu _menu;
    private readonly string _glyph;

    public TrayMenuItem(TrayMenu menu, string glyph, string text, Action click) : base(text, null, (_, _) => click())
    {
        _menu = menu;
        _glyph = glyph;
    }

    /// <summary>Palette colour of the icon and text, for a row that needs attention.</summary>
    public string? Accent { get; init; }

    public Size Measure()
    {
        var text = TextRenderer.MeasureText(Text, _menu.Font, Size.Empty, TextFormatFlags.NoPadding);
        return new(_menu.Px(40) + text.Width + _menu.Px(CheckOnClick ? 56 : 24), _menu.Px(32));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Selected && Enabled)
        {
            using var hover = new SolidBrush(_menu.Tint(Accent == "Error" ? "ErrorSoft" : "Hover"));
            using var shape = Rounded(new RectangleF(0, 0, Width - 1, Height - 1), _menu.Px(5));
            g.FillPath(hover, shape);
        }

        const TextFormatFlags line = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        var disabled = _menu.Tint("InputBorder");
        using var icons = _menu.PixelFont(15, family: IconFont);
        TextRenderer.DrawText(g, _glyph, icons, new Rectangle(_menu.Px(8), 0, _menu.Px(20), Height),
            Enabled ? _menu.Tint(Accent ?? "TextSecondary") : disabled, line | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, _menu.Font, new Rectangle(_menu.Px(40), 0, Width - _menu.Px(40), Height),
            Enabled ? _menu.Tint(Accent ?? "Text") : disabled, line);

        if (!CheckOnClick) return;
        var track = new RectangleF(Width - _menu.Px(40), (Height - _menu.Px(16)) / 2f, _menu.Px(30), _menu.Px(16));
        using var fill = new SolidBrush(_menu.Tint(Checked ? "Primary" : "Track"));
        using var pill = Rounded(track, track.Height / 2);
        g.FillPath(fill, pill);
        var knob = _menu.Px(10);
        using var dot = new SolidBrush(_menu.Tint(Checked ? "OnPrimary" : "TextSecondary"));
        g.FillEllipse(dot, Checked ? track.Right - knob - _menu.Px(3) : track.Left + _menu.Px(3), track.Top + (track.Height - knob) / 2, knob, knob);
    }

    private static GraphicsPath Rounded(RectangleF area, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(area.Left, area.Top, d, d, 180, 90);
        path.AddArc(area.Right - d, area.Top, d, d, 270, 90);
        path.AddArc(area.Right - d, area.Bottom - d, d, d, 0, 90);
        path.AddArc(area.Left, area.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>The protection state on top of the menu. It cannot be chosen.</summary>
internal sealed class TrayMenuStatus : ToolStripMenuItem, IMenuRow
{
    private readonly TrayMenu _menu;
    private string _detail = string.Empty;
    private string _tone = "Neutral";

    public TrayMenuStatus(TrayMenu menu)
    {
        _menu = menu;
        Enabled = false;
    }

    public void Update(string label, string detail, Tone tone)
    {
        _detail = detail;
        _tone = tone switch { Tone.Ok => "Ok", Tone.Warn => "Warn", Tone.Error => "Error", _ => "Neutral" };
        Text = label;
        AccessibleName = $"{label}, {detail}";
        Invalidate();
    }

    // The detail changes while the menu is open, so it is cut off instead of widening the menu.
    public Size Measure() => new(_menu.Px(232), _menu.Px(52));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var tone = _menu.Tint(_tone);
        using var halo = new SolidBrush(Color.FromArgb(56, tone));
        using var dot = new SolidBrush(tone);
        g.FillEllipse(halo, _menu.Px(10), _menu.Px(9), _menu.Px(16), _menu.Px(16));
        g.FillEllipse(dot, _menu.Px(14), _menu.Px(13), _menu.Px(8), _menu.Px(8));

        const TextFormatFlags line = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis;
        using var title = _menu.PixelFont(15, FontStyle.Bold);
        using var small = _menu.PixelFont(12);
        var width = Width - _menu.Px(48);
        TextRenderer.DrawText(g, Text, title, new Rectangle(_menu.Px(40), _menu.Px(5), width, _menu.Px(24)), tone, line);
        TextRenderer.DrawText(g, _detail, small, new Rectangle(_menu.Px(40), _menu.Px(28), width, _menu.Px(18)),
            _menu.Tint("TextSecondary"), line);
    }
}
