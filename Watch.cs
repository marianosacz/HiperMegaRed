using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HiperMegaRed;

// Diagnóstico puro: mira las pasadas, no el reloj ni la red.
static class Judge
{
    public const string BelowPlan = "Te llega menos de lo que pagás", SlowWifi = "El Wi-Fi no da para todo tu plan", Trouble = "Internet anda con problemas", WeakWifi = "El Wi-Fi anda flojo", WeakCable = "El cable al módem anda flojo";
    const int Enough = 20;     // pasadas para hablar de pérdida
    static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    const double Spike = 30;   // ms: con más que esto, un módem que está a dos metros contestó tarde
    public const double Late = 150;   // ms: así de tarde ya se nota en todo

    static readonly Diagnosis Looking = new(Health.Unknown, Spot.None, "Mirando tu conexión…", "En unos segundos te digo cómo está.", Advice.None);
    // Recién empieza y ya se pierde algo: no alcanza para decir dónde, pero "anda bien" no es.
    public static readonly Diagnosis Unsure = Looking with { Detail = "Se están perdiendo datos. En un par de minutos te digo dónde está el problema." };

    // minLoss: el vigía lo baja a la mitad mientras el cartel de pérdida está puesto, para que no parpadee.
    public static Diagnosis Diagnose(IReadOnlyList<Tick> recent, SpeedResult? last, Settings s, bool callMode, double minLoss = 3, bool cable = false)
    {
        if (recent.Count == 0) return Looking;
        var ticks = SinceSleep(recent);
        var now = ticks[^1];

        if (!now.Link)
            return new(Health.Down, Spot.Pc, "No estás conectado a ninguna red", "Esta compu no tiene Wi-Fi ni cable. Conectate a tu red para seguir.", Advice.None);

        var cut = new CutDetector();
        foreach (var t in ticks) cut.Feed(t);
        if (cut.Open != null)
            return ticks.TakeLast(3).Any(t => t.Modem >= 0)
                ? new(Health.Down, Spot.Isp, "Se cortó internet", $"Tu módem responde, pero no hay salida a internet. La falla está en el módem o en {s.Provider}, no en esta compu.", Advice.RestartModem)
                // Un módem que tampoco contestaba con internet andando no dice nada de dónde está la falla.
                : !ticks.Any(t => t.Modem >= 0) && ticks.Any(CutDetector.Online)
                ? new(Health.Down, Spot.Isp, "Se cortó internet", $"No hay salida a internet. Fijate que el módem esté enchufado y con las luces prendidas. Si está bien, la falla es de {s.Provider}.", Advice.RestartModem)
                : new(Health.Down, Spot.Modem, "No llego al módem", "Esta compu está conectada, pero el módem no contesta. Fijate que esté enchufado y con las luces prendidas.", Advice.None);

        if (ticks.Length < 5 || !ticks.Any(CutDetector.Online)) return Looking;

        var dns = ticks.Where(t => t.Dns != null && CutDetector.Online(t)).TakeLast(2).ToArray();
        if (dns.Length == 2 && dns.All(t => t.Dns == false))
            return new(Health.Slow, Spot.Dns, "Las páginas no abren bien", "Internet anda, pero falla el servicio que busca la dirección de cada página (DNS)." + (cable ? "" : " No es tu Wi-Fi."), Advice.OpenTweaks);

        // MS: 2026-12-22: con la línea llena se pierden datos sin que haya ninguna falla. Esas pasadas se miran aparte.
        var line = Line(last, s);
        var busy = new bool[ticks.Length];
        var home = ticks.LastOrDefault(t => t.Home != null).Home ?? default;
        for (var i = ticks.Length - 1; i >= 0; i--)
        {
            home = ticks[i].Home ?? home;   // cada muestra promedia desde la anterior
            busy[i] = Full(home, line) || Full(ticks[i].Pc, line, true);
        }

        var useful = Useful(ticks);
        var window = useful.Where(i => now.At - ticks[i].At <= Window).ToArray();
        var calm = window.Where(i => !busy[i]).Select(i => ticks[i]).ToArray();
        var nets = NetProbes(ticks);
        var modemTalks = ticks.Any(t => t.Modem >= 0);

        // Repartida en 5 pasadas como mínimo y en más de un destino (si hay más de uno): una mala racha o un servidor flojo no alcanzan.
        bool Losing(IReadOnlyList<Tick> set) =>
            Loss(set, nets) >= minLoss && set.Count(t => nets.Any(p => p(t) < 0)) >= 5 * minLoss / 3
            && nets.Count(p => Loss(set, p) >= minLoss * 2 / 3) >= Math.Min(2, nets.Length);

        var weak = cable ? WeakCable : WeakWifi;
        var closer = cable ? "Revisá que el cable esté bien enchufado en las dos puntas." : "Probá acercarte al módem.";
        var restarted = now.At - s.LastRestart is { } ago && ago >= TimeSpan.Zero && ago < TimeSpan.FromHours(24);
        var ms = Quantile(calm.Select(Ms), .5);
        if (calm.Length >= Enough)
        {
            // MS: 2026-12-22: ¿los datos se pierden en el Wi-Fi o después del módem? Si es el Wi-Fi, el módem pierde lo mismo
            // que internet; si no, casi nada (0,5 %). Blame dice cuál de las dos cosas explica mejor lo que se vio:
            // positivo = Wi-Fi. En 5 minutos el módem recibe 60 pings, pocos para decidirlo: mandan los 15 minutos
            // que guarda el vigía, y los últimos 5 solo si recién empieza.
            double Blame(Tick[] set)
            {
                var net = Math.Max(1, Loss(set, nets));
                return set.Count(t => t.Modem < 0) * Math.Log(net / .5) - set.Length * (net - .5) / 100;
            }
            var all = useful.Where(i => !busy[i]).Select(i => ticks[i]).ToArray();
            var wifi = modemTalks ? Blame(all) : -9;
            var lasting = all.Length >= 100 && Loss(all, nets) >= minLoss;
            if (!lasting && Math.Abs(wifi) < 3) wifi = Blame(calm);
            // Si recién empieza y no está claro, se espera un poco antes de acusar a alguien.
            if (Losing(calm) && (lasting || Math.Abs(wifi) >= 3))
            {
                var atModem = Loss(all, ModemProbe);
                var lost = $"{Loss(calm, nets):0} %";
                if (wifi > 0)
                    return new(Health.Slow, Spot.Wifi, weak, $"Se pierde el {lost} de los datos, y ya se pierden entre esta compu y el módem. No es {s.Provider}. {closer}", Advice.None);

                var clears = !modemTalks ? $"Tu módem no contesta las pruebas, así que no puedo descartar el {(cable ? "cable" : "Wi-Fi")}."
                    : atModem < 1 ? (cable ? "No es esta compu." : "No es tu Wi-Fi ni esta compu.") : $"La mayor parte no es de tu {(cable ? "cable" : "Wi-Fi")}.";
                return new(Health.Slow, Spot.Isp, Trouble,
                    $"Se pierde el {lost} de los datos entre tu módem e internet{(restarted ? ", aunque reiniciaste el módem" : "")}. {clears}",
                    restarted ? Advice.CopyReport : Advice.RestartModem);
            }

            // MS: 2026-12-22: el módem a veces contesta tarde los pings aunque pase bien los datos. Solo es el Wi-Fi si
            // en esa misma pasada también se atrasa lo que va a internet, contra lo que tarda cuando el módem contesta enseguida.
            var usual = Quantile(calm.Where(t => t.Modem <= Spike).Select(Ms), .5) is >= 0 and var v ? v : 0;
            var many = Math.Max(4, calm.Length * .05);
            if (calm.Count(t => t.Modem > Spike && Ms(t) > usual + Spike) >= many)
                return new(Health.Slow, Spot.Wifi, weak,
                    $"El módem tarda hasta {calm.Max(t => t.Modem):0} ms en contestarle a esta compu, y no es {s.Provider}. {(callMode || cable ? closer : "Probá acercarte al módem o activar el modo llamada.")}", Advice.None);
        }

        // Medio minuto seguido de línea llena, para no saltar con cada archivo que se baja.
        var lately = Enumerable.Range(0, ticks.Length).Where(i => now.At - ticks[i].At <= TimeSpan.FromSeconds(30)).ToArray();
        if (lately.Length >= 3 && lately.Length < ticks.Length && lately.All(i => busy[i]))
        {
            var rest = Quantile(ticks.Select(Ms), .1);
            if (last?.IdleMs > 0) rest = Math.Min(rest, last.IdleMs);
            var extra = Quantile(lately.Select(i => Ms(ticks[i])), .5) - rest;
            if (extra >= 30 || Losing(window.Where(i => busy[i]).Select(i => ticks[i]).ToArray()))
            {
                // La última muestra de la casa contra lo que usó esta compu en ese mismo rato.
                var end = Array.FindLastIndex(ticks, t => t.Home != null);
                var from = end > 0 ? Array.FindLastIndex(ticks, end - 1, t => t.Home != null) + 1 : 0;
                var mine = (end < 0 ? lately.Select(i => ticks[i].Pc) : ticks[from..(end + 1)].Select(t => t.Pc)).ToArray();
                var pc = new Rates(mine.Average(r => r.Down), mine.Average(r => r.Up));
                var total = end >= 0 && Full(ticks[end].Home!.Value, line) ? Outside(ticks[end].Home!.Value, line) : Outside(pc, line, true);
                var up = FullUp(total, line);
                double used = up ? total.Up : total.Down, max = up ? line.Up : line.Down, own = up ? pc.Up : pc.Down;
                return new(Health.Slow, Spot.Home, "La línea está ocupada",
                    $"{(own >= used * .6 ? "Esta compu" : "Otro equipo de la casa")} está usando {used:0}{(used < max ? $" de los {max:0}" : "")} megas de {(up ? "subida" : "bajada")}. Es normal que todo ande más lento hasta que termine.", Advice.None);
            }
        }

        if (useful.Length < 100 && Loss(calm, nets) >= minLoss && calm.Count(t => nets.Any(p => p(t) < 0)) >= 3) return Unsure;

        // MS: 2026-12-22: sin nadie usando la línea y con el módem contestando enseguida, una demora así viene de afuera.
        if (calm.Length >= Enough && ms >= Late)
            return new(Health.Slow, Spot.Isp, Trouble, $"Internet tarda {ms:0} ms en responder, y lo normal es menos de 50.{(modemTalks ? " El módem contesta enseguida: la demora está después." : "")}",
                restarted ? Advice.CopyReport : Advice.RestartModem);

        if (last != null && now.At - last.At < TimeSpan.FromHours(24))
        {
            // Lo que la casa ya venía usando también llegó: no es algo que falte.
            static bool Short(double got, double inUse, double plan) => plan > 0 && got + inUse < plan * .7;
            var down = Short(last.Down, last.InUse.Down, s.PlanDown);
            if (down || Short(last.Up, last.InUse.Up, s.PlanUp))
            {
                var (got, plan) = down ? (last.Down, s.PlanDown) : (last.Up, s.PlanUp);
                var result = $"La última medición dio {got:0} de los {plan:0} megas de {(down ? "bajada" : "subida")} de tu plan";
                return last.WifiShort(plan)
                    ? new(Health.Slow, Spot.Wifi, SlowWifi, $"{result}, pero por este Wi-Fi no pasan más de unos {Math.Max(got, last.WifiTop):0}. Acercate al módem y medí de nuevo.", Advice.None)
                    : new(Health.Slow, Spot.Isp, BelowPlan, $"{result}. Esta compu se comunica bien con el módem.", Advice.CopyReport);
            }
        }

        var loss = Loss(calm, nets);
        return new(Health.Good, Spot.None, "Tu internet anda bien",
            double.IsNaN(ms) ? "No veo cortes ni problemas."
            // Con pérdida que todavía no alcanza para un diagnóstico, de eso no se dice nada.
            : $"Responde en {ms:0} ms{(loss >= 2 ? "" : loss > 0 ? " y casi no se pierden datos" : " y no se pierden datos")}.", Advice.None);
    }

