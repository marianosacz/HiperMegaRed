using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HiperMegaRed;

// El ícono al lado del reloj, con su menú y sus avisos. Es lo único del programa que usa WinForms.
sealed class Tray : IDisposable
{
    readonly Hub _hub;
    readonly NotifyIcon _icon = new();
    readonly ContextMenuStrip _menu = new() { ShowCheckMargin = true, ShowImageMargin = false };
    readonly ToolStripMenuItem _measure, _callMode, _restart;
    readonly Dictionary<Health, Icon> _faces = new()
    {
        [Health.Good] = Face("bien"), [Health.Slow] = Face("lenta"), [Health.Down] = Face("cortada"), [Health.Unknown] = Face("mirando"),
    };

    static Icon Face(string name) => new(typeof(Tray).Assembly.GetManifestResourceStream(name + ".ico")!, SystemInformation.SmallIconSize);

    public Tray(Hub hub, Func<MainWindow> open, Action quit)
    {
        _hub = hub;
        var scale = _menu.DeviceDpi / 96f;
        int Px(int size) => (int)Math.Round(size * scale);
        ToolStripMenuItem Add(string text, Action click)
        {
            var item = new ToolStripMenuItem(text, null, (_, _) => click()) { Padding = new Padding(Px(4), Px(6), Px(4), Px(6)) };
            _menu.Items.Add(item);
            return item;
        }
        Add("Abrir", () => open());
        _measure = Add("Medir velocidad", () =>
        {
            open().Go(Page.Home);
            _ = hub.Measure(false);
        });
        _callMode = Add("Modo llamada", () => hub.SetCallMode(!hub.CallMode));
        _restart = Add("Reiniciar módem…", () => open().AskRestart());
        _menu.Items.Add(new ToolStripSeparator());
        Add("Salir", quit);
        _menu.Padding = new Padding(Px(4));
        // El tamaño que la persona eligió en Windows, llevado de los 12 px de un menú viejo a los 14 del resto del programa.
        _menu.Font = new Font(SystemFonts.MenuFont!.FontFamily, SystemFonts.MenuFont.Size * 14 / 12);
        _menu.Opening += (_, _) => Dress();

        _icon.ContextMenuStrip = _menu;
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };
        _icon.BalloonTipClicked += (_, _) => open();
        hub.Changed += Refresh;
        hub.Notice += Say;
        Refresh();
        _icon.Visible = true;
    }

    public void Say(string title, string text) => _icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.None);

    void Refresh()
    {
        _icon.Icon = _faces[_hub.Now.Health];
        _icon.Text = Clip(_hub.Now.Title);
        _measure.Enabled = !_hub.Busy;
        _restart.Enabled = !_hub.Busy && !_hub.NotHome;
        _callMode.Checked = _hub.CallMode;
        _callMode.Enabled = _hub.CallMode || _hub.Link is { Wifi: true };
    }

    // Windows no acepta más de 127 letras.
    internal static string Clip(string text) => text.Length <= 127 ? text : text[..126] + "…";

    public void Dispose()
    {
        _hub.Changed -= Refresh;
        _hub.Notice -= Say;
        _icon.Dispose();
        _menu.Dispose();
    }

    // ---------- Aspecto del menú ----------

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    // Al abrirlo, porque la persona puede cambiar el tema en cualquier momento.
    void Dress()
    {
        if (SystemInformation.HighContrast)
        {
            _menu.Renderer = new ToolStripSystemRenderer();
            return;
        }
        var look = new Look(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0);
        _menu.Renderer = look;
        DwmSetWindowAttribute(_menu.Handle, 33, 2, sizeof(int));                                    // esquinas redondeadas
        DwmSetWindowAttribute(_menu.Handle, 34, ColorTranslator.ToWin32(look.Line), sizeof(int));   // borde
    }

    sealed class Look(bool dark) : ToolStripRenderer
    {
        public readonly Color Line = Rgb(dark ? 0x393939 : 0xD8D8D8);
        readonly Color _back = Rgb(dark ? 0x2B2B2B : 0xFCFCFC), _text = Rgb(dark ? 0xF2F2F2 : 0x1B1B1B), _off = Rgb(dark ? 0xA6A6A6 : 0x5C5C5C),
            _tick = Rgb(dark ? 0x60CDFF : 0x005FB8), _hover = dark ? Color.FromArgb(24, Color.White) : Color.FromArgb(15, Color.Black);

        static Color Rgb(int color) => Color.FromArgb(unchecked((int)0xFF000000) | color);
        static float Scale(ToolStripItem item) => item.Owner!.DeviceDpi / 96f;

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(_back);

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            float s = Scale(e.Item), d = 8 * s, x = 4 * s - e.Item.Bounds.X, right = x + e.ToolStrip!.Width - 8 * s, bottom = e.Item.Height - 1;
            using var shape = new GraphicsPath();
            shape.AddArc(x, 1, d, d, 180, 90);
            shape.AddArc(right - d, 1, d, d, 270, 90);
            shape.AddArc(right - d, bottom - d, d, d, 0, 90);
            shape.AddArc(x, bottom - d, d, d, 90, 90);
            using var brush = new SolidBrush(_hover);
            (e.Graphics.SmoothingMode, e.Graphics.PixelOffsetMode) = (SmoothingMode.AntiAlias, PixelOffsetMode.Half);
            e.Graphics.FillPath(brush, shape);
        }

        // WinForms no centra el texto en filas más altas que la letra.
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, new Rectangle(e.TextRectangle.X, -1, e.TextRectangle.Width, e.Item.Height),
                e.Item.Enabled ? _text : _off, e.TextFormat | TextFormatFlags.VerticalCenter);

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            float s = Scale(e.Item), x = 20 * s - e.Item.Bounds.X, y = e.Item.Height / 2f;   // entre el borde y el texto
            using var pen = new Pen(_tick, 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new PointF[] { new(x - 5 * s, y), new(x - 1.5f * s, y + 3.5f * s), new(x + 5 * s, y - 3.5f * s) });
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Line);
            e.Graphics.DrawLine(pen, 0, e.Item.Height / 2, e.Item.Width, e.Item.Height / 2);
        }
    }
}
