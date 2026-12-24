using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace HiperMegaRed;

partial class HomePage : UserControl, ISection
{
    enum Act { None, Restart, Password, Report, Tweaks, Dismiss }

    sealed record Status(Level Level, string Title, string Detail, string Todo, Act Main, Act Second = Act.None);
    // Un lugar del camino o el tramo entre dos. Fault: Good = anda. Off = hasta acá no se llega.
    sealed record Piece(string Note, Level Fault, bool Off, string Icon = "", string Name = "") { public bool Failing => Fault != Level.Good; }
    sealed record Step(string Name, Level Level, bool Started) 
    {
        public string Spoken => Name + (!Started ? ", falta" : Level == Level.Good ? ", listo" : ", en marcha");
        public override string ToString() => Spoken;
    }
    sealed record Gauge(string Name, string Value, string Unit, double Bar, string Note, string Live = "", bool Measuring = false, bool AskPlan = false);

    readonly MainWindow _window;
    readonly Hub _hub;
    readonly double[] _seen = [double.NaN, double.NaN, double.NaN];   // lo último que dio cada etapa de la medición en marcha
    Act _main, _second;
    long _changedAt;   // cuándo cambió lo que hace un botón

    public HomePage(MainWindow window, Hub hub)
    {
        (_window, _hub) = (window, hub);
        InitializeComponent();
    }

    public void Refresh()
    {
        var status = _hub.Restarting is { } stage ? Restarting(stage) : _hub.Restart is { } done ? Restarted(done) : Current();
        DrawStatus(status);
        DrawRoute(status.Level is Level.Fair or Level.Bad);
        DrawSpeed();
        // Con el módem reiniciándose da igual lo que diga el diagnóstico: todavía mira pasadas de antes.
        Fill(UseList, Uses.From(_hub.Last, _hub.Loss, Judge.NetDelay(_hub.Recent), _hub.Restarting == null ? _hub.Now : _hub.Now with { Health = Health.Unknown, Spot = Spot.Modem }));
        CallSwitch.IsChecked = _hub.CallMode;
    }

    // ---- Tarjeta de estado ----

    void DrawStatus(Status s)
    {
        Sign.Content = s.Level;
        (Headline.Text, Detail.Text, Todo.Text) = (s.Title, Glue(s.Detail), Glue(s.Todo));
        Todo.Visibility = If(s.Todo != "");
        if ((_main, _second) != (s.Main, s.Second)) _changedAt = Environment.TickCount64;
        (_main, _second) = (s.Main, s.Second);
        Set(MainButton, _main);
        Set(SecondButton, _second);
        // El color de acento es solo para lo que conviene hacer; copiar el informe y poner la clave van neutros.
        if (s.Main == Act.Tweaks || (s.Main == Act.Restart && _hub.Now.Advice == Advice.RestartModem)) MainButton.SetResourceReference(StyleProperty, "AccentButtonStyle");
        else MainButton.ClearValue(StyleProperty);

        Clock.Visibility = Steps.Visibility = If(_hub.Restarting != null);
        if (_hub.Restarting is { } now)
        {
            Clock.Text = (DateTime.Now - _hub.RestartSince).ToString(@"m\:ss", Format.Ar);
            string[] names = ["Orden enviada", "Módem apagado", "Módem prendido", "Internet de vuelta"];
            Fill(Steps, [.. names.Select((name, i) => new Step(name, (int)now > i ? Level.Good : Level.Unknown, (int)now >= i))]);
        }

        Announce(Headline, $"{s.Title}. {s.Detail} {s.Todo}", (s.Title, _hub.Restarting));
    }

