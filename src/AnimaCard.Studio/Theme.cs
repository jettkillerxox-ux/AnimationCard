using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace AnimaCard.Studio;

/// <summary>
/// Sistema de diseño táctico inspirado en Valorant con desenfoque acrílico nativo de Windows 11.
/// </summary>
internal static class Theme
{
    // Fondo transparente para DWM Acrylic (RGB 0,0,0 -> alfa 0 sobre DwmExtendFrameIntoClientArea)
    public static readonly Color Glass = Color.Black;

    // Superficies oscuras tácticas
    public static readonly Color BgDark = Color.FromArgb(15, 25, 35);         // #0F1923
    public static readonly Color BgPanel = Color.FromArgb(20, 30, 42);        // #141E2A
    public static readonly Color BgCard = Color.FromArgb(24, 36, 50);         // #182432
    public static readonly Color BgCardHover = Color.FromArgb(32, 47, 65);    // #202F41
    public static readonly Color BgCardSelected = Color.FromArgb(40, 32, 46); // #28202E
    public static readonly Color BgInput = Color.FromArgb(14, 22, 32);        // #0E1620
    public static readonly Color BgThumb = Color.FromArgb(12, 18, 26);        // #0C121A

    // Bordes
    public static readonly Color Border = Color.FromArgb(42, 59, 78);         // #2A3B4E
    public static readonly Color BorderBright = Color.FromArgb(72, 98, 126);  // #48627E

    // Acentos estilo Valorant
    public static readonly Color Accent = Color.FromArgb(255, 70, 85);        // #FF4655
    public static readonly Color AccentHover = Color.FromArgb(255, 96, 109);  // #FF606D
    public static readonly Color AccentDark = Color.FromArgb(195, 45, 58);    // #C32D3A
    public static readonly Color Cyan = Color.FromArgb(0, 229, 195);          // #00E5C3

    // Tipografía
    public static readonly Color TextPrimary = Color.FromArgb(236, 232, 225); // #ECE8E1
    public static readonly Color TextMuted = Color.FromArgb(140, 158, 178);   // #8C9EB2
    public static readonly Color TextDim = Color.FromArgb(95, 112, 132);      // #5F7084

    public static readonly Font FontBody = new("Segoe UI", 9f);
    public static readonly Font FontBold = new("Segoe UI Semibold", 9.2f, FontStyle.Bold);
    public static readonly Font FontTitle = new("Segoe UI", 11f, FontStyle.Bold);
    public static readonly Font FontSmall = new("Segoe UI", 8f);
    public static readonly Font FontBadge = new("Segoe UI Semibold", 7.2f, FontStyle.Bold);
    public static readonly Font FontNav = new("Segoe UI", 9.5f, FontStyle.Bold);
    public static readonly Font FontBrand = new("Segoe UI", 11.5f, FontStyle.Bold);

    public static void StyleNumeric(NumericUpDown control)
    {
        control.BackColor = BgInput;
        control.ForeColor = TextPrimary;
        control.BorderStyle = BorderStyle.FixedSingle;
        control.Font = FontBody;
    }

    public static void StyleTextBox(TextBox control)
    {
        control.BackColor = BgInput;
        control.ForeColor = TextPrimary;
        control.BorderStyle = BorderStyle.FixedSingle;
        control.Font = FontBody;
    }

    public static void StyleCombo(ComboBox control)
    {
        control.BackColor = BgInput;
        control.ForeColor = TextPrimary;
        control.FlatStyle = FlatStyle.Flat;
        control.Font = FontBody;
    }

    public static void StyleCheckBox(CheckBox control)
    {
        control.ForeColor = TextPrimary;
        control.BackColor = Color.Transparent;
        control.Font = FontBody;
        control.Cursor = Cursors.Hand;
    }

    public static void StyleButton(Button button, bool primary = false, bool danger = false)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.Font = FontBold;
        button.Cursor = Cursors.Hand;
        button.UseVisualStyleBackColor = false;

        if (primary)
        {
            button.BackColor = Accent;
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderColor = AccentHover;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = AccentHover;
            button.FlatAppearance.MouseDownBackColor = AccentDark;
        }
        else if (danger)
        {
            button.BackColor = Color.FromArgb(46, 24, 32);
            button.ForeColor = Color.FromArgb(255, 130, 140);
            button.FlatAppearance.BorderColor = Color.FromArgb(120, 42, 54);
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(72, 30, 42);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(95, 34, 48);
        }
        else
        {
            button.BackColor = BgCard;
            button.ForeColor = TextPrimary;
            button.FlatAppearance.BorderColor = Border;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = BgCardHover;
            button.FlatAppearance.MouseDownBackColor = BgDark;
        }
    }
}