    // Lo que da la línea: la última medición, contando lo que la casa ya usaba, o el plan si nunca se midió o si el Wi-Fi no daba para más.
    public static Rates Line(SpeedResult? last, Settings s) =>
        new(last?.Down > 0 && !last.WifiShort(s.PlanDown) ? last.Down + last.InUse.Down : s.PlanDown, last?.Up > 0 ? last.Up + last.InUse.Up : s.PlanUp);

    // pc: r es la cuenta de esta compu y no la del módem.
    public static bool Full(Rates r, Rates line, bool pc = false) => Outside(r, line, pc) is var used && (FullUp(used, line) || (line.Down > 0 && used.Down >= line.Down * .9));
    static bool FullUp(Rates used, Rates line) => line.Up > 0 && used.Up >= line.Up * .8;

    // MS: 2026-12-22: lo que se pasan los equipos de la casa entre sí suma igual en las dos cuentas del módem. Si "sube" mucho más de lo
    // que se midió, se descuenta lo que está en las dos: lo que queda salió de verdad, aunque aquella medición haya dado poco.
    // En la cuenta de esta compu va en un solo sentido y no se distingue de una subida: no se cuenta.
    public static Rates Outside(Rates r, Rates line, bool pc = false) =>
        line.Up > 0 && r.Up > line.Up * 1.5 ? new(Math.Max(0, r.Down - r.Up), pc ? 0 : Math.Max(0, r.Up - r.Down)) : r;

