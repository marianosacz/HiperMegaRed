using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace HiperMegaRed;

static partial class Render
{
    static Tweak Tw(string id, TweakState state, string detail, string? button = null, bool canUndo = false) => HiperMegaRed.Tweaks.Make(id, state, detail, button, canUndo);

    static List<Tweak> GoodTweaks() =>
    [
        Tw("dns", TweakState.Good, "El tuyo contesta en 11 ms. No vale la pena cambiarlo."),
        Tw("energia", TweakState.Good, "La placa Wi-Fi ya trabaja a pleno."),
        Tw("recepcion", TweakState.Good, "Está en el valor normal de Windows."),
        Tw("wifi", TweakState.Good, "Señal buena en 5 GHz. No hay nada para tocar."),
        Tw("entrega", TweakState.Good, "Tu compu no comparte actualizaciones con otras."),
        Tw("reparar", TweakState.Info, "Usalo si las páginas no abren. Se corta internet unos segundos.", "Reparar"),
    ];

    static List<Tweak> With(params Tweak[] changes) => GoodTweaks().Select(t => changes.FirstOrDefault(c => c.Id == t.Id) ?? t).ToList();

    static ModemInfo Cable(double power, double snr) => new(DateTime.Now.AddMinutes(-3), null,
        [.. Enumerable.Range(1, 8).Select(i => new DownChannel(i, i < 4 ? snr : 38, i < 4 ? power : 2))],
        [.. Enumerable.Range(1, 4).Select(i => new UpChannel(i, 44))], []);

    static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T t) yield return t;
            foreach (var deeper in Find<T>(child)) yield return deeper;
        }
    }

    public static T PageOf<T>(MainWindow window) => (T)(object)((TabItem)window.Tabs.SelectedItem).Content;

    static void Bottom(MainWindow window) => PageOf<TweaksPage>(window).Scroll.ScrollToEnd();

    static partial void Tweaks()
    {
        var bad = With(
            Tw("dns", TweakState.CanImprove, "Cloudflare contesta en 12 ms; el tuyo, en 48 ms.", "Cambiar"),
            Tw("energia", TweakState.CanImprove, "La placa puede dormirse cuando usás batería.", "Aplicar"),
            Tw("wifi", TweakState.CanImprove, "Señal regular en 2,4 GHz. Si ves la red de 5 GHz de tu módem, conectate a esa."));
        var applied = With(
            Tw("dns", TweakState.Applied, "Ahora usás el DNS de Cloudflare.", "Deshacer", true),
            Tw("energia", TweakState.Applied, "La placa Wi-Fi queda siempre despierta.", "Deshacer", true));
        var unknown = With(
            Tw("energia", TweakState.Unavailable, "Este equipo no deja ver el ahorro de energía del Wi-Fi."),
            Tw("recepcion", TweakState.Unavailable, "Windows tardó demasiado en responder."),
            Tw("entrega", TweakState.Info, "Comparte con compus de tu mismo grupo o empresa."));

        Hub H(List<Tweak>? tweaks, ModemInfo? modem = null) => new() { Tweaks = tweaks, HasLogin = modem != null, Modem = modem };
        var good = H(GoodTweaks(), Cable(2, 38));

        Shot("optimizar-bien", Page.Tweaks, good);
        Shot("optimizar-bien-entero", Page.Tweaks, good, height: 1000);
        Shot("optimizar-mejorar", Page.Tweaks, H(bad), height: 1040);
        Shot("optimizar-aplicadas", Page.Tweaks, H(applied, Cable(2, 38)));
        Shot("optimizar-mirando", Page.Tweaks, H(null));
        var applying = H(bad);
        applying.Applying = "dns";
        Shot("optimizar-aplicando", Page.Tweaks, applying);
        var measuring = H(bad, Cable(2, 38));
        measuring.Measuring = new(SpeedStage.Down, 0.4, 120, 20);
        Shot("optimizar-midiendo", Page.Tweaks, measuring);
        Shot("optimizar-reparar", Page.Tweaks, H(GoodTweaks()), after: w =>
        {
            var page = PageOf<TweaksPage>(w);
            Find<Button>(page.Tools).First().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            page.UpdateLayout();
            Bottom(w);
        });
        Shot("optimizar-sinver", Page.Tweaks, H(unknown), height: 1000);
        Shot("optimizar-resultado", Page.Tweaks, H(bad), after: w => PageOf<TweaksPage>(w).Note("dns", "No se aplicó ningún cambio."));

        Shot("optimizar-sinclave", Page.Tweaks, H(GoodTweaks()), after: Bottom);
        Shot("optimizar-senal-buena", Page.Tweaks, good, after: Bottom);
        Shot("optimizar-senal-floja", Page.Tweaks, H(GoodTweaks(), Cable(-10, 36)), after: Bottom);
        Shot("optimizar-senal-mala", Page.Tweaks, H(GoodTweaks(), Cable(-17, 28)), after: Bottom);
        Shot("optimizar-senal-error", Page.Tweaks, new() { Tweaks = GoodTweaks(), HasLogin = true, ModemNote = "El módem cierra la sesión apenas entro. Si tenés su página abierta en el navegador, cerrala y probá de nuevo." }, after: Bottom);
        Shot("optimizar-leyendo", Page.Tweaks, new() { Tweaks = GoodTweaks(), HasLogin = true, ReadingModem = true }, after: Bottom);

        Shot("optimizar-chica", Page.Tweaks, H(bad), 900, 600);
        Shot("optimizar-grande", Page.Tweaks, H(bad), scale: 1.25);
        Shot("optimizar-grande-reparar", Page.Tweaks, H(GoodTweaks(), Cable(-17, 28)), scale: 1.25, after: w =>
        {
            Find<Button>(PageOf<TweaksPage>(w).Tools).First().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            w.UpdateLayout();
            PageOf<TweaksPage>(w).UpdateLayout();
            Bottom(w);
        });
    }
}
