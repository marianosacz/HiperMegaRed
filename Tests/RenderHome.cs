using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HiperMegaRed;

// Inicio y la confirmación del reinicio. Las pasadas son inventadas; los textos salen del diagnóstico de verdad.
static partial class Render
{
    static readonly DateTime Six = DateTime.Today.AddHours(18);

    // 15 minutos de pasadas, una cada 5 segundos. Las pérdidas van en %.
    static Tick[] Line(double modem = 0, double isp = 0.2, double net = 0.2, double ms = 9, Func<int, Tick, Tick>? change = null)
    {
        var dice = new Random(5);
        // Repartida pareja, para que el número de la foto sea justo el que se pidió.
        double Ping(double i, double value, double loss) => Math.Floor(i * loss / 100) > Math.Floor((i - 1) * loss / 100) ? -1 : value + dice.NextDouble() * 1.5;
        return [.. Enumerable.Range(0, 180).Select(i =>
        {
            var t = new Tick(Six.AddSeconds(5 * (i - 179)), true, Ping(i, 1.5, modem), Ping(i, ms - 1, isp), Ping(i, ms, net), Ping(i + 4, ms, net), Ping(i + 8, ms + 1, net), i % 6 == 0 ? true : null, default, null);
            return change?.Invoke(i, t) ?? t;
        })];
    }

    static readonly SpeedResult Usual = new(Six.AddMinutes(-12), 180.4, 17.3, 12.4, 30, 60, 2, 0, 90, false), Full = Usual with { Down = 291.6 };

    static Hub Case(IReadOnlyList<Tick> ticks, SpeedResult? last, Action<Hub>? more = null)
    {
        var hub = new Hub { Settings = { PlanDown = 300 }, Recent = ticks, Last = last, HasLogin = true, Link = new Link("", 0, true, IPAddress.Loopback) };
        more?.Invoke(hub);
        hub.Now = Judge.Diagnose(hub.Recent, hub.Last, hub.Settings, hub.CallMode);
        return hub;
    }

