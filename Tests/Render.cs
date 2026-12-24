using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace HiperMegaRed;

// PNG de cada pantalla sin mostrar ninguna ventana: HiperMegaRed.exe --render carpeta [parte del nombre]
static partial class Render
{
    const double Dpi = 144;
    static string _folder = "", _only = "", _theme = "";

    // Cada una vive en su archivo y saca sus fotos con Shot. Se llaman dos veces: oscuro y claro.
    static partial void Home();
    static partial void Monitor();
    static partial void Tweaks();
    static partial void Settings();

    public static int Run(string folder, string? only)
    {
        _folder = Directory.CreateDirectory(folder).FullName;
        _only = only ?? "";
        var data = Directory.CreateTempSubdirectory("hmr-render-");
        DataFolder.Path = data.FullName;   // nunca la carpeta real
        var app = new App();
        app.InitializeComponent();
        try
        {
            foreach (var (name, mode) in new[] { ("oscuro", ThemeMode.Dark), ("claro", ThemeMode.Light) })
            {
                app.ThemeMode = mode;
                _theme = name;
                Home();
                Monitor();
                Tweaks();
                Settings();
            }
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(_folder, "error.txt"), e.ToString());
            return 1;
        }
        finally { data.Delete(true); }
    }

    // after: para abrir un cuadro, poner el foco o escribir algo antes de la foto. scale: 1.25 = texto un 25 % más grande.
    static void Shot(string name, Page page, Hub hub, double width = 980, double height = 680, double scale = 1, Action<MainWindow>? after = null)
    {
        name = $"{name}-{_theme}";
        if (!name.Contains(_only)) return;
        var back = Stage(page, hub, width, height, scale, after);
        var map = new RenderTargetBitmap((int)Math.Ceiling(width * Dpi / 96), (int)Math.Ceiling(height * Dpi / 96), Dpi, Dpi, PixelFormats.Pbgra32);
        map.Render(back);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(map));
        using var file = File.Create(Path.Combine(_folder, name + ".png"));
        png.Save(file);
    }

    // Colgado de una ventana de mensajes, que nunca se ve ni toma el foco: suelto, WPF da todo por escondido.
    public static HwndSource Hidden(FrameworkElement root)
    {
        var source = new HwndSource(new("prueba", (int)root.ActualWidth, (int)root.ActualHeight) { ParentWindow = -3, WindowStyle = 0 }) { RootVisual = root };
        root.UpdateLayout();
        return source;
    }

    // Lo que encuentra un lector de pantalla, en su orden.
    public static List<string> Spoken(FrameworkElement root)
    {
        using var source = Hidden(root);
        var said = new List<string>();
        void Walk(AutomationPeer peer)
        {
            if (peer is UIElementAutomationPeer { Owner.IsVisible: false }) return;
            if (peer.IsControlElement() && peer.GetName() != "") said.Add($"{peer.GetAutomationControlType()}: {peer.GetName()}");
            foreach (var child in peer.GetChildren() ?? []) Walk(child);
        }
        Walk(new FrameworkElementAutomationPeer(root));
        return said;
    }

    // Una sección ya dibujada, sin ventana.
    public static FrameworkElement Stage(Page page, Hub hub, double width = 980, double height = 680, double scale = 1, Action<MainWindow>? after = null)
    {
        var window = new MainWindow(hub);
        window.Go(page);
        Pump(TimeSpan.FromMilliseconds(250));   // las secciones leen el historial en segundo plano
        after?.Invoke(window);

        var content = (FrameworkElement)window.Content;
        window.Content = null;
        if (scale != 1) content.LayoutTransform = new ScaleTransform(scale, scale);
        var back = new Border { Child = content };
        back.SetResourceReference(Border.BackgroundProperty, "ApplicationBackgroundBrush");
        back.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
        VisualTreeHelper.SetRootDpi(back, new DpiScale(Dpi / 96, Dpi / 96));   // redondeo a píxeles como en una pantalla al 150 %
        var size = new Size(width, height);
        for (var i = 0; i < 2; i++)
        {
            back.Measure(size);
            back.Arrange(new Rect(size));
            back.UpdateLayout();
            Pump(TimeSpan.FromMilliseconds(30));
        }
        return back;
    }

    static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.ApplicationIdle, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }
}