    // Pérdida hacia internet en los últimos 5 minutos, en %. NaN = todavía no hay datos suficientes.
    public static double NetLoss(IReadOnlyList<Tick> recent)
    {
        var ticks = SinceSleep(recent);
        var window = Useful(ticks).Where(i => ticks[^1].At - ticks[i].At <= Window).Select(i => ticks[i]).ToArray();
        return window.Length < Enough ? double.NaN : Loss(window, NetProbes(ticks));
    }

    // Demora de ahora hacia internet, en ms; NaN = no se sabe.
    public static double NetDelay(IReadOnlyList<Tick> recent) => Quantile(SinceSleep(recent).Where(t => recent[^1].At - t.At <= Window).Select(Ms), .5);

    static double Ms(Tick t) => t.NetA >= 0 ? t.NetA : t.NetB;

    // MS: 2026-12-22: un destino que falla 5 pasadas seguidas mientras otro contesta está caído él, no la línea: ese rato no mide nada.
    // Pasa: el 14/7/2025 Cloudflare dejó 1.1.1.1 sin contestar durante una hora.
    public static Tick[] SkipDead(IEnumerable<Tick> recent)
    {
        var ticks = recent.ToArray();
        void Skip(Func<Tick, double> probe, Func<Tick, Tick> without)
        {
            var run = new List<int>();
            for (var i = 0; i < ticks.Length; i++)
            {
                if (!CutDetector.Online(ticks[i])) continue;
                if (probe(ticks[i]) >= 0) run.Clear(); else run.Add(i);
                if (run.Count < 5) continue;
                foreach (var j in run) ticks[j] = without(ticks[j]);
                run.RemoveAt(0);
            }
        }
        Skip(t => t.NetA, t => t with { NetA = double.NaN });
        Skip(t => t.NetB, t => t with { NetB = double.NaN });
        Skip(t => t.Tcp, t => t with { Tcp = double.NaN });
        return ticks;
    }

