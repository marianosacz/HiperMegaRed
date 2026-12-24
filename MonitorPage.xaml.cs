using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace HiperMegaRed;

// ToString es lo que dice el lector de pantalla de cada fila.
sealed record DayRow(string Day) { public override string ToString() => Day; }
sealed record EventRow(string Time, string Glyph, bool Cut, string Text, string Detail) { public override string ToString() => $"{Time}: {Text}. {Detail}"; }
sealed record ProgramRow(string Name, string Amount, double Percent) { public override string ToString() => $"{Name}: {Amount}"; }

enum Period { Live, Day, Week }

partial class MonitorPage : UserControl, ISection
{
    sealed record Log(DateTime At, Sample[] Minutes, List<Outage> Outages, List<SpeedResult> Speeds);

    readonly MainWindow _window;
    readonly Hub _hub;
    readonly double[] _max = new double[4];
    Log? _log;
    DateTime _askedAt;
    Outage? _cut;
    SpeedResult? _last;
    string _provider = "";
    object? _programs = new();   // distinto de cualquier lista y de null: la primera vez se dibuja
    Period _period = Period.Day;

    internal bool Loading { get; private set; }

    public MonitorPage(MainWindow window, Hub hub)
    {
        _window = window;
        _hub = hub;
        InitializeComponent();
        Day.IsChecked = true;
        foreach (var (option, period) in new[] { (Live, Period.Live), (Day, Period.Day), (Week, Period.Week) }) option.Checked += (_, _) => Choose(period);
        // Con lugar de sobra los gráficos se estiran; sin lugar, la página se desplaza.
        Scroller.ScrollChanged += (_, _) => Root.MinHeight = Math.Max(0, Scroller.ViewportHeight - Root.Margin.Top - Root.Margin.Bottom);
    }

    internal void Choose(Period period)
    {
        _period = period;
        (period == Period.Live ? Live : period == Period.Week ? Week : Day).IsChecked = true;
        Array.Clear(_max);
        Refresh();
    }

    public void Opened()
    {
        Load();
        _ = _hub.LoadPrograms();
    }

    // El historial se lee aparte. Siempre los 7 días: cambiar de período no vuelve a leer, así que gana el último elegido.
    void Load()
    {
        _askedAt = DateTime.Now;
        if (Loading) return;
        Loading = true;
        Task.Run(() =>
        {
            Log? log = null;
            try
            {
                var now = DateTime.Now;
                var since = now.AddDays(-7);
                var minutes = History.Minutes(since).Select(m => new Sample(m.At, m.HomeDown, m.HomeUp, m.PcDown, m.PcUp, m.MsNet, m.LossNet)).ToArray();
                log = new(now, minutes, History.Outages(since), History.Speeds(since));
            }
            // Si el disco falla se deja lo que había y en un minuto se prueba de nuevo.
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { }
            Dispatcher.BeginInvoke(() =>
            {
                Loading = false;
                _log = log ?? _log;
                Refresh();
            });
        });
    }

    public void Refresh()
    {
        var now = DateTime.Now;
        // Un corte que termina o una medición nueva se ven enseguida; lo demás, una vez por minuto.
        var news = (_cut != null && _hub.Cut == null) || _last != _hub.Last;
        _cut = _hub.Cut;
        _last = _hub.Last;
        if (news || now - _askedAt >= TimeSpan.FromMinutes(1)) Load();

        if (_provider != _hub.Settings.Provider)
        {
            _provider = _hub.Settings.Provider;
            Copy.Content = $"Copiar informe para {_provider}";
        }

        var outages = (_log?.Outages ?? []).ToList();
        if (_hub.Cut is { } open) outages.Add(open with { End = now });

        ShowCharts(now, outages);
        ShowNow(now);
        ShowEvents(now, outages);
        ShowPrograms();
    }

    void ShowCharts(DateTime now, List<Outage> outages)
    {
        DateTime from, to;
        Sample[] samples;
        TimeSpan step;
        if (_period == Period.Live)
        {
            samples = ChartMath.FromTicks(_hub.Recent);
            to = samples.Length > 0 ? samples[^1].At : now;
            // Recién arrancado, la ventana es corta para que los pocos puntos se vean.
            var first = samples.Length > 0 ? samples[0].At : to;
            from = new[] { first, to.AddMinutes(-1) }.Min();
            if (from < to.AddMinutes(-15)) from = to.AddMinutes(-15);
            step = TimeSpan.FromSeconds(6);
        }
        else
        {
            var at = _log?.At ?? now;
            to = new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, at.Kind);
            from = to.AddDays(_period == Period.Week ? -7 : -1);
            samples = _log?.Minutes ?? [];
            // Con menos de una hora de historia en total, se muestra esa hora y no un día casi vacío.
            if (samples.Length > 0 && samples[0].At > to.AddHours(-1)) from = to.AddHours(-1);
            step = TimeSpan.FromMinutes(1);
        }