/// <summary>Habilita desenfoque acrílico nativo de Windows 11 y barra de título oscura.</summary>
internal static class WindowBackdrop
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic blur
    private const int DWMWCP_ROUND = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    public static void ApplyAcrylic(Form form)
    {
        if (!form.IsHandleCreated) return;

        try
        {
            int dark = 1;
            DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int corners = DWMWCP_ROUND;
            DwmSetWindowAttribute(form.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));

            int backdrop = DWMSBT_TRANSIENTWINDOW;
            DwmSetWindowAttribute(form.Handle, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(form.Handle, ref margins);
        }
        catch
        {
            // En sistemas sin DWM Acrylic, mantiene el fondo oscuro sin fallar.
        }
    }
}

/// <summary>Contenedor con doble búfer para evitar parpadeos al desplazar tarjetas.</summary>
internal sealed class DoubleBufferedFlowPanel : FlowLayoutPanel
{
    public DoubleBufferedFlowPanel()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        BackColor = Theme.Glass;
        Padding = new Padding(12);
    }
}

/// <summary>Panel táctico oscuro con borde fino de 1 px.</summary>
internal sealed class TacticalPanel : Panel
{
    public Color BorderColor { get; set; } = Theme.Border;
    public bool ShowTopAccent { get; set; }

    public TacticalPanel()
    {
        DoubleBuffered = true;
        BackColor = Theme.BgPanel;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        using var pen = new Pen(BorderColor, 1f);
        g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        if (ShowTopAccent)
        {
            using var accent = new SolidBrush(Theme.Accent);
            g.FillRectangle(accent, 0, 0, Width, 2);
        }
    }
}