    // Lo de antes de una suspensión no cuenta.
    static Tick[] SinceSleep(IReadOnlyList<Tick> recent)
    {
        var first = recent.Count;
        while (first > 0 && (first == recent.Count || !CutDetector.Slept(recent[first - 1], recent[first]))) first--;
        return recent.Skip(first).ToArray();
    }

    // MS: 2026-12-22: varias pasadas seguidas sin nada son un corte corto y valen una sola; si no, 8 segundos
    // caídos dejarían cinco minutos de "anda con problemas".
    static int[] Useful(Tick[] ticks) =>
        Enumerable.Range(0, ticks.Length).Where(i => i == 0 || CutDetector.Online(ticks[i]) || CutDetector.Online(ticks[i - 1])).ToArray();

    public static Minute Summary(DateTime minute, IReadOnlyList<Tick> recent)
    {
        var ticks = recent.Where(t => t.Link && t.At >= minute && t.At < minute.AddMinutes(1)).ToArray();   // sin red no se midió nada
        var useful = Useful(ticks).Select(i => ticks[i]).ToArray();
        var pings = ticks.SelectMany(t => new[] { t.NetA, t.NetB }).ToArray();
        var home = ticks.Where(t => t.Home != null).Select(t => t.Home!.Value).ToArray();
        return new(minute, ticks.Length,
            recent.Any(t => t.Modem >= 0) ? Loss(useful, ModemProbe) : double.NaN,
            recent.Any(t => t.Isp >= 0) ? Loss(useful, t => t.Isp) : double.NaN,
            Loss(useful, NetProbes(recent)),
            Quantile(ticks.Select(t => t.Modem), .5), Quantile(pings, .5), Quantile(pings, .95),
            Mean(ticks.Select(t => t.Pc.Down)), Mean(ticks.Select(t => t.Pc.Up)), Mean(home.Select(r => r.Down)), Mean(home.Select(r => r.Up)));
    }

    static readonly Func<Tick, double> ModemProbe = t => t.Modem;

