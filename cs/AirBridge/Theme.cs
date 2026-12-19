using System.Drawing.Drawing2D;

namespace AirBridge;

internal static class T
{
    public static readonly Color Bg = ColorTranslator.FromHtml("#F5F7FB");
    public static readonly Color Card = Color.White;
    public static readonly Color Border = ColorTranslator.FromHtml("#E4E8F0");
    public static readonly Color Text = ColorTranslator.FromHtml("#182033");
    public static readonly Color Muted = ColorTranslator.FromHtml("#6C7689");
    public static readonly Color Primary = ColorTranslator.FromHtml("#5B5BD6");
    public static readonly Color PrimaryDown = ColorTranslator.FromHtml("#4848B8");
    public static readonly Color PrimarySoft = ColorTranslator.FromHtml("#EFEFFD");
    public static readonly Color Ok = ColorTranslator.FromHtml("#16856B");
    public static readonly Color Warn = ColorTranslator.FromHtml("#B96818");
    public static readonly Color Danger = ColorTranslator.FromHtml("#C14D59");

    public static Font F(float size, bool bold = false) =>
        new("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular,
            GraphicsUnit.Point);
}

internal static class UiGeometry
{
    public static GraphicsPath Round(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0) return path;
        int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>统一的圆角卡片容器。</summary>
internal sealed class Card : Panel
{
    public Card()
    {
        BackColor = T.Card;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        Padding = new Padding(1);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Width > 0 && Height > 0)
        {
            using var path = UiGeometry.Round(new Rectangle(0, 0, Width, Height), 12);
            Region = new Region(path);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(T.Border);
        using var path = UiGeometry.Round(new Rectangle(0, 0, Width - 1, Height - 1), 12);
        e.Graphics.DrawPath(pen, path);
    }
}

internal class FlatButton : Button
{
    bool _hover, _pressed;
    public bool Primary { get; }
    public bool Quiet { get; set; }

    public FlatButton(string text, bool primary = false, int w = 0)
    {
        Primary = primary;
        Text = text;
        AutoSize = false;
        Height = 36;
        Width = w > 0 ? w : TextRenderer.MeasureText(text, T.F(9)).Width + 30;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = primary ? T.Primary : T.Card;
        ForeColor = primary ? Color.White : T.Text;
        Font = T.F(9);
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
        TabStop = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        _pressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _pressed = true;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _pressed = false;
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color back;
        Color fore = ForeColor;
        if (!Enabled)
        {
            back = ColorTranslator.FromHtml("#EFF1F5");
            fore = ColorTranslator.FromHtml("#9AA2B1");
        }
        else if (Primary)
            back = _pressed ? T.PrimaryDown : _hover ? T.PrimaryDown : T.Primary;
        else if (Quiet)
            back = _pressed ? T.PrimarySoft : _hover ? T.Bg : T.Card;
        else
            back = _pressed ? ColorTranslator.FromHtml("#E4E4FA") : _hover ? T.PrimarySoft : T.Card;

        using var path = UiGeometry.Round(new Rectangle(0, 0, Width - 1, Height - 1), 8);
        using (var brush = new SolidBrush(back)) e.Graphics.FillPath(brush, path);
        using (var pen = new Pen(Primary || !Enabled ? back : _hover ? ColorTranslator.FromHtml("#C9C9EF") : T.Border))
            e.Graphics.DrawPath(pen, path);

        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(5, 0, Width - 10, Height), fore, flags);
        if (Focused && Enabled)
        {
            var focus = Rectangle.Inflate(ClientRectangle, -4, -4);
            ControlPaint.DrawFocusRectangle(e.Graphics, focus, fore, back);
        }
    }
}

/// <summary>带圆角描边的输入框容器：给原生 ComboBox 一个看得见的边界。</summary>
internal sealed class FieldFrame : Panel
{
    public FieldFrame()
    {
        BackColor = T.Card;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = UiGeometry.Round(new Rectangle(0, 0, Width - 1, Height - 1), 8);
        using var fill = new SolidBrush(Color.White);
        using var pen = new Pen(T.Border);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);
    }
}

/// <summary>连接状态标签，背景会随状态色变化。</summary>
internal sealed class StatusPill : Label
{
    public StatusPill()
    {
        AutoSize = false;
        Height = 24;
        TextAlign = ContentAlignment.MiddleCenter;
        Font = T.F(8.2f, true);
        BackColor = T.Card;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        int r = Math.Min(ForeColor.R + (255 - ForeColor.R) * 88 / 100, 255);
        int g = Math.Min(ForeColor.G + (255 - ForeColor.G) * 88 / 100, 255);
        int b = Math.Min(ForeColor.B + (255 - ForeColor.B) * 88 / 100, 255);
        using var path = UiGeometry.Round(new Rectangle(0, 0, Width - 1, Height - 1), 12);
        using var brush = new SolidBrush(Color.FromArgb(r, g, b));
        e.Graphics.FillPath(brush, path);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
}

/// <summary>可直接点击的画质选项：上行档位名，下行采集规格。</summary>
internal sealed class QualityOption : RadioButton
{
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";