/// <summary>Barra de progreso táctica (sin el verde clásico de WinForms).</summary>
internal sealed class TacticalProgressBar : Control
{
    private int _value;
    private bool _indeterminate;
    private int _marqueePos;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 25 };

    public int Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 100); Invalidate(); }
    }

    public bool Indeterminate
    {
        get => _indeterminate;
        set
        {
            if (_indeterminate == value) return;
            _indeterminate = value;
            if (value) _timer.Start(); else _timer.Stop();
            Invalidate();
        }
    }

    public TacticalProgressBar()
    {
        DoubleBuffered = true;
        Height = 6;
        _timer.Tick += (_, _) =>
        {
            _marqueePos = (_marqueePos + 6) % Math.Max(1, Width + 80);
            Invalidate();
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using var bg = new SolidBrush(Theme.BgInput);
        g.FillRectangle(bg, ClientRectangle);

        using var fill = new SolidBrush(Theme.Accent);
        if (_indeterminate)
        {
            int barW = Math.Max(40, Width / 4);
            g.FillRectangle(fill, _marqueePos - barW, 0, barW, Height);
        }
        else if (_value > 0)
        {
            int w = (int)Math.Round(Width * (_value / 100.0));
            g.FillRectangle(fill, 0, 0, w, Height);
        }

        using var border = new Pen(Theme.Border, 1f);
        g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Tarjeta visual estilo Valorant: esquina biselada, marco táctico, insignia de formato/estado,
/// realce al pasar el ratón y acento rojo coral al seleccionar.
/// </summary>
internal sealed class ValorantCard : Control
{
    private Image? _thumbnail;
    private bool _selected;
    private bool _hovered;

    public string ItemId { get; init; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Badge { get; set; } = "";
    public Color BadgeColor { get; set; } = Theme.Cyan;

    public Image? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; Invalidate(); }
    }

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Invalidate();
        }
    }

    public ValorantCard()
    {
        DoubleBuffered = true;
        Size = new Size(166, 206);
        Margin = new Padding(7);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;

        int w = Width - 1;
        int h = Height - 1;
        const int cut = 12; // bisel táctico esquina superior derecha

        using var path = new GraphicsPath();
        path.AddPolygon(new[]
        {
            new Point(0, 0),
            new Point(w - cut, 0),
            new Point(w, cut),
            new Point(w, h),
            new Point(0, h),
        });

        // Fondo de tarjeta
        var bg = _selected ? Theme.BgCardSelected : _hovered ? Theme.BgCardHover : Theme.BgCard;
        using (var fill = new SolidBrush(bg))
            g.FillPath(fill, path);

        // Marco de vista previa
        var thumbRect = new Rectangle(8, 10, Width - 16, 128);
        using (var thumbBg = new SolidBrush(Theme.BgThumb))
            g.FillRectangle(thumbBg, thumbRect);

        if (_thumbnail is not null)
        {
            double scale = Math.Min((double)(thumbRect.Width - 8) / _thumbnail.Width,
                (double)(thumbRect.Height - 8) / _thumbnail.Height);
            int iw = Math.Max(1, (int)Math.Round(_thumbnail.Width * scale));
            int ih = Math.Max(1, (int)Math.Round(_thumbnail.Height * scale));
            int ix = thumbRect.X + (thumbRect.Width - iw) / 2;
            int iy = thumbRect.Y + (thumbRect.Height - ih) / 2;
            g.DrawImage(_thumbnail, ix, iy, iw, ih);
        }
        else
        {
            TextRenderer.DrawText(g, "…", Theme.FontTitle, thumbRect, Theme.TextDim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        // Borde sutil del marco de vista previa
        using (var thumbPen = new Pen(Color.FromArgb(34, 48, 64), 1f))
            g.DrawRectangle(thumbPen, thumbRect);

        // Insignia superior izquierda (formato / estado)
        if (!string.IsNullOrWhiteSpace(Badge))
        {
            var badgeText = Badge.ToUpperInvariant();
            var sz = TextRenderer.MeasureText(g, badgeText, Theme.FontBadge);
            var badgeRect = new Rectangle(thumbRect.X + 6, thumbRect.Y + 6, sz.Width + 6, 17);
            using var badgeBg = new SolidBrush(Color.FromArgb(210, 12, 18, 26));
            g.FillRectangle(badgeBg, badgeRect);
            using var badgeBar = new SolidBrush(BadgeColor);
            g.FillRectangle(badgeBar, badgeRect.X, badgeRect.Y, 2, badgeRect.Height);
            TextRenderer.DrawText(g, badgeText, Theme.FontBadge,
                new Rectangle(badgeRect.X + 4, badgeRect.Y, badgeRect.Width - 4, badgeRect.Height),
                Theme.TextPrimary, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        }

        // Título (hasta 2 líneas)
        var titleRect = new Rectangle(10, 144, Width - 20, 34);
        TextRenderer.DrawText(g, Title, Theme.FontBold, titleRect, Theme.TextPrimary,
            TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.Top | TextFormatFlags.Left);

        // Subtítulo
        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            var subRect = new Rectangle(10, 180, Width - 20, 18);
            TextRenderer.DrawText(g, Subtitle, Theme.FontSmall, subRect, Theme.TextMuted,
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
        }

        // Barra inferior de acento al seleccionar o pasar el ratón
        if (_selected)
        {
            using var bar = new SolidBrush(Theme.Accent);
            g.FillRectangle(bar, 0, Height - 3, Width, 3);
        }
        else if (_hovered)
        {
            using var bar = new SolidBrush(Theme.BorderBright);
            g.FillRectangle(bar, 0, Height - 2, Width, 2);
        }

        // Contorno principal
        var borderColor = _selected ? Theme.Accent : _hovered ? Theme.BorderBright : Theme.Border;
        using var borderPen = new Pen(borderColor, _selected ? 1.6f : 1f);
        g.DrawPath(borderPen, path);
    }
}

/// <summary>Pestaña de navegación superior estilo Valorant (sin el TabControl gris clásico).</summary>
internal sealed class NavTabButton : Control
{
    private bool _active;
    private bool _hovered;

    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; Invalidate(); }
    }

    public NavTabButton(string text)
    {
        Text = text.ToUpperInvariant();
        DoubleBuffered = true;
        Size = new Size(124, 44);
        Cursor = Cursors.Hand;
        BackColor = Theme.BgDark;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var bg = _active ? Color.FromArgb(24, 34, 46) : _hovered ? Color.FromArgb(20, 30, 42) : Theme.BgDark;
        using (var fill = new SolidBrush(bg))
            g.FillRectangle(fill, ClientRectangle);

        var fg = _active ? Theme.TextPrimary : _hovered ? Theme.TextPrimary : Theme.TextMuted;
        TextRenderer.DrawText(g, Text, Theme.FontNav, ClientRectangle, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        if (_active)
        {
            using var accent = new SolidBrush(Theme.Accent);
            g.FillRectangle(accent, 12, Height - 3, Width - 24, 3);
        }
    }
}
