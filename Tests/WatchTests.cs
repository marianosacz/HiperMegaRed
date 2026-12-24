using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace HiperMegaRed;

static partial class SelfTest
{
    static readonly DateTime Dawn = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Local);

    // Un vigía alimentado con pasadas inventadas, al mismo ritmo que el real. Anota todo lo que avisa.
    sealed class WatchSim(Settings s, int seed = 1)
    {
        public readonly Random Dice = new(seed);
        public readonly Watch Watch = new(s);
        public readonly List<(DateTime At, Diagnosis D)> Shown = [];
        public readonly List<Outage> Ended = [];
        public Outage? Open;   // como lo tiene la interfaz
        public int Opened, Passes;
        public DateTime At = Dawn;
        public bool Fast;

        public WatchSim Init()
        {
            Watch.Changed += d => Shown.Add((At, d));
            Watch.Cut += (o, over) =>
            {
                if (over) Ended.Add(o);
                else if (Open?.Start != o.Start) Opened++;
                Open = over ? null : o;
            };
            return this;
        }

        // Cambios de cartel, sin contar los que solo actualizan el número.
        public List<(DateTime At, string Title)> Titles()
        {
            var list = new List<(DateTime, string)>();
            foreach (var (at, d) in Shown) if (list.Count == 0 || list[^1].Item2 != d.Title) list.Add((at, d.Title));
            return list;
        }

        double Ping(double ms, double loss) => Dice.NextDouble() * 100 < loss ? -1 : ms + Dice.NextDouble() * 4;

        public Tick Line(double modem = 0.1, double isp = 0.3, double net = 0.3, double ms = 9, Rates pc = default, Rates? home = null) =>
            new(At, true, Ping(2, modem), Ping(ms, isp), Ping(ms, net), Ping(ms, net), Ping(ms, net) is >= 0 and var t ? t : ms + 320, Passes % 6 == 0 ? true : null, pc,
                home is { } h && Passes % 12 == 0 ? h : null);

        public Tick Dead(bool link = true, bool modem = true) => link
            ? new(At, true, modem ? Ping(2, 0) : -1, -1, -1, -1, -1, null, default, null)
            : new(At, false, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, null, default, null);

        public WatchSim Run(TimeSpan time, Func<Tick> next, bool newNetwork = false, bool notHome = false)
        {
            for (var end = At + time; At < end;)
            {
                var t = next();
                Watch.Process(t, newNetwork, notHome);
                newNetwork = false;
                Passes++;
                At += TimeSpan.FromSeconds(Fast || !CutDetector.Online(t) ? 2 : 5);
            }
            return this;
        }
    }

    static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);
    static WatchSim NewSim(Settings? s = null, int seed = 1) => new WatchSim(s ?? new Settings(), seed).Init();
    static SpeedResult Speed(DateTime at, double down = 180, double up = 17) => new(at, down, up, 12, 30, 60, 2, 0, 90, true);
    static readonly Tick Fine_ = new(Dawn, true, 2, 9, 9, 9, 10, null, default, null);
    static Tick[] Ticks(Func<int, Tick> f, int count = 40) => [.. Enumerable.Range(0, count).Select(i => f(i) with { At = Dawn.AddSeconds(5 * i) })];

    static void T_Watch_HealthyLine()
    {
        var sim = NewSim();
        sim.Run(TimeSpan.FromHours(6), () => sim.Line());
        Equal("Mirando tu conexión…|Tu internet anda bien", string.Join("|", sim.Titles().Select(x => x.Title).Prepend("Mirando tu conexión…").Distinct()), "carteles");
        Check(sim.Titles().Count == 1, "el cartel cambió solo");
        Equal(0, sim.Opened, "cortes");
        Equal(359, History.Minutes(DateTime.MinValue).Count, "minutos guardados");
    }

    static void T_Watch_LineLosesOutside()
    {
        var s = new Settings { Provider = "Fibra Sur" };
        var sim = NewSim(s);
        sim.Run(Min(60), () => sim.Line(modem: 0, isp: 5, net: 10));
        var titles = sim.Titles().Select(x => x.Title).ToArray();
        Check(titles[^1] == Judge.Trouble && titles.Count(t => t == Judge.Trouble) == 1 && !titles[1..].Contains("Tu internet anda bien"), string.Join(", ", titles));
        Check(sim.Titles()[^1].At - Dawn < Min(5), "tardó más de 5 minutos");
        Check(Regex.IsMatch(sim.Watch.Now.Detail, @"^Se pierde el \d+ % de los datos entre tu módem e internet\. No es tu Wi-Fi ni esta compu\.$"), sim.Watch.Now.Detail);
        Equal(Advice.RestartModem, sim.Watch.Now.Advice, "consejo");
        s.LastRestart = sim.At - TimeSpan.FromHours(3);
        sim.Run(Min(1), () => sim.Line(modem: 0, isp: 5, net: 10));
        Equal(Advice.CopyReport, sim.Watch.Now.Advice, "consejo con reinicio reciente");
    }

    static void T_Watch_WeakWifi()
    {
        var sim = NewSim(seed: 3);
        sim.Run(Min(10), () => sim.Line());
        // Lo que se pierde en el aire se pierde para todos los destinos.
        sim.Run(Min(30), () => sim.Line(5, 5, 5));
        Equal(Spot.Wifi, sim.Watch.Now.Spot, "lugar");
        Check(!sim.Watch.Now.Detail.Contains("reinici"), "manda a reiniciar por el Wi-Fi");
    }

    static void T_Watch_BlinkSleepAndCut()
    {
        foreach (var fast in new[] { false, true })
        {
            var sim = NewSim();
            sim.Fast = fast;
            sim.Run(Min(10), () => sim.Line());
            sim.Run(TimeSpan.FromSeconds(8), () => sim.Dead());
            sim.Run(Min(10), () => sim.Line());
            sim.At += TimeSpan.FromHours(2);
            sim.Run(TimeSpan.FromSeconds(16), () => sim.Dead(link: false));
            sim.Run(Min(10), () => sim.Line());
            Equal(0, sim.Opened, "un parpadeo o una siesta contó como corte");
            Check(sim.Shown.All(x => x.D.Health != Health.Slow), "un parpadeo dejó el cartel en problemas");

            var from = sim.At;
            sim.Run(Min(3), () => sim.Dead());
            Equal("Se cortó internet", sim.Watch.Now.Title, "cartel del corte");
            sim.Run(Min(10), () => sim.Line());
            Equal(1, sim.Opened, "avisos de corte");
            var cut = sim.Ended.Single();
            Equal((from, Spot.Isp, false), (cut.Start, cut.Spot, cut.Ours), "corte");
            Check(Math.Abs((cut.End - cut.Start - Min(3)).TotalSeconds) <= 5, $"duró {cut.End - cut.Start}");
            Equal("Tu internet anda bien", sim.Watch.Now.Title, "después del corte");
            Equal(cut, History.Outages(DateTime.MinValue)[^1], "corte guardado");
        }
    }

    static void T_Watch_SleepInsideCutKeepsIt()
    {
        var sim = NewSim();
        sim.Run(Min(2), () => sim.Line());
        var from = sim.At;
        sim.Run(Min(5), () => sim.Dead());
        sim.At += TimeSpan.FromHours(2);
        sim.Run(Min(2), () => sim.Line());
        Check(sim.Ended.Single() is var cut && cut.Start == from && cut.End - from < Min(5.1), "contó el rato dormido");
    }

    static void T_Watch_OwnRestart()
    {
        var sim = NewSim();
        sim.Run(Min(10), () => sim.Line(0, 5, 8));
        sim.Watch.ModemRestarting = true;
        sim.Run(TimeSpan.FromSeconds(10), () => sim.Line(0, 5, 8));
        sim.Run(TimeSpan.FromSeconds(100), () => sim.Dead(link: false));
        Equal("El módem se está reiniciando", sim.Watch.Now.Title, "cartel");
        sim.Run(TimeSpan.FromSeconds(80), () => sim.Dead());
        sim.Run(TimeSpan.FromSeconds(10), () => sim.Line());
        sim.Watch.ModemRestarting = false;
        sim.Run(Min(15), () => sim.Line());
        Check(sim.Ended.Single() is { Ours: true, Spot: Spot.Modem }, "el corte propio no quedó marcado");
        Check(!sim.Shown.Any(x => x.D.Health == Health.Down), "mostró una falla durante el reinicio");
        Equal("Tu internet anda bien", sim.Watch.Now.Title, "después");

        // Un corte que ya estaba cuando se pidió el reinicio sigue siendo del proveedor.
        sim.Run(Min(5), () => sim.Dead());
        sim.Watch.ModemRestarting = true;
        sim.Run(Min(3), () => sim.Dead(link: false));
        sim.Run(Min(1), () => sim.Line());
        Check(!sim.Ended[^1].Ours, "tapó un corte del proveedor");

        // El reinicio terminó sin internet y siguió cortada toda la tarde: eso ya no lo hizo la persona.
        sim.Run(Min(30), () => sim.Line());
        sim.Watch.ModemRestarting = true;
        sim.Run(Min(1), () => sim.Dead(link: false));
        sim.Run(Min(9), () => sim.Dead());
        sim.Watch.ModemRestarting = false;
        sim.Run(Min(300), () => sim.Dead());
        Equal(Health.Down, sim.Watch.Now.Health, "sigue cortada");
        sim.Run(Min(1), () => sim.Line());
        Check(sim.Ended[^1] is { Ours: false, Spot: Spot.Isp }, "cinco horas sin internet quedaron como reinicio: " + sim.Ended[^1]);
    }

    // De quién fue cada corte, que es lo que se le va a reclamar al proveedor.
    static void T_Watch_WhoseCut()
    {
        Outage Cut(params (double Minutes, bool Link, bool Modem)[] steps)
        {
            var sim = NewSim();
            sim.Run(Min(10), () => sim.Line());
            foreach (var (minutes, link, modem) in steps) sim.Run(Min(minutes), () => sim.Dead(link, modem));
            var open = sim.Open!.Spot;
            sim.Run(Min(2), () => sim.Line());
            Equal(sim.Ended.Single().Spot, open, "mientras dura, la interfaz lo muestra en otro lugar que el que se guarda");
            return sim.Ended.Single();
        }
        Equal(Spot.Isp, Cut((30, true, true)).Spot, "corte del proveedor");
        Equal(Spot.Isp, Cut((30, true, true), (1, false, false), (3, true, true)).Spot, "del proveedor, y la persona reinició el módem para probar");
        Equal(Spot.Isp, Cut((2, false, false), (60, true, true)).Spot, "el módem volvió y el proveedor no");
        Equal(Spot.Modem, Cut((120, false, false), (1.5, true, true)).Spot, "corte de luz, por Wi-Fi");
        Equal(Spot.Modem, Cut((120, true, false), (1.5, true, true)).Spot, "corte de luz, por cable a otro equipo");
        Equal(Spot.Modem, Cut((120, false, false), (8, true, true)).Spot, "corte de luz, y el módem tardó en conectarse");
        Equal(Spot.Modem, Cut((.5, false, false), (3, true, true)).Spot, "desenchufó el módem");
        Equal(Spot.Pc, Cut((120, false, false)).Spot, "modo avión");
    }

    // Se cambia a la red del celular con internet cortada: el corte se cierra ahí, y nadie sabe cuánto más duró.
    static void T_Watch_NewNetworkClosesTheCut()
    {
        var sim = NewSim();
        sim.Run(Min(10), () => sim.Line());
        var from = sim.At;
        sim.Run(Min(5), () => sim.Dead());
        sim.Run(Min(10), () => sim.Line(ms: 45), newNetwork: true);
        var cut = sim.Ended.Single();
        Check(cut is { Spot: Spot.Isp, AtLeast: true } && cut.Start == from && (cut.End - from).Duration() < Min(5.1), "corte: " + cut);
        Equal(cut, History.Outages(DateTime.MinValue).Single(), "guardado");
        Equal("al menos 5 minutos", cut.Lasted(Format.Long), "cómo se dice");
    }

    static void T_Watch_OtherNetworkIsNotHistory()
    {
        History.Add(Speed(Dawn));
        var s = new Settings { PlanDown = 300, LastRestart = Dawn };
        var sim = NewSim(s);
        sim.Run(Min(10), () => sim.Line());
        Equal(Judge.BelowPlan, sim.Watch.Now.Title, "en casa");
        var left = sim.At;
        sim.Run(Min(10), () => sim.Line(), newNetwork: true, notHome: true);
        Check(sim.Watch.Now is { Health: Health.Good, Advice: Advice.None } now && now.Detail.EndsWith("Esta no es la red de tu casa: no guardo lo que pase acá."), "en otra red: " + sim.Watch.Now);
        sim.Run(Min(20), () => sim.Line(0, 5, 9), notHome: true);
        Check(sim.Watch.Now is { Title: Judge.Trouble, Advice: Advice.None }, "otra red con pérdida: " + sim.Watch.Now);
        sim.Run(Min(5), () => sim.Dead(), notHome: true);
        Check(sim.Watch.Now is { Health: Health.Down, Advice: Advice.None } down && down.Detail.Contains("en el proveedor") && !down.Detail.Contains("tu proveedor"), "otra red cortada: " + sim.Watch.Now);
        sim.Run(Min(1), () => sim.Dead(link: false), notHome: true);
        Check(sim.Watch.Now is { Spot: Spot.Pc } none && !none.Detail.Contains("no es la red"), "sin ninguna red: " + sim.Watch.Now);
        sim.Run(Min(10), () => sim.Line(), notHome: true);
        var back = sim.At;
        sim.Run(Min(10), () => sim.Line(), newNetwork: true);
        Equal(0, History.Outages(DateTime.MinValue).Count, "guardó un corte de otra red");
        Check(History.Minutes(DateTime.MinValue).All(m => m.At < left || m.At >= back.AddMinutes(-1)), "guardó minutos de otra red");
        Check(History.Minutes(back).Count >= 9, "de vuelta en casa no guarda");
        Equal(Judge.BelowPlan, sim.Watch.Now.Title, "de vuelta en casa");
    }

    // Un destino que deja de contestar una hora no es una falla de la línea. Con pérdida de verdad, se sigue viendo.
    static void T_Watch_DeadTarget()
    {
        foreach (var dead in new Func<Tick, Tick>[] { t => t with { NetA = -1 }, t => t with { NetB = -1 }, t => t with { Tcp = -1 } })
            for (var seed = 1; seed <= 5; seed++)
            {
                File.Delete(DataFolder.File("minutos.csv"));
                var sim = NewSim(seed: seed);
                sim.Run(Min(20), () => sim.Line());
                sim.Run(Min(62), () => dead(sim.Line()));
                sim.Run(Min(30), () => sim.Line());
                Check(sim.Shown.All(x => x.D.Health is Health.Good or Health.Unknown), "acusó por un destino caído: " + sim.Shown.FirstOrDefault(x => x.D.Health == Health.Slow).D);
                Check(Report.Build(DateTime.MinValue, new(), null) is var text && Regex.IsMatch(text, @"Quad9\): 0,[0-9] %"), "el informe lo cuenta:\n" + text);
                sim.Run(Min(20), () => dead(sim.Line(0, 5, 9)));
                Equal(Judge.Trouble, sim.Watch.Now.Title, "pérdida de verdad con un destino caído");
            }
    }

    // Una línea que pierde de a poco no hace aparecer y desaparecer el aviso mientras el programa recién mira.
    static void T_Watch_StartDoesNotFlicker()
    {
        foreach (var (name, plan, away, loss) in new[] { ("sin plan", 0, false, 2), ("menos que el plan", 300, false, 2), ("otra red", 0, true, 2), ("problema de verdad", 0, false, 4) })
        {
            if (plan > 0) History.Add(Speed(Dawn));
            for (var seed = 1; seed <= 40; seed++)
            {
                var sim = NewSim(new Settings { PlanDown = plan }, seed);
                sim.Fast = true;
                sim.Run(Min(5), () => sim.Line(0, loss, loss), notHome: away);
                var said = sim.Shown.Select(x => x.D.Detail.StartsWith(Judge.Unsure.Detail)).ToArray();
                Check(said.Zip(said.Skip(1), (a, b) => !a && b).Count(x => x) <= 1, $"{name}: el aviso fue y vino (semilla {seed})");
            }
        }
    }

    static void T_Watch_BusyHome()
    {
        History.Add(Speed(Dawn));
        var sim = NewSim(new Settings { PlanDown = 200, PlanUp = 20 });
        sim.Run(Min(10), () => sim.Line());
        // Bajada llena: la demora sube poco y se pierden pings, pero no es una falla.
        sim.Run(Min(10), () => sim.Line(0, 8, 8, 28, default, new Rates(172, 3)));
        Equal((Health.Slow, Spot.Home), (sim.Watch.Now.Health, sim.Watch.Now.Spot), "bajada llena");
        Check(sim.Watch.Now.Detail.StartsWith("Otro equipo de la casa está usando 172 de los 180 megas de bajada"), sim.Watch.Now.Detail);
        Check(sim.Shown.All(x => x.D.Spot != Spot.Isp), "acusó al proveedor");
        sim.Run(Min(10), () => sim.Line());
        Equal(Health.Good, sim.Watch.Now.Health, "al terminar");
        sim.Run(Min(3), () => sim.Line(0, 0, 0, 55, new Rates(1, 15), new Rates(1, 15)));
        Check(sim.Watch.Now.Detail.StartsWith("Esta compu está usando 15 de los 17 megas de subida"), sim.Watch.Now.Detail);
    }

    static void T_Watch_NewNetwork()
    {
        var sim = NewSim();
        sim.Run(Min(20), () => sim.Line(0, 5, 8));
        sim.Run(Min(20), () => sim.Line(), newNetwork: true);
        Equal("Mirando tu conexión…,Tu internet anda bien", string.Join(",", sim.Titles().TakeLast(2).Select(x => x.Title)), "arrastró datos de la otra red");
        Equal(0, sim.Opened, "cortes");
    }

    static void T_Judge_OtherRules()
    {
        var s = new Settings { PlanDown = 300 };
        var good = Fine_;
        Diagnosis Judge_(Func<int, Tick> f, SpeedResult? last = null) => Judge.Diagnose(Ticks(f), last, s, false);

        Equal(Spot.Pc, Judge_(i => good with { Link = i < 39 }).Spot, "sin red");
        Equal(Spot.Modem, Judge_(i => i < 30 ? good : good with { Modem = -1, NetA = -1, NetB = -1, Tcp = -1 }).Spot, "sin módem");
        Equal(Health.Good, Judge_(i => good with { Modem = -1 }).Health, "un módem que no contesta pings no es una falla");
        Equal(Health.Good, Judge_(i => good with { NetA = -1, NetB = -1 }).Health, "una red que bloquea pings no es una falla");
        Equal(Spot.Dns, Judge_(i => good with { Dns = i is 30 or 36 ? false : i % 6 == 0 && i < 30 ? true : null }).Spot, "DNS");
        Equal(Health.Good, Judge_(i => good with { Dns = i == 30 ? false : i % 6 == 0 ? true : null }).Health, "un solo DNS fallido");
        Equal(Spot.Wifi, Judge_(i => i % 8 == 0 ? good with { Modem = 90, NetA = 99, NetB = 98 } : good).Spot, "Wi-Fi con demoras");
        Equal(Health.Good, Judge_(i => i % 8 == 0 ? good with { Modem = 90 } : good).Health, "módem que contesta tarde solo los pings");
        Equal(Judge.BelowPlan, Judge_(i => good, Speed(Dawn)).Title, "menos que el plan");
        Equal(Health.Good, Judge_(i => good, Speed(Dawn.AddDays(-2))).Health, "medición vieja");
        Equal(Health.Unknown, Judge.Diagnose(Ticks(i => good)[..4], null, s, false).Health, "pocas pasadas");
        Equal(Health.Unknown, Judge.Diagnose([], null, s, false).Health, "sin pasadas");
        Equal(10.0, Judge.NetLoss(Ticks(i => i % 10 == 0 ? good with { NetA = -1, NetB = -1, Tcp = 330 } : good)), "pérdida");
        Equal(double.NaN, Judge.NetLoss(Ticks(i => good)[..19]), "pérdida con pocas pasadas");
        Equal(double.NaN, Judge.NetLoss([]), "pérdida sin pasadas");
        Equal(12.5, Judge.Summary(Dawn, Ticks(i => i is >= 3 and < 8 ? good with { NetA = -1, NetB = -1, Tcp = -1 } : good, 12)).LossNet, "un parpadeo dentro del minuto vale una pasada");
        Equal((9.0, 40.0, double.NaN), (Judge.NetDelay(Ticks(i => good)), Judge.NetDelay(Ticks(i => good with { NetA = i % 3 == 0 ? -1 : 40, NetB = 40 })), Judge.NetDelay([])), "demora");
    }

    static void T_Judge_WhoToBlame()
    {
        var s = new Settings { PlanDown = 300 };
        var good = Fine_;
        Diagnosis Judge_(Func<int, Tick> f, SpeedResult? last = null) => Judge.Diagnose(Ticks(f), last, s, false);

        // Medido por un Wi-Fi que no da para el plan: no es del proveedor.
        var slow = Judge_(i => good, Speed(Dawn, 45) with { WifiMbps = 72 });
        Equal((Judge.SlowWifi, Spot.Wifi, Advice.None), (slow.Title, slow.Spot, slow.Advice), "Wi-Fi lento");
        Equal("La última medición dio 45 de los 300 megas de bajada de tu plan, pero por este Wi-Fi no pasan más de unos 45. Acercate al módem y medí de nuevo.", slow.Detail, "Wi-Fi lento");
        Equal(Judge.BelowPlan, Judge_(i => good, Speed(Dawn) with { WifiMbps = 866 }).Title, "Wi-Fi que da de sobra");
        // Lo que la casa ya venía usando también llegó.
        Equal(Health.Good, Judge_(i => good, Speed(Dawn, 120) with { InUse = new(95, 1) }).Health, "medición con la línea en uso");

        var late = Judge_(i => good with { Isp = 380, NetA = 400, NetB = 401, Tcp = 402 });
        Equal((Health.Slow, Spot.Isp, Judge.Trouble, "Internet tarda 400 ms en responder, y lo normal es menos de 50. El módem contesta enseguida: la demora está después."), (late.Health, late.Spot, late.Title, late.Detail), "demora altísima");
        Equal(3, HomePage.Broken(late, Ticks(i => good with { Isp = 380 })), "dónde se marca");
        Equal(5, HomePage.Broken(late, Ticks(i => good)), "dónde se marca si el primer salto contesta bien");

        // El módem contesta tarde los pings, y a internet se llega siempre en 45: no es el Wi-Fi.
        Equal(Health.Good, Judge_(i => good with { Modem = i % 8 == 0 ? 60 : 2, NetA = 45, NetB = 46 }).Health, "internet lejos y parejo");
        Check(Judge_(i => i == 16 ? good with { Modem = 90, NetA = 99, NetB = 98 } : i % 8 == 0 ? good with { Modem = 31, NetA = 60, NetB = 60 } : good).Detail.Contains("hasta 90 ms"), "el número que se dice es el que se vio");

        // Una red que bloquea pings y pierde conexiones.
        Equal(Judge.Trouble, Judge_(i => good with { NetA = -1, NetB = -1, Tcp = i % 5 == 0 ? -1 : 10 }).Title, "pérdida sin pings");

        // Internet cortada desde antes de abrir el programa: ni una pasada buena, no puede decir que anda bien.
        var dead = good with { Isp = -1, NetA = -1, NetB = -1, Tcp = -1 };
        for (var n = 1; n <= 8; n++) Check(Judge.Diagnose([.. Enumerable.Range(0, n).Select(i => dead with { At = Dawn.AddSeconds(2 * i) })], null, s, false).Health != Health.Good, $"anda bien con {n} pasadas malas");
        // Si el módem nunca contestó, que ahora tampoco conteste no dice nada.
        var mute = Judge_(i => (i < 30 ? good : dead) with { Modem = -1 });
        Check(mute is { Title: "Se cortó internet", Spot: Spot.Isp } && !mute.Detail.Contains("responde"), "módem que no contesta pings: " + mute);

        // Dos equipos de la casa pasándose archivos: 80 megas que suben y bajan sin salir a internet.
        Equal(Health.Good, Judge_(i => good with { NetA = 45, NetB = 45, Home = i % 12 == 0 ? new(82, 81) : null }, Speed(Dawn) with { Down = 290 }).Health, "tráfico entre equipos de la casa");
        // Lo mismo desde esta compu, sin la cuenta del módem.
        Equal(Health.Good, Judge_(i => good with { NetA = 45, NetB = 45, Pc = new(1, 80) }, Speed(Dawn, 290)).Health, "copiar a otra compu");
        // Entre esos 80 también salen 15 a internet. Y una medición que dio poca subida no convierte una subida en tráfico interno.
        Diagnosis Up(Rates used, double measured) => Judge_(i => i < 30 ? good : good with { NetA = 55, NetB = 55, Home = i % 6 == 0 ? used : null }, Speed(Dawn, 290, measured));
        Check(Up(new(81, 96), 17).Detail.StartsWith("Otro equipo de la casa está usando 15 de los 17 megas de subida."), "subida y tráfico interno: " + Up(new(81, 96), 17));
        Check(Up(new(1, 16), 6).Detail.StartsWith("Otro equipo de la casa está usando 15 megas de subida."), "subida mayor que la medida: " + Up(new(1, 16), 6));
        // Lo que dio un Wi-Fi flojo no es lo que da la línea: 60 megas de 300 no la llenan.
        Equal(Judge.Trouble, Judge_(i => (i % 8 == 0 ? good with { NetA = -1, NetB = -1, Tcp = 330 } : good) with { Home = new(60, 1) }, Speed(Dawn, 45) with { WifiMbps = 72 }).Title, "línea medida por un Wi-Fi flojo");
        // Internet a 400 ms, que sube y baja, y un módem que cada tanto contesta tarde un ping.
        Equal(Spot.Isp, Judge_(i => good with { Modem = i % 10 == 1 ? 45 : 2, NetA = i % 3 == 0 ? 440 : 400, NetB = 400 }).Spot, "la demora es de afuera");
        var over = Judge_(i => i < 30 ? good : good with { NetA = 45, NetB = 45, Home = i % 6 == 0 ? new(320, 3) : null }, Speed(Dawn, 290));
        Check(over.Detail.StartsWith("Otro equipo de la casa está usando 320 megas de bajada."), "más que la última medición: " + over.Detail);
    }

    // Al arrancar con pérdida no dice "anda bien", y el número del cartel no baila.
    static void T_Watch_CalmText()
    {
        for (var seed = 1; seed <= 10; seed++)
        {
            var sim = NewSim(seed: seed);
            sim.Fast = true;
            sim.Run(Min(30), () => sim.Line(modem: 0, isp: 5, net: 10));
            var good = sim.Shown.Where(x => x.D.Health == Health.Good).ToArray();
            Check(good.All(x => x.At - Dawn < TimeSpan.FromSeconds(40)), $"dijo que anda bien a los {(good.LastOrDefault().At - Dawn).TotalSeconds:0} s (semilla {seed})");
            var texts = sim.Shown.Where(x => x.D.Title == Judge.Trouble).ToArray();
            Check(texts.Zip(texts.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).All(x => x >= 30), "el número del cartel baila");
        }
    }

    static void T_Judge_Cable()
    {
        var sim = NewSim(seed: 3);
        sim.Run(Min(20), () => sim.Line(5, 5, 5));
        var s = new Settings();
        var cable = Judge.Diagnose(sim.Watch.Recent, null, s, false, cable: true);
        Equal((Spot.Wifi, Judge.WeakCable), (cable.Spot, cable.Title), "por cable");
        Check(!(cable.Title + cable.Detail).Contains("Wi-Fi"), cable.Detail);
        Check(!Judge.Diagnose(NewSim().Run(Min(20), () => sim.Line(0, 5, 8)).Watch.Recent, null, s, false, cable: true).Detail.Contains("Wi-Fi"), "habla del Wi-Fi por cable");
    }

    // Con la red de verdad o sin ninguna: solo mira el ritmo y el cierre.
    static async Task T_Watch_LoopWakesAndStops()
    {
        var watch = new Watch(new Settings());
        var seen = new SemaphoreSlim(0);
        watch.Ticked += _ => { seen.Release(); throw new InvalidOperationException("quien escucha falla"); };
        watch.Start();
        Check(await seen.WaitAsync(10_000), "no hubo primera pasada");
        await Task.Delay(300);
        var clock = Stopwatch.StartNew();
        watch.Fast = true;
        Check(await seen.WaitAsync(10_000), "un error de quien escucha frenó el bucle");
        var first = clock.Elapsed.TotalSeconds;
        clock.Restart();
        watch.Dispose();
        Check(clock.ElapsedMilliseconds < 1000, $"cerrar tardó {clock.ElapsedMilliseconds} ms");
        Check(Net.Current() == null || !CutDetector.Online(watch.Recent[^1]) || first < 4, $"Fast tardó {first:0.0} s en despertar el bucle");
        await Task.Delay(100);
        var after = seen.CurrentCount;
        await Task.Delay(2500);
        Equal(after, seen.CurrentCount, "siguió después de cerrarse");
    }

    static void T_Store_Settings()
    {
        Equal((2, true, "tu proveedor"), (Settings.Load().AutoTests, Settings.Load().NotifyCuts, Settings.Load().Provider), "de fábrica");
        new Settings { PlanDown = 300, AutoTests = 7, Provider = " ", LastRestart = Dawn, PlanUp = double.NaN }.Save();
        var s = Settings.Load();
        Equal((300.0, 0.0, 2, "tu proveedor", (DateTime?)Dawn), (s.PlanDown, s.PlanUp, s.AutoTests, s.Provider, s.LastRestart), "ida y vuelta");
        foreach (var broken in new[] { "{\"PlanDown\": 30", "null", "" })
        {
            DataFolder.Write("ajustes.json", broken);
            Equal(0.0, Settings.Load().PlanDown, "archivo roto");
            Equal(broken, File.ReadAllText(DataFolder.File("ajustes.json.roto")), "copia del roto");
        }
    }

    static void T_Store_ModemLogin()
    {
        var target = "HiperMegaRed/prueba-" + Guid.NewGuid();
        try
        {
            Equal(null, ModemLogin.Load(target), "antes de guardar");
            foreach (var pair in new[] { ("admin", "ñandú €\"1"), ("", ""), ("soloUsuario", ""), ("", "soloClave") })
            {
                ModemLogin.Save(target, pair.Item1, pair.Item2);
                Equal(pair, ModemLogin.Load(target), "ida y vuelta");
            }
        }
        finally { ModemLogin.Delete(target); }
        Equal(null, ModemLogin.Load(target), "después de borrar");
        ModemLogin.Delete(target);
    }

    static void T_Store_History()
    {
        var m = new Minute(Dawn, 12, 0, double.NaN, 8.33, 2, 9.5, 14, 0.1, 0.2, double.NaN, double.NaN);
        History.Add(m);
        Equal(m, History.Minutes(Dawn).Single(), "ida y vuelta");
        // Última línea cortada, basura en el medio y valores imposibles.
        File.AppendAllText(DataFolder.File("minutos.csv"), "basura\n\n2026-13-45T00:00:00,1,2,3,4,5,6,7,8,9,10,11\n2026-12-22T00:01:00,x,0,0,0,0,0,0,0,0,0,0\n2026-12-22T00:0");
        Parallel.For(0, 100, i => History.Add(m with { At = Dawn.AddMinutes(i + 1) }));
        Equal(101, History.Minutes(DateTime.MinValue).Count, "líneas rotas o escrituras a la vez");

        History.Add(m with { At = DateTime.Now.AddDays(-40) });
        var speed = Speed(Dawn.AddDays(-40)) with { InUse = new(12.5, 3), WifiMbps = 866.7 };
        History.Add(speed);
        Equal(speed, History.Speeds(DateTime.MinValue).Single(), "ida y vuelta de una medición");
        History.Prune();
        Check(History.Minutes(DateTime.MinValue).All(x => x.At > DateTime.Now.AddDays(-31)), "no borró los minutos viejos");
        Equal(1, History.Speeds(DateTime.MinValue).Count, "las mediciones duran un año");
        File.AppendAllText(DataFolder.File("cortes.csv"), "2026-12-22T00:00:00,2026-12-22T00:01:00,99,False,False\n");
        Equal(0, History.Outages(DateTime.MinValue).Count, "lugar que no existe");
    }

    static void T_Store_Report()
    {
        var at = DateTime.Now.AddHours(-5);
        for (var i = 0; i < 60; i++) History.Add(new Minute(at.AddMinutes(i), 12, 0, 5, i is >= 20 and < 25 ? 100 : 8, 2, 9, 14, 0, 0, double.NaN, double.NaN));
        // Con la ventana abierta hay más pasadas, y con la línea llena se pierde sin que haya una falla: nada de eso cambia el promedio.
        for (var i = 60; i < 120; i++) History.Add(new Minute(at.AddMinutes(i), 30, 0, 1, 2, 2, 9, 14, 0, 0, 5, 1));
        for (var i = 120; i < 150; i++) History.Add(new Minute(at.AddMinutes(i), 12, 0, 30, 40, 2, 60, 90, 0, 0, i % 2 == 0 ? 170 : 3, i % 2 == 0 ? 3 : 15));
        History.Add(new Outage(at.AddMinutes(20.5), at.AddMinutes(24.5), Spot.Isp, false));
        History.Add(new Outage(at.AddMinutes(40), at.AddMinutes(43), Spot.Modem, true));
        History.Add(new Outage(at.AddMinutes(50), at.AddMinutes(51), Spot.Pc, false));
        History.Add(Speed(at));
        History.Add(Speed(at.AddMinutes(1), 40, 9) with { IdleMs = -1, WifiMbps = 72 });
        History.Add(Speed(at.AddMinutes(2), 143, 13) with { InUse = new(37, 4), WifiMbps = 866 });
        var modem = new ModemInfo(DateTime.Now, TimeSpan.FromHours(50), [new(1, 41.5, 3.2), new(2, double.NaN, double.NaN)], [new(1, 47), new(2, double.NaN)], [new(at, "R4.0"), new(at, "R2.0"), new(at, "R5.0")]);
        var s = new Settings { PlanDown = 300 };
        var open = new Outage(DateTime.Now.AddMinutes(-40), DateTime.Now.AddMinutes(-40), Spot.Isp, false);
        var text = Report.Build(DateTime.Now.AddDays(-7), s, modem, open);
        foreach (var part in new[] { "tu proveedor", "primer equipo de tu proveedor: 2,8 %", "internet (Cloudflare, Google y Quad9): 4,6 %", "CORTES: 2, 44 min en total", "40 min y sigue: el módem respondía",
            "Promedio: 180 megas de bajada (60 % del plan) y 17 de subida", "40 de bajada, 9 de subida, por un Wi-Fi que no da para más (no cuenta en el promedio)", "demora 12 ms, por Wi-Fi, mientras la casa usaba 37 de bajada y 4 de subida",
            "MÓDEM (leído el ", "Encendido hace 2 días 2 h", "SNR mínimo 41,5 dB, canales: 1", "47,0 a 47,0 dBmV, canales: 1", "Errores T3 del módem: 2", "Errores T4 del módem: 1" })
            Check(text.Contains(part), $"falta \"{part}\" en:\n{text}");
        Check(!text.Contains("-1 ms") && !text.Contains("NaN"), "datos que faltan en:\n" + text);
        s.LastRestart = DateTime.Now.AddMinutes(1);
        Check(!Report.Build(DateTime.Now.AddDays(-7), s, modem).Contains("MÓDEM ("), "datos del módem de antes de reiniciarlo");
        Check(!Regex.IsMatch(text, @"\d+\.\d+\.\d+\.\d+|([0-9a-f]{2}[:-]){3}", RegexOptions.IgnoreCase), "datos privados en:\n" + text);
        Report.Build(DateTime.Now, new Settings(), null);
    }
}