    // Los tres destinos de internet; -1 = perdido.
    public static Func<Tick, double>[] NetProbes(IReadOnlyList<Tick> ticks)
    {
        // MS: 2026-12-22: 250 ms de más al conectar es un pedido que se perdió y se mandó de nuevo.
        var retry = Quantile(ticks.Select(t => t.Tcp), .5) + 250;
        Func<Tick, double>[] all = [t => t.NetA, t => t.NetB, t => t.Tcp > retry ? -1 : t.Tcp];
        // Hay redes que bloquean el ping: un destino que nunca contestó mientras otros sí no mide pérdida.
        var talk = all.Where(p => ticks.Any(t => p(t) >= 0)).ToArray();
        return talk.Length == 0 ? all : talk;
    }

    // En %; NaN = no se midió.
    static double Loss(IReadOnlyList<Tick> ticks, params Func<Tick, double>[] probes)
    {
        int lost = 0, total = 0;
        foreach (var t in ticks)
            foreach (var p in probes)
                if (p(t) is var ms && !double.IsNaN(ms)) { total++; if (ms < 0) lost++; }
        return total == 0 ? double.NaN : 100.0 * lost / total;
    }

    static double Mean(IEnumerable<double> values) => values.DefaultIfEmpty(double.NaN).Average();

    // Solo de lo que respondió.
    public static double Quantile(IEnumerable<double> values, double q)
    {
        var v = values.Where(x => x >= 0).Order().ToArray();
        return v.Length == 0 ? double.NaN : v[(int)Math.Round((v.Length - 1) * q)];
    }
}

sealed class CutDetector
{
    int _noLink, _noModem, _noNet;   // pasadas del corte: sin red, sin módem, con módem y sin internet
    Tick _prev;
    DateTime? _start, _good, _back;
    DateTime _grace;

    public Outage? Open { get; private set; }

    public static bool Online(Tick t) => t.Link && (t.NetA >= 0 || t.NetB >= 0 || t.Tcp >= 0);
    public static bool Slept(Tick a, Tick b) => (b.At - a.At).Duration() > TimeSpan.FromSeconds(30);

    public Outage? Feed(Tick t, bool newNetwork = false)
    {
        Outage? done = null;
        if (newNetwork || Slept(_prev, t))
        {
            // Un corte ya confirmado se guarda hasta donde se vio; el rato dormido o en otra red no se cuenta.
            done = Open == null ? null : Open with { End = _good ?? _prev.At, AtLeast = _good == null };
            Reset();
            _grace = t.At.AddSeconds(30);
        }
        _prev = t;
        if (Online(t))
        {
            _grace = default;
            if (Open == null) Reset();
            else if (_good == null) _good = t.At;
            else
            {
                done = Open with { End = _good.Value };
                Reset();
            }
            return done;
        }
        // MS: 2026-12-22: al prender o despertar, el Wi-Fi tarda en engancharse: eso no es un corte.
        if (!t.Link && t.At < _grace) return done;
        _good = null;
        _start ??= t.At;
        // MS: 2026-12-22: un corte de luz, el enchufe o un módem que se reinicia solo empiezan sin módem. Cuando vuelve tarda unos
        // minutos en conectarse, y ese rato con módem y sin internet todavía no es del proveedor.
        if (!t.Link) _noLink++;
        else if (t.Modem < 0 || (_noNet == 0 && _noLink + _noModem >= 3 && t.At - (_back ??= t.At) < TimeSpan.FromMinutes(5))) _noModem++;
        else _noNet++;
        // MS: 2026-12-22: además de 3 pasadas se piden 10 s: con una pasada cada 2 s, un parpadeo de 8 s ya sumaba 4.
        if (_noLink + _noModem + _noNet < 3 || t.At - _start < TimeSpan.FromSeconds(10)) return done;
        // Manda lo que duró más. Es de esta compu solo si, al volver la red, ya había internet.
        var spot = _noNet > _noLink + _noModem ? Spot.Isp : _noModem + _noNet >= 3 ? Spot.Modem : Spot.Pc;
        Open = new Outage(_start.Value, t.At, spot, false);
        return done;
    }

    void Reset()
    {
        Open = null;
        _start = _good = _back = null;
        _noLink = _noModem = _noNet = 0;
    }
}

// Settings y el modo llamada se leen en cada pasada: alcanza con pasarle el mismo objeto que edita la interfaz.
sealed class Watch(Settings settings) : IDisposable
{
    static readonly IPAddress A = IPAddress.Parse("1.1.1.1"), B = IPAddress.Parse("8.8.8.8"), C = IPAddress.Parse("9.9.9.9");   // de tres empresas
    static readonly Settings Neutral = new() { Provider = "el proveedor" };
    static readonly Diagnosis Restarting = new(Health.Unknown, Spot.Modem, "El módem se está reiniciando", "Es normal estar unos minutos sin internet. Vuelve solo.", Advice.None);