        var inside = samples.Any(s => s.At >= from && s.At <= to);
        var reading = _period != Period.Live && _log == null;
        var cuts = outages.Where(o => o.End >= from && o.Start <= (_period == Period.Live ? now : to.AddMinutes(1))).ToList();
        ShowHeadline(cuts, inside, reading, young: _period != Period.Live && (samples.Length == 0 || samples[0].At > to.AddHours(-1)));

        Empty.Visibility = inside ? Visibility.Collapsed : Visibility.Visible;
        Charts.Visibility = inside ? Visibility.Visible : Visibility.Collapsed;
        if (!inside)
        {
            var since = _hub.Recent.Count > 0 ? now - _hub.Recent[0].At : TimeSpan.Zero;
            EmptyText.Text = reading ? "Leyendo la historia…"
                : _log?.Minutes.Length > 0 ? "No hay datos de este período."
                : since.TotalMinutes < 1 ? "Todavía no hay historia. Recién empiezo a mirar."
                : $"Todavía no hay historia. Empecé a mirar hace {Format.Long(TimeSpan.FromMinutes((int)since.TotalMinutes))}.";
            return;
        }

        var points = ChartMath.Group(ChartMath.OutsideCuts(samples, cuts, _period == Period.Live ? default : step), from, to, step);
        var times = points.Select(p => p.At).ToArray();
        var marks = cuts.Select(o => new ChartCut(o.Start, o.End, o.Ours ? "Reinicio" : "Corte de " + o.Lasted(Format.Short), o.Ours)).ToList();
        double[] Values(Func<Bucket, double> pick) => points.Select(pick).ToArray();

        void Draw(Chart chart, int slot, double floor, params ChartSeries[] series)
        {
            var top = series.SelectMany(s => s.Peak ?? s.Values).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
            _max[slot] = ChartMath.Scale(top, _max[slot], floor);
            chart.Show(new(from, to, times, series, _max[slot], marks));
        }