    public QualityOption()
    {
        Appearance = Appearance.Button;
        AutoSize = false;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        TextAlign = ContentAlignment.MiddleCenter;
        Font = T.F(8.5f);
        Cursor = Cursors.Hand;
        BackColor = T.Bg;
        ForeColor = T.Muted;
        Margin = Padding.Empty;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        base.OnCheckedChanged(e);
        BackColor = Checked ? T.PrimarySoft : T.Bg;
        ForeColor = Checked ? T.Primary : T.Muted;
        AccessibleName = $"{Title} {Detail}";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = UiGeometry.Round(new Rectangle(0, 0, Width - 1, Height - 1), 8);
        using (var brush = new SolidBrush(Checked ? T.PrimarySoft : T.Bg)) g.FillPath(brush, path);
        using (var pen = new Pen(Checked ? T.Primary : T.Border)) g.DrawPath(pen, path);

        var color = Checked ? T.Primary : T.Muted;
        using var titleFont = T.F(8.8f, Checked);
        var detailFont = T.F(7.2f, Checked);
        // 窄窗口下档位卡片会变窄：规格行自动缩字号，宁可小一点也不要出现省略号。
        while (detailFont.Size > 6.2f && TextRenderer.MeasureText(Detail, detailFont).Width > Width - 6)
        {
            var smaller = T.F(detailFont.Size - 0.3f, Checked);
            detailFont.Dispose();
            detailFont = smaller;
        }
        using (detailFont)
        {
            var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine |
                        TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, Title, titleFont, new Rectangle(2, 7, Width - 4, 18), color, flags);
            TextRenderer.DrawText(g, Detail, detailFont, new Rectangle(2, 26, Width - 4, 16), color, flags);
        }
    }
}

/// <summary>程序标识：电脑画面通过无线连接抵达电视。</summary>
internal sealed class BrandMark : Control
{
    public BrandMark()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Size = new Size(40, 40);
        BackColor = T.Card;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(T.Primary);
        using var path = UiGeometry.Round(new Rectangle(1, 1, Width - 2, Height - 2), 12);
        g.FillPath(bg, path);
        using var pen = new Pen(Color.White, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawRectangle(pen, 9, 10, 14, 10);
        g.DrawLine(pen, 13, 24, 19, 24);
        g.DrawRectangle(pen, 23, 17, 8, 13);
        g.DrawArc(pen, 18, 8, 15, 15, 300, 48);
        g.DrawArc(pen, 21, 11, 9, 9, 300, 48);
    }
}

/// <summary>支持鼠标与方向键的细线进度/音量条。</summary>
internal sealed class SlimBar : Control
{
    int _value;
    public int Maximum { get; set; } = 100;
    public int Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, Math.Max(0, Maximum)); Invalidate(); }
    }
    public event EventHandler ValueChanged;
    public event EventHandler Released;
    bool _drag;

    public SlimBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 22;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.Slider;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int y = Height / 2 - 2;
        using var back = new SolidBrush(ColorTranslator.FromHtml("#E8EBF2"));
        using var front = new SolidBrush(T.Primary);
        using var pathB = UiGeometry.Round(new Rectangle(6, y, Math.Max(1, Width - 12), 4), 2);
        g.FillPath(back, pathB);
        double ratio = Maximum <= 0 ? 0 : Math.Clamp((double)Value / Maximum, 0, 1);
        int w = (int)((Width - 12) * ratio);
        if (w > 2)
        {
            using var pathF = UiGeometry.Round(new Rectangle(6, y, w, 4), 2);
            g.FillPath(front, pathF);
        }
        int x = Math.Clamp(6 + w, 6, Width - 6);
        using var halo = new SolidBrush(T.PrimarySoft);
        using var knob = new SolidBrush(T.Primary);
        if (_drag || Focused) g.FillEllipse(halo, x - 9, Height / 2 - 9, 18, 18);
        g.FillEllipse(knob, x - 5, Height / 2 - 5, 10, 10);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        _drag = true;
        Capture = true;
        SetFromX(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e) { if (_drag) SetFromX(e.X); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!_drag) return;
        _drag = false;
        Capture = false;
        Invalidate();
        Released?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Left or Keys.Down or Keys.Right or Keys.Up)
        {
            int delta = e.KeyCode is Keys.Left or Keys.Down ? -1 : 1;
            SetValue(Value + delta * Math.Max(1, Maximum / 100), true);
            e.Handled = true;
        }
        else if (e.KeyCode is Keys.Home or Keys.End)
        {
            SetValue(e.KeyCode == Keys.Home ? 0 : Maximum, true);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    void SetFromX(int x) => SetValue((int)Math.Round(Math.Clamp((double)(x - 6) / Math.Max(1, Width - 12), 0, 1) * Maximum), false);

    void SetValue(int value, bool release)
    {
        value = Math.Clamp(value, 0, Maximum);
        if (value == Value) return;
        Value = value;
        ValueChanged?.Invoke(this, EventArgs.Empty);
        if (release) Released?.Invoke(this, EventArgs.Empty);
    }
}