    // Para quien usa lector de pantalla. El texto queda siempre al día, pero solo avisa cuando cambia key: si no, leería cada número nuevo.
    static void Announce(TextBlock block, string text, object? key)
    {
        AutomationProperties.SetName(block, text);
        if (Equals(block.Tag, key)) return;
        block.Tag = key;
        UIElementAutomationPeer.FromElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    // Lo que dice el diagnóstico y qué hacer.
    Status Current()
    {
        var (now, isp, time) = (_hub.Now, _hub.Settings.Provider, RestartTime(_hub.Settings));
        var (todo, main) = now switch
        {
            _ when _hub.NotHome && now is not ({ Advice: Advice.OpenTweaks } or { Spot: Spot.Pc }) => ("Si es tu casa y te cambiaron el módem, andá a Ajustes, tocá Olvidar y poné la clave del nuevo.", Act.None),
            { Advice: Advice.RestartModem } when !_hub.HasLogin => ("Para reiniciarlo desde acá hace falta la clave del módem. Si no, desenchufalo 10 segundos.", Act.Password),
            { Advice: Advice.RestartModem, Health: Health.Down } => ($"Probá reiniciar el módem: tarda {time}. Si no vuelve, llamá a {isp}.", Act.Restart),
            { Advice: Advice.RestartModem } => ($"Probá reiniciar el módem. Te quedás sin internet {time}.", Act.Restart),
            { Title: Judge.BelowPlan } => ($"Medí de nuevo. Si da parecido, pasale el informe a {isp}.", Act.Report),
            { Advice: Advice.CopyReport } => ($"Pasale el informe a {isp}: tiene todo lo que medí.", Act.Report),
            { Advice: Advice.OpenTweaks } => ("En Optimizar podés cambiarlo por otro.", Act.Tweaks),
            { Health: Health.Down, Spot: Spot.Pc } => ("Tocá el ícono de red, al lado del reloj, y elegí tu Wi-Fi.", Act.None),
            { Health: Health.Down } => ("Si tiene luces, desenchufalo 10 segundos y volvé a enchufarlo.", Act.None),
            { Health: Health.Good } or { Spot: Spot.Home } => ("No tenés que hacer nada.", Act.Restart),
            _ => ("", Act.Restart),
        };
        var second = _hub.NotHome ? Act.None : main is Act.Report or Act.Tweaks ? Act.Restart : now.Spot == Spot.Isp ? Act.Report : Act.None;
        return new(now.Health switch { Health.Good => Level.Good, Health.Slow => Level.Fair, Health.Down => Level.Bad, _ => Level.Unknown },
            now.Title, now.Detail, todo, main, second);
    }

    Status Restarting(RestartStage stage) => new(Level.Unknown, "Reiniciando el módem", stage switch
    {
        RestartStage.Sending => "Le estoy mandando la orden.",
        RestartStage.Sent => "Ya recibió la orden. Espero que se apague.",
        RestartStage.ModemOff => "Se apagó y está volviendo a prender. Es normal quedarse sin internet.",
        RestartStage.ModemOn => $"Ya prendió. Ahora se está conectando con {_hub.Settings.Provider}.",
        _ => "Ya volvió internet. Reviso que todo haya quedado bien.",
    }, $"No lo desenchufes. Suele tardar {RestartTime(_hub.Settings)}.", Act.None);

    // El resultado queda hasta que la persona toca "Listo". Si mientras tanto aparece otro problema, manda el problema.
    Status Restarted(RestartResult done)
    {
        var (now, current) = (_hub.Now, Current());
        // MS: 2026-12-22: a los 10 minutos se deja de esperar, pero el módem o internet pueden volver después: ahí aquel texto ya no vale.
        var back = _hub.Recent is [.., var tick] && CutDetector.Online(tick);
        if (!done.Restarted && !(back && done.Message == ModemRestart.NotBack)) return new(now.Health == Health.Down ? Level.Bad : Level.Fair, "El reinicio no salió bien", done.Message, "", _hub.NotHome ? Act.None : _hub.HasLogin ? Act.Restart : Act.Password, Act.Dismiss);
        if (now.Spot is not (Spot.None or Spot.Isp) || _hub.Cut?.Start > _hub.RestartSince + done.Elapsed) return current with { Second = Act.Dismiss };
        if (now.Health == Health.Down)
            return current with { Detail = "El módem se reinició, pero internet todavía no volvió.", Todo = $"Si en unos minutos sigue igual, llamá a {_hub.Settings.Provider}.", Main = Act.Report, Second = Act.Dismiss };

        double before = _hub.LossBefore, after = _hub.Loss;
        // MS: 2026-12-22: una pérdida que va y viene puede no aparecer en el primer minuto: hacen falta 100 pasadas para cantar victoria.
        var unsure = now.Health == Health.Good && after >= 3;
        if (now.Health == Health.Unknown || double.IsNaN(after) || (now.Title != Judge.Trouble && !(before < 3 && after < 3) && _hub.Recent.Count < 100))
            return new(Level.Unknown, "Reinicio terminado", back ? ModemRestart.Back : done.Message, "Estoy mirando si mejoró…", Act.Dismiss);

        var better = now.Health == Health.Good && after < 3 && after <= before / 2;
        // Si lo que anda mal no es la pérdida sino la demora, hay que decirlo.
        var detail = unsure || (now.Title == Judge.Trouble && after < 3) ? now.Detail : before >= 3
            ? $"{(better ? "Reiniciar sirvió: antes" : after >= 3 ? "Reiniciar no alcanzó: antes" : "Antes")} se perdía el {before:0} % de los datos, ahora {(after < .5 ? "" : "el ")}{after:0} %."
            : after < 3 ? "Casi no se pierden datos." : $"Se pierde el {after:0} % de los datos.";
        if (_hub.SpeedBefore is { InUse.Much: false } old && _hub.Last is { InUse.Much: false } last && last.At > _hub.RestartSince)
            detail += $" Antes bajabas a {Format.Number(old.Down)} megas, ahora a {Format.Number(last.Down)}.";
        return now.Health == Health.Good ? current with { Detail = detail, Todo = "No tenés que hacer nada más.", Main = Act.Dismiss }
            : current with { Detail = detail, Second = Act.Dismiss };
    }

    void Set(Button button, Act act)
    {
        button.Visibility = If(act != Act.None);
        (button.Tag, button.Content) = act switch
        {
            Act.Restart => ("\uE72C", "Reiniciar módem"),
            Act.Password => ("\uE8D7", "Poner la clave"),
            Act.Report => ("\uE8C8", $"Copiar informe para {_hub.Settings.Provider}"),
            Act.Tweaks => ("\uE9E9", "Ir a Optimizar"),
            _ => ("\uE73E", "Listo"),
        };
        button.IsEnabled = act is not (Act.Restart or Act.Password) || !_hub.Busy;
    }

    void OnMain(object sender, RoutedEventArgs e) => Do(_main, MainButton);
    void OnSecond(object sender, RoutedEventArgs e) => Do(_second, SecondButton);

    // Un botón que acaba de cambiar no cuenta: el clic (o el segundo de un doble clic) era para lo que decía antes.
    bool JustChanged => Environment.TickCount64 - _changedAt < 500;

    void Do(Act act, Button button)
    {
        if (JustChanged) return;
        switch (act)
        {
            case Act.Restart or Act.Password: _window.AskRestart(); break;   // sin clave guardada, lleva a ponerla
            case Act.Report: _window.CopyReport(button); break;
            case Act.Tweaks: _window.Go(Page.Tweaks); break;
            case Act.Dismiss: _hub.DismissRestart(); break;
        }
    }

    // ---- El camino: 0 compu, 2 módem, 4 proveedor, 6 internet; los impares son los tramos. ----

    // alarm: si la tarjeta de arriba no da una mala noticia, el camino tampoco.
    void DrawRoute(bool alarm)
    {
        var (now, recent) = (_hub.Now, _hub.Recent);
        var broken = Broken(now, recent);
        var fault = alarm ? broken : -1;
        // Hasta dónde se llega: con un corte, hasta lo que falla; reiniciando, según la etapa.
        var reach = _hub.Restarting switch { RestartStage.ModemOff => 0, RestartStage.ModemOn => 2, _ => now.Health == Health.Down && broken >= 0 ? broken : 6 };
        var level = now.Health == Health.Down ? Level.Bad : Level.Fair;
        var said = now.Spot switch
        {
            Spot.Home => fault == 0 ? "Usa casi toda la línea" : "Mucho uso en tu casa",
            Spot.Dns => "Falla lo que encuentra las páginas",
            _ => now.Title == Judge.BelowPlan ? "Acá llega menos" : "Acá está el\u00A0problema",
        };

        var lately = recent.Where(t => recent[^1].At - t.At <= TimeSpan.FromMinutes(5)).ToArray();
        double modem = Median(lately.Select(t => t.Modem)), net = Median(lately.Select(t => t.NetA >= 0 ? t.NetA : t.NetB));
        // MS: 2026-12-22: cada tramo muestra lo suyo, así la suma da la demora total. El primer salto a veces contesta más
        // tarde que internet, porque atiende los pings al final: no puede sumar más que el total.
        var isp = Math.Min(Median(lately.Select(t => t.Isp)), net);

        // El nombre de fábrica va en medio de una frase; acá está suelto y empieza con mayúscula.
        var provider = _hub.Settings.Provider == Settings.DefaultProvider ? "Tu proveedor" : _hub.Settings.Provider;
        string[] names = ["Esta compu", "Módem", _hub.NotHome ? "Proveedor" : provider, "Internet"];
        Piece Stop(int i, string icon, string note) => new(i == fault ? said : note, i == fault ? level : Level.Good, i > reach, icon, names[i / 2]);
        Piece Leg(int i, double ms)
        {
            var note = i == fault ? said : i > reach || double.IsNaN(ms) ? "" : ms < 1 ? "menos de 1 ms" : $"{ms:0} ms de demora";
            // El nombre es para el lector de pantalla, que no ve entre qué lugares está.
            return new(note, i == fault ? level : Level.Good, i > reach, Name: note == "" ? "" : $"Entre {names[i / 2]} {(names[i / 2 + 1].StartsWith('I') ? "e" : "y")} {names[i / 2 + 1]}: {note}");
        }
        Piece[] pieces =
        [
            Stop(0, "\uE7F8", _hub.Link switch { null => "", { Wifi: true } => "Conectada por Wi\u2011Fi", _ => "Conectada por cable" }),
            Leg(1, modem),
            Stop(2, "", _hub.NotHome ? "El aparato de esta red" : "El aparato de tu casa"),
            Leg(3, isp - modem),
            Stop(4, "\uEC05", _hub.NotHome ? "La compañía de esta red" : "Tu compañía de internet"),
            Leg(5, net - isp),
            Stop(6, "\uE774", "Páginas, videos, juegos"),
        ];
        if (Route.DataContext is not Piece[] old || !old.SequenceEqual(pieces)) Route.DataContext = pieces;

        var brush = fault < 0 ? "CardStrokeColorDefaultBrush" : level == Level.Bad ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush";
        StatusCard.SetResourceReference(Border.BorderBrushProperty, brush);
        Wire.SetResourceReference(Shape.FillProperty, brush);
        Wire.Visibility = If(fault >= 0);
        Grid.SetColumn(Wire, Math.Max(0, fault));
        Wire.Height = fault % 2 == 0 ? 8 : 46;   // hasta el signo: arriba del círculo o en el medio de la línea
    }

    // Qué parte del camino se marca; -1 = ninguna.
    internal static int Broken(Diagnosis now, IReadOnlyList<Tick> recent) => now.Health is Health.Good or Health.Unknown ? -1 : now.Spot switch
    {
        Spot.Pc => 0,
        Spot.Wifi or Spot.Modem => 1,
        // MS: 2026-12-22: la línea ocupada no es una falla de nadie de afuera: se marca quién la usa, esta compu o el resto de la casa.
        Spot.Home => now.Detail.StartsWith("Esta compu") ? 0 : 2,
        // Los megas del plan se venden entre el módem y el proveedor.
        Spot.Isp => now.Title == Judge.BelowPlan || HopFails(now, recent) ? 3 : 5,
        // El DNS puede ser del proveedor, del módem o de otro: se marca lo que la persona ve fallar, sin acusar a ninguno.
        Spot.Dns => 6,
        _ => -1,
    };

    // ¿El primer equipo del proveedor también falla? Sin datos, sí: es lo más cercano.
    static bool HopFails(Diagnosis now, IReadOnlyList<Tick> recent)
    {
        // Con un corte cuenta si contesta ahora, no lo que perdía antes.
        if (now.Health == Health.Down) return !recent.TakeLast(3).Any(t => t.Isp >= 0);
        var hops = recent.Where(t => recent[^1].At - t.At <= TimeSpan.FromMinutes(5) && !double.IsNaN(t.Isp)).ToArray();
        return hops.Count(t => t.Isp < 0) >= hops.Length * .02 || Median(hops.Select(t => t.Isp)) >= Judge.Late;
    }

    static double Median(IEnumerable<double> values) => Judge.Quantile(values, .5);

    // ---- Velocidad ----

    void DrawSpeed()
    {
        var (last, plan, live) = (_hub.Last, _hub.NotHome ? 0 : _hub.Settings.PlanDown, _hub.Measuring);
        if (live == null) Array.Fill(_seen, double.NaN);
        else if (live.Value.Stage != SpeedStage.Done) _seen[(int)live.Value.Stage] = live.Value.Stage == SpeedStage.Idle ? live.Value.Ms : live.Value.Mbps;

        Gauge Cell(SpeedStage stage, string name, string unit, double value, double bar, string note, bool askPlan = false)
        {
            if (live is { } p)
            {
                var ended = p.Stage > stage;
                (value, bar) = (_seen[(int)stage], ended ? 100 : p.Stage == stage ? 100 * p.Fraction : 0);
                return new(name, Format.Number(value), value >= 0 ? unit : "", bar, note, ended ? "Listo" : p.Stage == stage ? "Midiendo ahora" : "En espera", true, askPlan);
            }
            return new(name, Format.Number(value), value >= 0 ? unit : "", bar, note, AskPlan: askPlan);
        }
        var loaded = last == null ? double.NaN : Math.Max(last.DownMs, last.UpMs);
        Gauges.DataContext = new[]
        {
            Cell(SpeedStage.Down, "Bajada", "megas", last?.Down ?? double.NaN, last != null && plan > 0 ? Math.Min(100, 100 * last.Down / plan) : -1,
                last == null ? "Lo que te llega: páginas, videos" : plan > 0 ? $"{100 * last.Down / plan:0} % de tu plan de {Format.Number(plan)}" : "", last != null && plan <= 0 && !_hub.NotHome),
            Cell(SpeedStage.Up, "Subida", "megas", last?.Up ?? double.NaN, -1, "Lo que mandás: fotos, tu\u00A0cámara"),
            Cell(SpeedStage.Idle, "Demora", "ms", last?.IdleMs ?? double.NaN, -1, last == null ? "Lo que tarda en responder" : loaded > 0 ? $"{Format.Number(loaded)} ms cuando la línea está\u00A0ocupada" : ""),
        };

        var offline = _hub.Now.Health == Health.Down || _hub.Restarting != null;
        MeasureButton.IsEnabled = live != null || (!_hub.Busy && !offline && _hub.Blocked == null);
        var (icon, label) = live != null ? ("\uE711", "Cancelar") : ("\uEC4A", "Medir velocidad");
        if (!label.Equals(MeasureButton.Content)) _changedAt = Environment.TickCount64;
        (MeasureButton.Tag, MeasureButton.Content) = (icon, label);
        if (live is { } now)
        {
            var left = SecondsLeft(now);
            SpeedTitle.Text = $"Midiendo la velocidad: paso {Math.Min(3, (int)now.Stage + 1)} de 3";
            SpeedWhen.Text = $"{(left > 1 ? $"Faltan unos {left} segundos." : "Ya casi termino.")} Mejor no uses internet mientras tanto.";
            SpeedNote.Visibility = Visibility.Collapsed;
            Announce(SpeedTitle, SpeedTitle.Text, now.Stage);
            return;
        }
        SpeedTitle.Text = "Última medición";
        SpeedWhen.Text = last == null ? "Todavía no mediste la velocidad. Tarda unos 15 segundos."
            : $"Medido {When(last.At, DateTime.Now)}{(_hub.Restarting != null ? ", antes de reiniciar" : offline ? ", antes del corte" : last.InUse.Much ? $", con {Format.Number(Math.Max(last.InUse.Down, last.InUse.Up))} megas ya en uso" : "")}";
        SpeedNote.Text = _hub.Restarting != null ? "Vas a poder medir cuando termine el reinicio." : offline ? "Vas a poder medir cuando vuelva internet." : _hub.Blocked ?? _hub.SpeedNote ?? "";
        SpeedNote.Visibility = If(SpeedNote.Text != "");
        var result = last == null ? "" : $": {Format.Number(last.Down)} megas de bajada, {Format.Number(last.Up)} de subida y {Format.Number(last.IdleMs)} ms de demora.";
        Announce(SpeedTitle, $"{SpeedTitle.Text}. {SpeedWhen.Text}{result} {SpeedNote.Text}", null);
    }

    void OnMeasure(object sender, RoutedEventArgs e)
    {
        if (JustChanged) return;
        if (_hub.Measuring == null) _ = _hub.Measure(auto: false);
        else _hub.CancelMeasure();
    }

    void OnPlan(object sender, RoutedEventArgs e) => _window.AskPlan();
    void OnCallMode(object sender, RoutedEventArgs e) => _hub.SetCallMode(CallSwitch.IsChecked == true);

    // ---- Palabras y números ----

    static Visibility If(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    // No rearma una lista que no cambió.
    static void Fill<T>(ItemsControl list, T[] items)
    {
        if (list.ItemsSource is not T[] old || !old.SequenceEqual(items)) list.ItemsSource = items;
    }

    // Un renglón nunca separa un número de su unidad ni corta "Wi-Fi".
    static string Glue(string text) => Regex.Replace(text.Replace("Wi-Fi", "Wi\u2011Fi"), @"(\d) ", "$1\u00A0");

    // Lo que tarda el reinicio: lo que tardó el último o, sin ninguno, 3 minutos.
    internal static string RestartTime(Settings s) => Math.Ceiling((s.RestartSeconds > 0 ? s.RestartSeconds : 180) / 60) is > 1 and var n ? $"unos {n:0} minutos" : "un minuto";

    // "hoy a las 17:48", "ayer a las 9:10", "el 14/12 a la 1:05"
    internal static string When(DateTime at, DateTime now) =>
        (at.Date == now.Date ? "hoy" : at.Date == now.Date.AddDays(-1) ? "ayer" : at.ToString("'el 'd/M", Format.Ar)) + (at.Hour == 1 ? " a la " : " a las ") + at.ToString("H:mm", Format.Ar);

    // Una medición completa tarda unos 15 segundos: 2,5 en reposo, 5,5 de bajada y 7 de subida, con lo que lleva cerrar cada una.
    internal static int SecondsLeft(SpeedProgress p) => (int)Math.Ceiling(p.Stage switch
    {
        SpeedStage.Idle => 12.5 + 2.5 * (1 - p.Fraction),
        SpeedStage.Down => 7 + 5.5 * (1 - p.Fraction),
        SpeedStage.Up => 7 * (1 - p.Fraction),
        _ => 0,
    });
}
