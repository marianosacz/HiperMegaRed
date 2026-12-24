using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HiperMegaRed;

static partial class SelfTest
{
    // Las secciones de verdad, sin mostrar ninguna ventana. WPF admite un solo App por proceso: estas pruebas comparten hilo.
    static readonly Lazy<Dispatcher> Screens = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }.InitializeComponent();
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.Result;
    });

    static Task OnScreens(Action test) => Screens.Value.InvokeAsync(test).Task;

    static Hub Shown() => new()
    {
        Settings = { PlanDown = 300 }, HasLogin = true, Last = new(DateTime.Now, 180, 17, 12, 30, 60, 2, 0, 90, false),
        Programs = [("chrome", 3800)],
    };

    static Task T_Screen_ReaderFindsEverything() => OnScreens(() =>
    {
        void Order(List<string> said, params string[] parts)
        {
            var from = 0;
            foreach (var part in parts)
            {
                from = said.FindIndex(from, s => s.StartsWith(part)) + 1;
                Check(from > 0, $"falta \"{part}\", o está fuera de orden, en:\n{string.Join("\n", said)}");
            }
        }
        var home = Render.Spoken(Render.Stage(Page.Home, Shown()));
        Order(home, "TabItem: Inicio", "Button: Reiniciar módem", "Text: Esta compu", "Text: Módem", "Text: Tu proveedor", "Text: Internet", "Button: Medir velocidad", "DataItem: Videollamadas: Bien. ", "CheckBox: Modo llamada o juego");
        var monitor = Render.Spoken(Render.Stage(Page.Monitor, Shown()));
        Order(monitor, "Group: Período", "RadioButton: En vivo", "RadioButton: 7 días", "Button: Copiar informe para tu proveedor");
        Order(monitor, "DataItem: Google Chrome: 3,8 GB");
        Order(Render.Spoken(Render.Stage(Page.Tweaks, Shown())), "TabItem: Optimizar", "Text: Tu módem");
        var settings = Render.Spoken(Render.Stage(Page.Settings, Shown(), height: 1000));
        Order(settings, "Group: Plan contratado, en megas", "RadioButton: 40", "RadioButton: No sé", "Text: Medir la velocidad solo", "Text: Cada medición gasta", "Group: Mediciones automáticas", "RadioButton: Nunca", "CheckBox: Iniciar con Windows");
        Check(!home.Concat(monitor).Concat(settings).Any(s => s.Contains(" { ") || s.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.PrivateUse)), "una fila o un dibujo se leen como código");
    });

    // El informe lleva la señal del módem aunque nunca se haya abierto Optimizar, y si ya se está leyendo espera esa lectura.
    static Task T_Screen_ReportReadsTheModem() => Screens.Value.InvokeAsync(async () =>
    {
        new Settings { ModemReady = true }.Save();
        using var sim = new HubSim { At = DateTime.Now };
        sim.Modem.SlowPath = "/st_docsis.html";
        sim.Hub.Start();
        string? copied = null;
        var before = MainWindow.ToClipboard;
        MainWindow.ToClipboard = text => copied = text;
        try
        {
            var (window, button) = (new MainWindow(sim.Hub), new Button());
            object? Template(string name) => ((FrameworkElement)window.Tabs.Parent).TryFindResource(name);
            _ = sim.Hub.ReadModem();
            window.CopyReport(button);
            Check(button.ContentTemplate != null && button.ContentTemplate == Template("ReadingModem"), "el botón no dice que está leyendo");
            await Until(() => copied != null, "copiar");
            await Until(() => button.ContentTemplate == Template("Copied"), "decir que copió");
        }
        finally { MainWindow.ToClipboard = before; sim.Hub.Stop(); }
        Check(copied!.Contains("Señal de bajada"), "sin la señal:\n" + copied);
        Equal(1, sim.Modem.Count("POST /goform/logon"), "ingresos al módem");
    }).Task.Unwrap();

    // Cada tecla se guarda: lo que deja de servir vuelve al plan de antes.
    static Task T_Screen_HalfTypedPlan() => OnScreens(() =>
    {
        var hub = Shown();
        SettingsPage page = null!;
        Render.Stage(Page.Settings, hub, after: w => page = Render.PageOf<SettingsPage>(w));
        void Type(string text) { for (var i = 1; i <= text.Length; i++) page.Custom.Text = text[..i]; }
        page.Other.IsChecked = true;
        Equal(300.0, hub.Settings.PlanDown, "eligió Otro y no escribió nada");
        foreach (var bad in new[] { "1.000", "200a", "12000" })
        {
            Type(bad);
            Equal(300.0, hub.Settings.PlanDown, bad);
            Check(page.PlanState.Text.StartsWith("No lo guardé"), $"{bad}: {page.PlanState.Text}");
        }
        Type("200");
        Equal(200.0, hub.Settings.PlanDown, "200");
        page.Custom.Text = "";
        Equal(300.0, hub.Settings.PlanDown, "lo borró");
        Type("20x");
        page.Plans.Children.OfType<RadioButton>().First(o => o.Content is "100").IsChecked = true;
        page.Other.IsChecked = true;
        Equal(100.0, hub.Settings.PlanDown, "volvió a Otro con algo que no sirve");
    });

    // Después de reiniciar no se canta victoria antes de tiempo: una pérdida que va y viene puede no verse en el primer minuto.
    static Task T_Screen_RestartResult() => OnScreens(() =>
    {
        string Said(double before, int count, Func<int, Tick>? tick = null, Action<Hub>? more = null)
        {
            var hub = Shown();
            (hub.Restart, hub.RestartSince, hub.LossBefore) = (new(true, TimeSpan.FromSeconds(170), "Listo: el módem se reinició y ya tenés internet."), Dawn.AddMinutes(-3), before);
            hub.Last = Speed(Dawn, 290);
            hub.Recent = Ticks(tick ?? (_ => Fine_), count);
            more?.Invoke(hub);
            hub.Now = Judge.Diagnose(hub.Recent, hub.Last, hub.Settings, false);
            HomePage page = null!;
            Render.Stage(Page.Home, hub, after: w => page = Render.PageOf<HomePage>(w));
            return $"{page.Headline.Text} {page.Detail.Text} {page.Todo.Text}".Replace('\u00A0', ' ');
        }
        Check(Said(9, 30).EndsWith("Estoy mirando si mejoró…"), "a los dos minutos: " + Said(9, 30));
        Check(Said(9, 120).Contains("Reiniciar sirvió: antes se perdía el 9 % de los datos, ahora 0 %."), "con pasadas de sobra: " + Said(9, 120));
        Check(Said(0, 30).Contains("Casi no se pierden datos."), "si antes no perdía, no hay nada que esperar: " + Said(0, 30));
        // La línea sigue mal, pero justo ahora casi no pierde: no se puede decir que sirvió.
        var slow = Said(9, 120, i => Fine_ with { NetA = 400, NetB = 400 });
        Check(slow.StartsWith(Judge.Trouble) && !slow.Contains("sirvió") && slow.Contains("Internet tarda 400 ms"), "sigue andando mal: " + slow);
        // Con menos megas que los del plan tampoco se canta victoria antes.
        void Short(Hub hub) => hub.Last = Speed(Dawn);
        Check(Said(9, 30, null, Short).EndsWith("Estoy mirando si mejoró…"), "menos que el plan: " + Said(9, 30, null, Short));
        Check(Said(9, 120, null, Short) is var below && below.StartsWith(Judge.BelowPlan) && below.Contains("Antes se perdía el 9 % de los datos, ahora 0 %."), "menos que el plan, con pasadas de sobra: " + below);
        // El módem o internet volvieron después de que el programa dejó de esperar.
        foreach (var (restarted, message) in new[] { (false, ModemRestart.NotBack), (true, "El módem se reinició, pero internet todavía no volvió.") })
        {
            void Slow(Hub hub) => hub.Restart = new(restarted, TimeSpan.FromMinutes(10), message);
            Equal($"Reinicio terminado {ModemRestart.Back} Estoy mirando si mejoró…", Said(9, 30, null, Slow), "recién vuelto");
            Check(Said(9, 120, null, Slow).Contains("Reiniciar sirvió"), "volvió hace rato: " + Said(9, 120, null, Slow));
            Check(Said(9, 30, i => Fine_ with { Modem = restarted ? 2 : -1, NetA = -1, NetB = -1, Tcp = -1 }, Slow).Contains("todavía no volvió"), "sigue sin volver");
        }
        // Los megas no se comparan si la casa estaba usando la línea.
        void Speeds(Hub hub) => (hub.SpeedBefore, hub.Last) = (Speed(Dawn.AddHours(-1), 92), Speed(Dawn, 290));
        Check(Said(9, 120, null, Speeds).Contains("Antes bajabas a 92 megas, ahora a 290."), "comparación");
        Check(!Said(9, 120, null, h => { Speeds(h); h.Last = h.Last! with { InUse = new(60, 1) }; }).Contains("Antes bajabas"), "comparó con la línea en uso");
    });

    // En una red ajena no hay nada que reiniciar ni que reclamar.
    static Task T_Screen_OtherNetwork() => OnScreens(() =>
    {
        foreach (var health in new[] { Health.Good, Health.Slow, Health.Down })
        {
            var hub = Shown();
            (hub.NotHome, hub.Now) = (true, new(health, health == Health.Good ? Spot.None : Spot.Isp, "x", "x", Advice.None));
            HomePage page = null!;
            var said = string.Join("\n", Render.Spoken(Render.Stage(Page.Home, hub, after: w => page = Render.PageOf<HomePage>(w))));
            Check(page.MainButton.Visibility == Visibility.Collapsed && page.SecondButton.Visibility == Visibility.Collapsed && page.Todo.Text.Contains("tocá Olvidar"), $"{health}: {page.Todo.Text}");
            Render.Stage(Page.Monitor, hub, after: w => Check(!w.BarRestart.IsEnabled, $"{health}: la barra ofrece reiniciar"));
            Check(!said.Contains("tu proveedor", StringComparison.OrdinalIgnoreCase) && !said.Contains("de tu casa") && !said.Contains("tu plan"), "habla de la casa:\n" + said);
        }
        // Si el reinicio no salió por eso, probar de nuevo tampoco va a andar.
        var failed = Shown();
        failed.Restart = new(false, TimeSpan.FromSeconds(1), "x");
        foreach (var away in new[] { true, false })
        {
            failed.NotHome = away;
            Render.Stage(Page.Home, failed, after: w => Equal(away ? Visibility.Collapsed : Visibility.Visible, Render.PageOf<HomePage>(w).MainButton.Visibility, "reintentar en otra red: " + away));
        }
    });

    // Un solo Tab entra a cada grupo por la opción elegida, y las flechas llegan a todas y dan la vuelta.
    static Task T_Screen_KeysReachEveryOption() => OnScreens(() =>
    {
        foreach (var (page, name, chosen) in new[] { (Page.Settings, "Plans", "300"), (Page.Settings, "Autos", "2 por día"), (Page.Monitor, "Ranges", "24 horas") })
        {
            Choices group = null!;
            using var hidden = Render.Hidden(Render.Stage(page, Shown(), after: w => group = (Choices)((FrameworkElement)((TabItem)w.Tabs.Items[(int)page]).Content).FindName(name)));
            var options = group.Children.OfType<RadioButton>().ToList();
            Equal(chosen, string.Join(",", options.GroupBy(o => o.TabIndex).MinBy(g => g.Key)!.Select(o => o.Content)), name + ": entrada con Tab");
            for (var i = 0; i < options.Count; i++)
                Equal(options[(i + 1) % options.Count], options[i].PredictFocus(FocusNavigationDirection.Right), $"{name}: a la derecha de {options[i].Content}");
        }
    });
}