    public event Action<Tick>? Ticked;
    public event Action<Diagnosis>? Changed;
    public event Action<Outage, bool>? Cut;

    public Diagnosis Now { get; private set; } = Judge.Diagnose([], null, settings, false);
    public IReadOnlyList<Tick> Recent { get; private set; } = [];
    public Link? Link { get; private set; }
    public IPAddress? IspHop { get; private set; }
    public bool NotHome { get; private set; }   // en otra red: se mira igual, pero no se guarda

    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _wake = new(0);
    Task? _loop;

    volatile bool _fast;
    public bool Fast
    {
        get => _fast;
        set { if (_fast != value) { _fast = value; _wake.Release(); } }
    }

    volatile bool _restarting;
    public bool ModemRestarting { get => _restarting; set => _restarting = value; }

    public void Start() => _loop ??= Task.Run(Loop);

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(800); } catch (AggregateException) { }
    }

    async Task Loop()
    {
        try
        {
            while (true)
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    var (tick, newNetwork, notHome) = await Pass().WaitAsync(_stop.Token);
                    Process(tick, newNetwork, notHome);
                }
                catch (Exception e) when (!_stop.IsCancellationRequested) { Errors.Log(e); }
                var pause = TimeSpan.FromSeconds(Fast || Recent.Count == 0 || !CutDetector.Online(Recent[^1]) ? 2 : 5) - clock.Elapsed;
                if (pause > TimeSpan.Zero) await _wake.WaitAsync(pause, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        // Si se cierra en medio de un corte, queda guardado hasta acá.
        if (!NotHome && _cuts.Open is { } open) Errors.Safe(() => History.Add(open with { Ours = IsOurs(open), AtLeast = true }));
    }

    // ---- Qué hacer con cada pasada. Sin reloj ni red: las pruebas simulan días enteros por acá. ----

    readonly CutDetector _cuts = new();
    DateTime _minute, _seen, _said;
    DateTime? _restartFrom, _restartTo;
    SpeedResult? _last;
    DateTime _speedsStamp;
    (DateTime, bool, Spot) _shown;   // corte en curso que ya se avisó, si era del reinicio y dónde estaba la falla

    internal void Process(Tick t, bool newNetwork = false, bool notHome = false)
    {
        var save = !NotHome;   // lo que se cierra en esta pasada es de la red anterior
        NotHome = notHome;
        var minute = new DateTime(t.At.Year, t.At.Month, t.At.Day, t.At.Hour, t.At.Minute, 0, t.At.Kind);
        if (minute != _minute)
        {
            if (save && Recent.Any(x => x.At >= _minute && x.At < _minute.AddMinutes(1))) Errors.Safe(() => History.Add(Judge.Summary(_minute, Recent)));
            if (minute.Date != _minute.Date) Errors.Safe(History.Prune);
            _minute = minute;
        }

        if (_restarting && (_restartFrom == null || _restartTo != null)) (_restartFrom, _restartTo) = (t.At, null);
        // Red nueva o módem recién reiniciado: lo anterior ya no dice nada de esta conexión.
        var forget = newNetwork;
        if (!_restarting && _restartFrom != null && _restartTo == null) { _restartTo = t.At; forget = true; }
        Recent = Judge.SkipDead([.. Recent.Where(x => !forget && (t.At - x.At).Duration() < TimeSpan.FromMinutes(15)), t]);

        var done = _cuts.Feed(t, newNetwork);
        if (done != null)
        {
            done = done with { Ours = IsOurs(done) };
            if (save) Errors.Safe(() => History.Add(done));
        }

        Errors.Safe(LoadLastSpeed);
        var d = Judge.Diagnose(Recent, NotHome ? null : _last, NotHome ? Neutral : settings, Net.CallMode, Now.Title is Judge.Trouble or Judge.WeakWifi or Judge.WeakCable ? 1.5 : 3, Link is { Wifi: false });
        if (_restarting && d.Health == Health.Down) d = Restarting;
        // Ni ese módem ni ese proveedor son los suyos: no hay nada que reiniciar ni que reclamar.
        if (NotHome && t.Link) d = d with { Advice = d.Advice == Advice.OpenTweaks ? d.Advice : Advice.None, Detail = d.Detail + " Esta no es la red de tu casa: no guardo lo que pase acá." };
        d = Settle(d, t.At);
        var changed = d != Now;
        Now = d;

        Errors.Safe(() => Ticked?.Invoke(t));
        if (changed) Errors.Safe(() => Changed?.Invoke(d));
        if (done != null) Errors.Safe(() => Cut?.Invoke(done, true));
        if (_cuts.Open is { } open && open with { Ours = IsOurs(open) } is var cut && (cut.Start, cut.Ours, cut.Spot) != _shown)
        {
            _shown = (cut.Start, cut.Ours, cut.Spot);
            Errors.Safe(() => Cut?.Invoke(cut, false));
        }
    }

    // Un corte que ya estaba cuando se pidió el reinicio no es nuestro, y uno que sigue después de terminado, tampoco.
    bool IsOurs(Outage o) => o.Start >= _restartFrom && (_restartTo == null || o.End <= _restartTo.Value.AddMinutes(1));

    // MS: 2026-12-22: un problema se muestra enseguida, pero se va recién cuando hace un rato que no aparece. Así el
    // cartel no parpadea con una pérdida que anda justo por el límite.
    Diagnosis Settle(Diagnosis d, DateTime at)
    {
        // El aviso de que recién empieza y ya se pierden datos; en otra red lleva una frase más.
        static bool Doubt(Diagnosis x) => x.Detail.StartsWith(Judge.Unsure.Detail);
        static bool ByPlan(Diagnosis x) => x.Title is Judge.BelowPlan or Judge.SlowWifi;
        var hold = d.Health == Health.Down || (d.Health == Health.Unknown && !Doubt(d)) || ByPlan(Now) ? 0
            : Now.Health == Health.Slow ? (Now.Spot is Spot.Home or Spot.Dns ? 30 : 120)
            : Doubt(Now) && (d.Health == Health.Good || ByPlan(d)) ? 120 : 0;
        if (d.Title != Now.Title && (at - _seen).Duration() < TimeSpan.FromSeconds(hold)) return Now;
        _seen = at;
        // El mismo cartel actualiza su número dos veces por minuto, no en cada pasada: si no, baila entre 4 y 5 %.
        if ((d.Title, d.Spot, d.Advice) == (Now.Title, Now.Spot, Now.Advice) && (at - _said).Duration() < TimeSpan.FromSeconds(30)) return Now;
        _said = at;
        return d;
    }

    void LoadLastSpeed()
    {
        var stamp = File.GetLastWriteTimeUtc(DataFolder.File(History.SpeedsFile));
        if (stamp == _speedsStamp) return;
        _last = History.Speeds(DateTime.MinValue).LastOrDefault();
        _speedsStamp = stamp;
    }

    // ---- Una pasada por la red. ----

    Link? _lastLink;
    string _mac = "";   // del módem de esta red; "" = no se sabe
    bool _askMac = true;
    DateTime _passAt, _hopNext, _dnsNext, _homeNext;
    (long Down, long Up, long Clock)? _pcBase;
    (uint Down, uint Up, long Clock)? _homeBase;
    Rates _pc;

    async Task<(Tick, bool NewNetwork, bool NotHome)> Pass()
    {
        var at = DateTime.Now;
        var link = Net.Current();
        Link = link;
        var slept = (at - _passAt).Duration() > TimeSpan.FromSeconds(30);
        _passAt = at;
        if (link == null)
        {
            _pcBase = null;
            _homeBase = null;
            _askMac = true;
            return (new Tick(at, false, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, null, default, null), false, NotHome);
        }
        var changed = _lastLink != null && (_lastLink.Id != link.Id || !_lastLink.Gateway.Equals(link.Gateway));
        _lastLink = link;
        if (changed) IspHop = null;
        if (changed || slept)
        {
            _pcBase = null;
            _homeBase = null;
            _hopNext = _dnsNext = _homeNext = default;
            _askMac = true;
        }

        var hop = IspHop;
        var modem = Ping(link.Gateway);
        var isp = hop == null ? Task.FromResult(double.NaN) : Ping(hop);
        var a = Ping(A);
        var b = Ping(B);
        var tcp = Try(() => Net.Tcp(C, 443, 1500), -1.0);
        var askDns = at >= _dnsNext;
        var dns = askDns ? Try(() => DnsWorks(link), null) : Task.FromResult<bool?>(null);
        // MS: 2026-12-22: con la clave guardada se sabe cuál es el módem de la casa. Mientras Windows no conozca la dirección del
        // de acá, vale como si fuera ese.
        // Límite conocido: sin la clave no se sabe cuál es la casa y se anota todo; si molesta, preguntarlo en cada red nueva.
        var mine = settings.ModemMac;
        var mac = mine == "" || !_askMac ? Task.FromResult("") : Try(() => Task.Run(() => Net.Mac(link.Gateway)), "");
        await Task.WhenAll(modem, isp, a, b, tcp, dns, mac);
        if (await mac is { Length: > 0 } found)
        {
            // Casi todos los módems usan la misma dirección IP: otra casa puede parecer la misma red.
            changed |= _mac != "" && _mac != found;
            (_mac, _askMac) = (found, false);
        }
        else if (changed) _mac = "";
        var notHome = mine != "" && _mac != "" && _mac != mine;
        var pc = PcRates(link);
        var tick = new Tick(at, true, await modem, await isp, await a, await b, await tcp, null, pc, null);

        if (!CutDetector.Online(tick))
        {
            _homeBase = null;   // si el módem se reinició, los contadores arrancan de cero
            return (tick, changed, notHome);
        }
        // Si falló, se vuelve a probar en la pasada siguiente.
        if (askDns && await dns != false) _dnsNext = at.AddSeconds(30);
        // El primer salto cambia si el proveedor cambia el camino: se busca de nuevo cuando no contesta.
        if ((hop == null || Recent.TakeLast(5).All(t => t.Isp < 0)) && at >= _hopNext)
        {
            _hopNext = at.AddMinutes(2);
            _ = FindHop(link);
        }
        // Ante una pérdida o una demora se mira ya mismo si es la casa la que está usando la línea.
        var odd = tick.NetA < 0 || tick.NetB < 0 || tick.Tcp < 0 || tick.Tcp > 200 || Math.Max(tick.NetA, tick.NetB) > 40;
        var home = at >= _homeNext || (_homeBase != null && (Fast || odd)) ? await HomeRates(link, at) : null;
        return (tick with { Dns = await dns, Home = home }, changed, notHome);
    }

    static Task<double> Ping(IPAddress ip) => Try(() => Net.Ping(ip, 1500), -1.0);

    static async Task<T> Try<T>(Func<Task<T>> probe, T failed)
    {
        try { return await probe().WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (Exception) { return failed; }
    }

    async Task FindHop(Link link)
    {
        var hop = await Try(Net.IspHop, null);
        if (hop != null && _lastLink?.Gateway.Equals(link.Gateway) == true) IspHop = hop;
    }

    // MS: 2026-12-22: se prueba el segundo servidor (o el mismo otra vez) antes de decir que falló, como hace Windows.
    // Con un solo intento, una línea con 8 % de pérdida acusaría al DNS.
    static async Task<bool?> DnsWorks(Link link)
    {
        var servers = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == link.Id)?.GetIPProperties().DnsAddresses
            .Where(x => x.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (servers is not { Length: > 0 }) return null;
        return await Net.Dns(servers[0], "www.google.com", 1500) >= 0 || await Net.Dns(servers[^1], "www.google.com", 1500) >= 0;
    }

    Rates PcRates(Link link)
    {
        var (down, up) = Net.Bytes(link);
        var clock = Stopwatch.GetTimestamp();
        if (down < 0) { _pcBase = null; return default; }
        if (_pcBase is { } p)
        {
            var seconds = Stopwatch.GetElapsedTime(p.Clock, clock).TotalSeconds;
            if (seconds < 1) return _pc;   // Fast recién cambió: en tan poco tiempo la cuenta es ruido
            _pc = new(Math.Max(0, down - p.Down) * 8 / 1e6 / seconds, Math.Max(0, up - p.Up) * 8 / 1e6 / seconds);
        }
        else _pc = default;
        _pcBase = (down, up, clock);
        return _pc;
    }

    async Task<Rates?> HomeRates(Link link, DateTime at)
    {
        if (_homeBase is { } old && Stopwatch.GetElapsedTime(old.Clock).TotalSeconds < 1) return null;
        var bytes = await Try(() => Net.HomeBytes(link.Gateway), null);
        var clock = Stopwatch.GetTimestamp();
        _homeNext = at.AddSeconds(60);
        if (bytes is not { } n) { _homeBase = null; return null; }   // sin UPnP no se insiste en cada pasada
        var before = _homeBase;
        _homeBase = (n.Down, n.Up, clock);
        if (before is not { } b) { _homeNext = default; return null; }   // hacen falta dos lecturas
        var seconds = Stopwatch.GetElapsedTime(b.Clock, clock).TotalSeconds;
        return new Rates(unchecked(n.Down - b.Down) * 8.0 / 1e6 / seconds, unchecked(n.Up - b.Up) * 8.0 / 1e6 / seconds);
    }
}