        var home = points.Any(p => !double.IsNaN(p.Down));
        HomeLegend.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        ChartSeries[] Usage(Func<Bucket, double> house, Func<Bucket, double> pc)
        {
            var mine = new ChartSeries("Esta compu", SeriesKind.Dashed, Values(pc));
            return home ? [new("Toda la casa", SeriesKind.Area, Values(house)), mine] : [mine];
        }
        // Las dos cuentas se toman con segundos de diferencia: la de la casa no puede dar menos que la de esta compu.
        Draw(DownChart, 0, 10, Usage(p => Math.Max(p.Down, p.PcDown), p => p.PcDown));
        Draw(UpChart, 1, 4, Usage(p => Math.Max(p.Up, p.PcUp), p => p.PcUp));
        Draw(DelayChart, 2, 40, new ChartSeries("Demora", SeriesKind.Line, Values(p => p.Ms)));
        Draw(LossChart, 3, 10, new ChartSeries("Perdidos", SeriesKind.Bars, Values(p => p.Loss), Values(p => p.LossPeak)));
    }

    void ShowHeadline(List<Outage> cuts, bool inside, bool reading, bool young)
    {
        var real = cuts.Where(o => !o.Ours).ToList();
        string text;
        if (real.Count == 1) text = $"1 corte de {real[0].Lasted(Format.Long)}";
        else if (real.Count > 1) text = $"{real.Count} cortes, el más largo de {real.MaxBy(o => o.End - o.Start)!.Lasted(Format.Long)}";
        else if (reading || !inside) text = "Monitoreo";   // el aviso va en el lugar de los gráficos
        else if (young) text = "No vi cortes desde que empecé a mirar";
        else text = _period switch
        {
            Period.Live => "No vi cortes en los últimos minutos",
            Period.Day => "No vi cortes en las últimas 24 horas",
            _ => "No vi cortes en los últimos 7 días",
        };
        if (Headline.Text == text) return;
        var first = Headline.Text.Length == 0;
        Headline.Text = text;
        if (!first) UIElementAutomationPeer.CreatePeerForElement(Headline)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void ShowNow(DateTime now)
    {
        var text = _hub.Now.Health == Health.Unknown ? _hub.Now.Title : $"Ahora: {char.ToLower(_hub.Now.Title[0])}{_hub.Now.Title[1..]}.";
        if (_hub.Cut == null && _hub.Now.Health != Health.Down && _hub.Recent.Count > 0)
        {
            var last = _hub.Recent[^1];
            var home = _hub.Recent.LastOrDefault(t => t.Home != null && last.At - t.At <= TimeSpan.FromSeconds(70)).Home;
            var r = home ?? last.Pc;
            if (last.Link) text += $" {(home != null ? "La casa" : "Esta compu")} está bajando {Format.Number(r.Down)} megas y subiendo {Format.Number(r.Up)}.";
        }
        NowLine.Text = text;
    }

    void ShowEvents(DateTime now, List<Outage> outages)
    {
        var events = outages.Select(o =>
        {
            var going = o == outages[^1] && _hub.Cut != null;
            var row = o.Ours
                ? new EventRow("", "\uE72C", false, "Reinicio del módem", $"Lo pediste vos ({Format.Long(o.End - o.Start)}). No cuenta como corte.")
                : new EventRow("", "", true, going ? $"Corte en curso, hace {Format.Long(o.End - o.Start)}" : $"Corte de {o.Lasted(Format.Long)}", Where(o.Spot));
            return (At: o.Start, Row: row);
        }).Concat((_log?.Speeds ?? []).Select(s => (At: s.At, Row: new EventRow("", "\uEC4A", false, "Medición", $"{Format.Number(s.Down)} megas de bajada, {Format.Number(s.Up)} de subida{(s.InUse.Much ? ", con la línea en uso" : "")}"))));

        var rows = new List<object>();
        var day = DateTime.MaxValue;
        foreach (var (at, row) in events.OrderByDescending(e => e.At).Take(60))
        {
            if (at.Date != day)
            {
                day = at.Date;
                var name = day.ToString("dddd d 'de' MMMM", Format.Ar);
                rows.Add(new DayRow(day == now.Date ? "Hoy" : day == now.Date.AddDays(-1) ? "Ayer" : char.ToUpper(name[0]) + name[1..]));
            }
            rows.Add(row with { Time = at.ToString("HH:mm", CultureInfo.InvariantCulture) });
        }
        EventsNote.Visibility = rows.Count == 0 && _log != null ? Visibility.Visible : Visibility.Collapsed;
        // Solo si cambió, para no perder el lugar de la lista.
        if (EventList.ItemsSource is not List<object> old || !old.SequenceEqual(rows)) EventList.ItemsSource = rows;
    }

    static string Where(Spot spot) => spot switch
    {
        Spot.Isp => "El módem respondía, sin salida a internet",
        Spot.Modem => "El módem no respondía",
        Spot.Pc => "Esta compu se quedó sin red",
        Spot.Wifi => "Falló el Wi-Fi",
        _ => "No se sabe dónde falló",
    };

    void ShowPrograms()
    {
        if (ReferenceEquals(_programs, _hub.Programs)) return;
        _programs = _hub.Programs;
        var list = (_hub.Programs ?? []).GroupBy(p => Friendly(p.Program))
            .Select(g => (Name: g.Key, Mb: g.Sum(p => p.MegaBytes))).OrderByDescending(p => p.Mb).Take(5).ToList();
        ProgramList.ItemsSource = list.Select(p => new ProgramRow(p.Name,
            p.Mb >= 1000 ? (p.Mb / 1000).ToString("0.0", Format.Ar) + " GB" : p.Mb < 1 ? "menos de 1 MB" : p.Mb.ToString("0", Format.Ar) + " MB",
            100 * p.Mb / list[0].Mb)).ToList();
        ProgramsNote.Text = _hub.Programs == null ? "Leyendo…" : "No pude saber qué programas usaron internet.";
        ProgramsNote.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome", ["msedge"] = "Microsoft Edge", ["msedgewebview2"] = "Microsoft Edge", ["firefox"] = "Firefox",
        ["brave"] = "Brave", ["opera"] = "Opera", ["ms-teams"] = "Microsoft Teams", ["msteams"] = "Microsoft Teams", ["teams"] = "Microsoft Teams",
        ["onedrive"] = "OneDrive", ["outlook"] = "Outlook", ["olk"] = "Outlook", ["winword"] = "Word", ["excel"] = "Excel",
        ["zoom"] = "Zoom", ["spotify"] = "Spotify", ["SpotifyAB.SpotifyMusic"] = "Spotify", ["steam"] = "Steam", ["steamwebhelper"] = "Steam",
        ["discord"] = "Discord", ["whatsapp"] = "WhatsApp", ["5319275A.WhatsAppDesktop"] = "WhatsApp",
        ["svchost"] = "Windows", ["System"] = "Windows", ["explorer"] = "Windows", ["MoUsoCoreWorker"] = "Actualizaciones de Windows",
    };

    internal static string Friendly(string program)
    {
        var name = program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? program[..^4] : program;
        if (Names.TryGetValue(name, out var known)) return known;
        if (name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)) name = name[10..];
        return name.Length == 0 ? "Otros" : char.ToUpper(name[0]) + name[1..];
    }

    void OnCopy(object sender, RoutedEventArgs e) => _window.CopyReport((Button)sender);
}