    static partial void Home()
    {
        MainWindow.ToClipboard = _ => { };   // nunca el portapapeles de la persona
        void Page(string name, Hub hub, double width = 980, double height = 680, double scale = 1, Action<MainWindow>? after = null) =>
            Shot("inicio-" + name, HiperMegaRed.Page.Home, hub, width, height, scale, after);

        Hub Bad(Action<Hub>? more = null) => Case(Line(isp: 6, net: 9), Usual, more);
        Hub Good(Action<Hub>? more = null) => Case(Line(), Full, more);
        Tick Dead(Tick t) => t with { Isp = -1, NetA = -1, NetB = -1, Tcp = -1 };
        Hub Cut(Action<Hub>? more = null) => Case(Line(change: (i, t) => i > 170 ? Dead(t) : t), Full, h => { h.Cut = new(Six.AddSeconds(-45), Six, Spot.Isp, false); more?.Invoke(h); });

        Page("mal", Bad());
        Page("mal-chica", Bad(), 900, 600);
        Page("mal-125", Bad(), scale: 1.25);
        Page("mal-largo", Bad(h => h.Settings.Provider = "Cooperativa de Servicios Públicos Proveedor Demo"));
        Page("mal-largo-chica-125", Bad(h => h.Settings.Provider = "Cooperativa de Servicios Públicos Proveedor Demo"), 900, 600, 1.25);
        Page("mal-ya-reiniciado", Bad(h => h.Settings.LastRestart = Six.AddHours(-3)));
        Page("mal-pasando-el-proveedor", Case(Line(isp: 0, net: 9), Usual));
        Page("sin-clave", Bad(h => h.HasLogin = false));
        Page("bien", Good());
        Page("bien-chica", Good(), 900, 600);
        Page("bien-grande", Good(h => h.CallMode = true), 1920, 1000);
        Page("cortada", Cut());
        Page("cortada-sin-clave", Cut(h => h.HasLogin = false));
        Page("cortada-chica", Cut(), 900, 600);
        Page("sin-modem", Case(Line(change: (i, t) => i > 170 ? Dead(t) with { Modem = -1 } : t), Full));
        Page("sin-red", Case(Line(change: (i, t) => i > 170 ? new Tick(t.At, false, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, null, default, null) : t), Full, h => h.Link = null));
        Page("wifi", Case(Line(5, 5, 6), Full));
        Page("dns", Case(Line(change: (i, t) => i is 168 or 174 ? t with { Dns = false } : t), Full));
        Page("ocupada", Case(Line(change: (i, t) => i > 150 ? t with { NetA = 62, NetB = 60, Home = i % 6 == 0 ? new Rates(280, 3) : null } : t), Full));
        Page("ocupada-esta", Case(Line(change: (i, t) => i > 150 ? t with { NetA = 62, NetB = 60, Pc = new Rates(1, 15.5), Home = i % 6 == 0 ? new Rates(2, 16) : null } : t), Full));
        Page("menos-que-el-plan", Case(Line(), Usual));
        Page("wifi-lento", Case(Line(), Usual with { Down = 45, WifiMbps = 72 }));
        Page("demora-alta", Case(Line(ms: 400), Full));
        Page("medida-en-uso", Good(h => h.Last = Full with { InUse = new(45, 2) }));
        Page("medida-en-uso-chica-125", Good(h => h.Last = Full with { InUse = new(45, 2) }), 900, 600, 1.25);
        foreach (var (name, line) in new[] { ("otra-red", Line(ms: 30)), ("otra-red-cortada", Line(ms: 30, change: (i, t) => i > 170 ? Dead(t) : t)) })
        {
            var other = Case(line, null, h => h.NotHome = true);
            using var watch = new Watch(other.Settings);
            foreach (var t in line) watch.Process(t, notHome: true);
            other.Now = watch.Now;
            Page(name, other);
        }
        Page("mirando", Case(Line()[..3], Usual));
        Page("sin-medir", Case(Line(), null, h => h.Settings.PlanDown = 0));
        Page("sin-plan", Case(Line(), Usual, h => h.Settings.PlanDown = 0));
        Page("bloqueada", Good(h => (h.Settings.SpeedBlockedUntil, h.SpeedNote) = (DateTime.Now.AddMinutes(40), new SpeedBlockedException(DateTime.Now.AddMinutes(40)).Message)));
        Page("no-pudo-medir", Good(h => h.SpeedNote = "Se cortó la conexión durante la bajada. Probá medir de nuevo."));

        // La barra en las otras secciones, con "Reiniciar módem" a la derecha.
        Shot("inicio-barra", HiperMegaRed.Page.Monitor, Bad());
        Shot("inicio-barra-chica-125", HiperMegaRed.Page.Monitor, Bad(), 900, 600, 1.25);

        // Midiendo: cada etapa pasa por las anteriores, como en la realidad.
        SpeedProgress[] steps = [new(SpeedStage.Idle, .4, 0, 10.2), new(SpeedStage.Down, .25, 142.3, 26), new(SpeedStage.Up, .7, 15.6, 48)];
        for (var n = 1; n <= steps.Length; n++)
        {
            var hub = Good();
            void Measure(MainWindow w)
            {
                foreach (var step in steps[..n]) { hub.Measuring = step; w.Go(HiperMegaRed.Page.Home); }
            }
            Page($"midiendo-{n}", hub, after: Measure);
            if (n == 2) Page($"midiendo-{n}-chica", hub, 900, 600, after: Measure);
        }

        // Reinicio
        Page("confirmar", Bad(), after: w => w.AskRestart());
        Page("confirmar-chica-125", Bad(), 900, 600, 1.25, w => w.AskRestart());
        foreach (var stage in Enum.GetValues<RestartStage>())
        {
            var hub = Bad(h => (h.Restarting, h.RestartSince) = (stage, DateTime.Now.AddSeconds(-1 - 42 * (int)stage)));
            // El vigía cambia el cartel mientras el módem está apagado.
            if (stage is RestartStage.ModemOff or RestartStage.ModemOn)
            {
                using var watch = new Watch(hub.Settings) { ModemRestarting = true };
                foreach (var t in Line()[^8..]) watch.Process(Dead(t) with { Modem = stage == RestartStage.ModemOn ? 2 : -1 });
                (hub.Now, hub.Recent) = (watch.Now, watch.Recent);
            }
            Page($"reiniciando-{(int)stage + 1}", hub);
            if (stage == RestartStage.ModemOff) Page($"reiniciando-{(int)stage + 1}-chica", hub, 900, 600);
        }
        static void Restarted(Hub h, bool ok = true, string message = "Listo: el módem se reinició y ya tenés internet.") =>
            (h.Restart, h.RestartSince, h.LossBefore, h.SpeedBefore, h.Settings.LastRestart) = (new(ok, TimeSpan.FromSeconds(172), message), Six.AddMinutes(-20), 9, Usual with { Down = 92 }, Six.AddMinutes(-20));
        Page("reinicio-mirando", Case(Line()[..12], Usual, h => { Restarted(h); h.SpeedBefore = null; }));
        Page("reinicio-mirando-pasadas", Case(Line()[..60], Full, h => Restarted(h)));
        Page("reinicio-mejoro", Good(h => Restarted(h)));
        Page("reinicio-menos-que-el-plan", Case(Line(), Usual, h => Restarted(h)));
        Page("reinicio-no-mejoro", Bad(h => { Restarted(h); h.SpeedBefore = null; }));
        Page("reinicio-sin-internet", Cut(h => { Restarted(h); h.RestartSince = Six.AddMinutes(-1); }));
        Page("reinicio-y-otro-corte", Cut(h => { Restarted(h); h.RestartSince = Six.AddMinutes(-10); }));
        Page("reinicio-no-ocurrio", Bad(h => Restarted(h, false, "No se reinició: mandé la orden, pero el módem nunca se apagó. Probá de nuevo o desenchufalo 10 segundos.")));

        // El botón de copiar, con el portapapeles libre y tomado por otro programa.
        void Copy(MainWindow w, string button, int wait)
        {
            var all = (FrameworkElement)w.Content;
            all.Measure(new Size(980, 680));
            all.Arrange(new Rect(0, 0, 980, 680));
            all.UpdateLayout();
            var home = (HomePage)((TabItem)((TabControl)all.FindName("Tabs")).Items[0]).Content;
            Dispatcher.CurrentDispatcher.BeginInvoke(() => w.CopyReport((Button)home.FindName(button)));
            Pump(TimeSpan.FromMilliseconds(wait));
        }
        Page("copiando", Bad(), after: w => ((Button)Render.PageOf<HomePage>(w).FindName("SecondButton")).ContentTemplate = (DataTemplate)((FrameworkElement)w.Content).FindResource("ReadingModem"));
        Page("copiado", Bad(), after: w => Copy(w, "SecondButton", 600));
        Page("copiado-principal", Bad(h => h.Settings.LastRestart = Six.AddHours(-3)), after: w => Copy(w, "MainButton", 600));
        MainWindow.ToClipboard = _ => throw new ExternalException();
        Page("no-copiado", Bad(), after: w => Copy(w, "SecondButton", 600));
        MainWindow.ToClipboard = _ => { };
    }
}
