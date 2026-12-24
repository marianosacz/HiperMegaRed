using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows.Threading;

namespace HiperMegaRed;

static partial class SelfTest
{
    // El Hub vive en un hilo con Dispatcher, como el de la interfaz.
    static Task OnHubThread(Func<HubSim, Task> test)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            ui.UnhandledException += (_, e) => { e.Handled = true; done.TrySetException(e.Exception); };
            ui.BeginInvoke(async () =>
            {
                using var sim = new HubSim();
                try { await test(sim); done.TrySetResult(); }
                catch (Exception e) { done.TrySetException(e); }
                finally { sim.Hub.Stop(); ui.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    // Un Hub con todo lo de afuera de mentira y el reloj a mano.
    sealed class HubSim : IDisposable
    {
        public readonly Hub Hub = new();
        public readonly FakeModem Modem = Task.Run(() => new FakeModem()).Result;   // atiende en otro hilo: Stop frena el de la interfaz
        public readonly List<string> Calls = [], Notices = [];   // lo que pidió afuera y lo que avisó en la bandeja
        public DateTime At = Dawn.AddHours(10);
        public Func<CancellationToken, Task<SpeedResult>> Speed;
        public Func<ModemRestart.Probes> Probes;
        public (string, string)? Login = ("admin", FakePassword);
        public Link? Link = new("{11111111-2222-3333-4444-555555555555}", 12, true, IPAddress.Loopback);
        public bool CallMode, CallModeWorks = true, Metered;
        public string? Startup;
        public string Mac = "AA0000000001";

        public HubSim()
        {
            Speed = _ => Task.FromResult(new SpeedResult(At, 180, 17, 12, 30, 60, 2, 0, 90, false));
            Probes = () => Modem.Probes();
            T Call<T>(string what, T value) { lock (Calls) Calls.Add(what); return value; }
            Hub.Clock = () => At;
            Hub.RunWatch = _ => Call("vigía", 0);
            Hub.CurrentLink = () => Call("red", Link);
            Hub.MacOf = _ => Mac;
            Hub.WifiOf = _ => Call("wifi", new WifiInfo(-40, 5745));
            Hub.Metered = () => Call("medida", Metered);
            Hub.ReadCallMode = () => CallMode;
            Hub.WriteCallMode = on => Call($"modo llamada {on}", CallMode = on && CallModeWorks);
            Hub.TopPrograms = _ => Call("programas", Task.FromResult<IReadOnlyList<(string, double)>>([("chrome", 12)]));
            Hub.RunSpeed = async (light, auto, progress, ct, _) =>
            {
                Call($"medir {(light ? "liviana" : "completa")} {(auto ? "sola" : "a pedido")}", 0);
                progress!.Report(new(SpeedStage.Down, .5, 100, 20));
                return await Speed(ct) with { Auto = auto };
            };
            Hub.LoadLogin = () => Call("leer clave", Login);
            Hub.SaveLogin = (user, password) => { Call("guardar clave", 0); Login = (user, password); };
            Hub.DeleteLogin = () => { Call("borrar clave", 0); Login = null; };
            Hub.Connect = (gateway, user, password) => { Call($"módem {gateway} {user}", 0); return Modem.Client(password); };
            Hub.RunRestart = (modem, _, progress, ct) => ModemRestart.Run(modem, Probes(), progress, ct);
            Hub.Settle = TimeSpan.FromMilliseconds(30);
            Hub.ReadStartup = () => Startup;
            Hub.WriteStartup = command => { Call("inicio", 0); Startup = command; };
            Hub.Notice += (title, text) => Notices.Add($"{title} | {text}");
        }

        public void Dispose() => Modem.Dispose();
        public int Count(string call) { lock (Calls) return Calls.Count(c => c.StartsWith(call)); }

        public Tick Good(double pc = 0) => new(At, true, 2, 9, 9, 9, 10, null, new(pc, 0), null);
        public Tick Dead() => new(At, true, 2, -1, -1, -1, -1, null, default, null);
        public Tick Off() => new(At, false, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, null, default, null);

        // Pasadas por el vigía de verdad, sin red: de ahí salen el cartel y los cortes.
        public async Task Run(double seconds, Func<Tick> next, bool newNetwork = false, bool notHome = false)
        {
            for (var end = At.AddSeconds(seconds); At < end;)
            {
                var tick = next();
                Hub.Watch!.Process(tick, newNetwork, notHome);
                newNetwork = false;
                await Idle();
                At = At.AddSeconds(CutDetector.Online(tick) ? 5 : 2);
            }
        }
    }

    // Todo lo pendiente en el hilo de la interfaz, incluido el aviso agrupado.
    static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    static async Task Until(Func<bool> ok, string what)
    {
        for (var clock = Stopwatch.StartNew(); !ok(); await Task.Delay(5)) Check(clock.Elapsed < TimeSpan.FromSeconds(10), "nunca pasó: " + what);
    }

    static Task T_Hub_NothingWithoutStart() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.HasLogin = hub.StartWithWindows = true;
        await hub.Measure(false);
        await hub.Measure(true);
        await hub.RestartModem();
        Equal(default, await hub.TestModem("admin", FakePassword), "probar la clave");
        await hub.ReadModem();
        await hub.LoadTweaks();
        Equal("", await hub.Apply("energia") + await hub.Undo("energia"), "mejoras");
        await hub.LoadPrograms();
        hub.CancelMeasure();
        hub.DismissRestart();
        hub.ForgetModem();
        hub.SetCallMode(true);
        hub.SetVisible(true);
        hub.SaveSettings();
        hub.StartWithWindows = false;
        await Idle();
        Equal("", string.Join(",", sim.Calls), "lo que pidió afuera");
        Equal(0, sim.Modem.Log.Count, "pedidos al módem");
        Check(!Directory.Exists(DataFolder.Path), "escribió en la carpeta de datos");
        Check(hub is { Busy: false, HasLogin: true, StartWithWindows: false, Tweaks: null, Programs: null, CallMode: false, SpeedNote: null }, "cambió algo");
    });

    static Task T_Hub_NotifiesOnce() => OnHubThread(async sim =>
    {
        var (seen, thread) = (0, Environment.CurrentManagedThreadId);
        sim.Hub.Changed += () =>
        {
            seen++;
            Equal(thread, Environment.CurrentManagedThreadId, "hilo del aviso");
        };
        for (var i = 0; i < 50; i++) sim.Hub.Notify();
        await Idle();
        Equal(1, seen, "50 cambios seguidos");
        await Task.Run(sim.Hub.Notify);
        await Idle();
        Equal(2, seen, "un cambio desde otro hilo");
        seen = 0;
        sim.Hub.Start();
        await sim.Run(5, () => sim.Good());
        Check(seen is 1 or 2, $"una pasada del vigía dio {seen} avisos");   // el segundo, cuando Windows contesta por el Wi-Fi
    });

    static Task T_Hub_OneThingAtATime() => OnHubThread(async sim =>
    {
        using var pc = new FakePc();
        var hub = sim.Hub;
        hub.Start();
        hub.HasLogin = true;
        async Task Others(string what)
        {
            Check(hub.Busy, what + ": no figura ocupado");
            var before = sim.Calls.Count;
            if (hub.Measuring == null) await hub.Measure(false);
            if (hub.Restarting == null) await hub.RestartModem();
            if (hub.Applying == null) Equal("", await hub.Apply("energia"), what + ": aplicar");
            Equal(before, sim.Calls.Count, what + ": empezó otra cosa");
        }

        var speed = new TaskCompletionSource<SpeedResult>();
        sim.Speed = _ => speed.Task;
        var measure = hub.Measure(false);
        await Until(() => hub.Measuring is { Stage: SpeedStage.Down, Mbps: 100 }, "el avance de la medición");
        await Others("midiendo");
        await hub.Measure(false);
        Equal(1, sim.Count("medir"), "mediciones");
        speed.SetResult(Speed(sim.At));
        await measure;

        var restart = new TaskCompletionSource<RestartResult>();
        hub.RunRestart = (_, _, progress, _) => { progress!.Report(RestartStage.ModemOff); return restart.Task; };
        var restarting = hub.RestartModem();
        Equal((RestartStage.Sending, sim.At), (hub.Restarting, hub.RestartSince), "comienzo del reinicio");
        await Until(() => hub.Restarting == RestartStage.ModemOff, "el avance del reinicio");
        await Others("reiniciando");
        Check((await hub.TestModem("admin", "x")).Message.Contains("reiniciando"), "probó la clave en pleno reinicio");
        restart.SetResult(new(false, default, "No"));
        await restarting;

        var elevated = new TaskCompletionSource();
        var run = Tweaks.Run;
        Tweaks.Run = async (exe, args) => { await elevated.Task; return await run(exe, args); };
        var apply = hub.Apply("energia");
        Equal("energia", hub.Applying, "mejora en marcha");
        await Others("aplicando");
        elevated.SetResult();
        Equal("Aplicada.", await apply, "mensaje");
        Equal(TweakState.Applied, hub.Tweaks!.Single(t => t.Id == "energia").State, "relee después de aplicar");
        Check(!hub.Busy, "quedó ocupado");
    });

    static Task T_Hub_Measures() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        await hub.Measure(false);
        Equal((180.0, false), (hub.Last!.Down, hub.Last.Auto), "última medición");
        await hub.Measure(true);
        Equal("medir completa a pedido,medir liviana sola", string.Join(",", sim.Calls.Where(c => c.StartsWith("medir"))), "pedidos");
        Equal(2, History.Speeds(DateTime.MinValue).Count, "guardadas");

        // Una falla de disco no puede decir que falló internet.
        File.Delete(DataFolder.File(History.SpeedsFile));
        Directory.CreateDirectory(DataFolder.File(History.SpeedsFile));
        await hub.Measure(false);
        Check(hub is { SpeedNote: null, Measuring: null }, "culpó a internet por el disco: " + hub.SpeedNote);
    });

    // Con cada medición se guarda lo que la casa ya usaba y qué Wi-Fi había, para no acusar de más.
    static Task T_Hub_MeasureNotesTheLine() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        sim.Link = sim.Link! with { Mbps = 72 };
        Tick Used(double pc, double down, double up) => sim.Good(pc) with { Home = new Rates(down, up) };
        await sim.Run(60, () => Used(3, 95, 2));
        await hub.Measure(false);
        Equal((new Rates(95, 2), 72.0), (hub.Last!.InUse, hub.Last.WifiMbps), "con la línea en uso");
        Equal(hub.Last, History.Speeds(DateTime.MinValue).Single(), "guardada");

        // La primera muestra de después todavía trae lo que gastó la propia medición.
        var first = true;
        sim.At = sim.At.AddSeconds(2);
        await sim.Run(20, () => first && !(first = false) ? Used(170, 170, 15) : sim.Good(1));
        await hub.Measure(false);
        Equal(default, hub.Last.InUse, "contó su propia medición como uso de la casa");

        // Dos equipos se pasan archivos a 81 megas y otro baja a 61: lo primero no sale a internet.
        await sim.Run(60, () => Used(0, 142, 81));
        await hub.Measure(false);
        Equal(new Rates(61, 0), hub.Last.InUse, "contó lo que se pasan los equipos");
        await sim.Run(60, () => sim.Good() with { Pc = new Rates(1, 80) });
        await hub.Measure(false);
        Equal(default, hub.Last.InUse, "contó lo que esta compu le copia a otra");

        // En otra red se mide, pero no se guarda ni se mezcla con lo de la casa.
        var home = hub.Last;
        await sim.Run(30, () => sim.Good(), newNetwork: true, notHome: true);
        Check(hub is { NotHome: true, Last: null }, "mostró la velocidad de la casa en otra red");
        sim.Link = sim.Link with { Wifi = false };
        await hub.Measure(false);
        Check(hub.Last is { WifiMbps: 0 }, "por cable");
        await sim.Run(30, () => sim.Good(), newNetwork: true);
        Equal(home, hub.Last, "de vuelta en casa");
        Equal(4, History.Speeds(DateTime.MinValue).Count, "guardadas");
    });

    static Task T_Hub_MeasureBlocked() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        var good = sim.Speed;
        sim.Speed = _ => throw new SpeedBlockedException(sim.At.AddMinutes(50));
        await hub.Measure(true);
        Equal(null, hub.SpeedNote, "la automática falla en silencio");
        Equal(sim.At.AddMinutes(50), Settings.Load().SpeedBlockedUntil, "hora guardada");

        sim.Speed = good;
        await hub.Measure(false);
        await hub.Measure(true);
        Equal(1, sim.Count("medir"), "volvió a pedir antes de hora");
        Check(hub.SpeedNote!.Contains("hasta las 10:50."), hub.SpeedNote);
        await sim.Run(49 * 60, () => sim.Good());
        Check(hub.SpeedNote != null, "borró el motivo antes de hora");
        await sim.Run(120, () => sim.Good());
        Equal(null, hub.SpeedNote, "el motivo que ya no vale");
        await hub.Measure(false);
        Equal(2, sim.Count("medir"), "pasada la hora se puede");

        sim.At = Dawn.AddHours(23.8);
        sim.Speed = _ => throw new SpeedBlockedException(sim.At.AddHours(1));
        await hub.Measure(false);
        Check(hub.SpeedNote!.Contains("hasta las 00:48."), hub.SpeedNote);
        sim.Speed = good;
        sim.At = Dawn.AddDays(-30);
        await hub.Measure(false);
        Equal(null, hub.SpeedNote, "un reloj que atrasa no bloquea un mes");
    });

    static Task T_Hub_MeasureCancelledOrFailed() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        sim.Speed = _ => throw new IOException("Se cortó la conexión durante la bajada. Probá medir de nuevo.");
        await hub.Measure(false);
        Equal("Se cortó la conexión durante la bajada. Probá medir de nuevo.", hub.SpeedNote, "mensaje del motor");

        sim.Speed = async ct => { await Task.Delay(-1, ct); return null!; };
        var note = hub.SpeedNote;
        var measure = hub.Measure(false);
        Equal((null, true), (hub.SpeedNote, hub.Busy), "midiendo");
        hub.CancelMeasure();
        await measure;
        Check(hub.SpeedNote == note && hub is { Last: null, Busy: false }, "cancelar no dejó todo como estaba");
        hub.CancelMeasure();

        sim.Speed = _ => throw new IOException("otro mensaje");
        await hub.Measure(true);
        Equal(note, hub.SpeedNote, "la automática falló en silencio");
        sim.Speed = _ => throw new FormatException("dato privado");
        await hub.Measure(false);
        Check(hub.SpeedNote!.StartsWith("No pude medir"), hub.SpeedNote);
        var log = File.ReadAllText(DataFolder.File("errores.txt"));
        Check(log.Contains("System.FormatException") && !log.Contains("dato privado"), log);
        Equal(0, History.Speeds(DateTime.MinValue).Count, "guardadas");
    });

    static Task T_Hub_MeasureNeedsInternet() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        foreach (var (tick, why) in new (Func<Tick>, string)[] { (sim.Off, "No estás conectado"), (sim.Dead, "Internet está cortada") })
        {
            await sim.Run(30, tick);
            await hub.Measure(true);
            Equal(null, hub.SpeedNote, "la automática no dice nada");
            await hub.Measure(false);
            Check(hub.SpeedNote!.StartsWith(why), hub.SpeedNote);
            await sim.Run(60, () => sim.Good());
            Equal(null, hub.SpeedNote, "el motivo que ya no vale");
        }
        Equal(0, sim.Count("medir"), "midió igual");
    });

    static Task T_Hub_RestartWorks() => OnHubThread(async sim =>
    {
        History.Add(Speed(sim.At.AddHours(-1), 90));
        new Settings { ModemReady = true }.Save();
        var hub = sim.Hub;
        hub.Start();
        Check(hub is { HasLogin: true, Last.Down: 90 }, "arranque");
        var n = 0;
        await sim.Run(200, () => sim.Good() with { NetA = n++ % 4 == 0 ? -1 : 9 });
        var loss = hub.Loss;
        Check(loss is > 7 and < 10, $"pérdida {loss}");

        var (run, marked, took) = (hub.RunRestart, false, TimeSpan.FromSeconds(170));
        hub.RunRestart = async (modem, gateway, progress, ct) =>
        {
            marked = hub.Watch!.ModemRestarting;
            var r = await run(modem, gateway, progress, ct);
            return r with { Elapsed = took, Slept = took > TimeSpan.FromMinutes(5) };
        };
        var finished = false;
        hub.Changed += () => { if (hub.Restart != null && hub.Measuring == null && sim.Count("medir") == 0) finished = !hub.Watch!.ModemRestarting; };
        await hub.RestartModem();
        Check(marked && finished, "el vigía no supo del reinicio");
        Check(hub is { Restart.Restarted: true, Restarting: null, Busy: false }, "resultado: " + hub.Restart);
        Equal((loss, 90.0, 180.0), (hub.LossBefore, hub.SpeedBefore!.Down, hub.Last!.Down), "antes y después");
        Equal(1, sim.Count("medir completa a pedido"), "mide sola al terminar");
        Equal(1, sim.Modem.Count("POST /goform/ad_restart_gateway"), "órdenes");
        var saved = Settings.Load();
        Equal((sim.At, 170.0), (saved.LastRestart, saved.RestartSeconds), "guardado");

        // Cerrar el resultado enseguida lo limpia, y mide igual.
        hub.Changed += () => { if (hub.Restart != null) hub.DismissRestart(); };
        took = TimeSpan.FromMinutes(6);
        await hub.RestartModem();
        Equal(170.0, Settings.Load().RestartSeconds, "la siesta de la compu no es lo que tarda");
        Check(hub is { Restart: null, SpeedBefore: null, LossBefore: double.NaN }, "no limpió el resultado");
        Equal(2, sim.Count("medir"), "mediciones");
    });

    static Task T_Hub_RestartFails() => OnHubThread(async sim =>
    {
        new Settings { ModemReady = true }.Save();
        var hub = sim.Hub;
        hub.Start();
        async Task Restart(string message, bool restarted, bool off = false)
        {
            await hub.RestartModem();
            Check(hub.Restart!.Message.Contains(message) && hub.Restart.Restarted == restarted, $"esperaba '{message}': {hub.Restart}");
            Check(!hub.Busy && !hub.Watch!.ModemRestarting, message + ": quedó en marcha");
            Equal((restarted || off ? sim.At : null, 0.0), (Settings.Load().LastRestart, Settings.Load().RestartSeconds), message + ": guardado");
        }

        sim.Modem.Mode = OnRestart.Ignore;
        sim.Probes = () => sim.Modem.Probes(offMs: 100);
        await Restart("el módem nunca se apagó", false);
        sim.Link = null;
        await Restart("no está conectada a ninguna red", false);
        (sim.Link, sim.Login) = (new("x", 1, false, IPAddress.Loopback), null);
        await Restart("hace falta la clave", false);
        sim.Login = ("admin", FakePassword);
        var run = hub.RunRestart;
        hub.RunRestart = (_, _, _, _) => throw new InvalidOperationException("algo privado");
        await Restart("Algo falló", false);
        Check(hub.HasLogin, "olvidó una clave que no fue rechazada");

        // Se reinició pero internet no volvió: no hay nada para medir, y esa duración no sirve para la próxima.
        hub.RunRestart = run;
        sim.Modem.Mode = OnRestart.Answer;
        sim.Probes = () => sim.Modem.Probes(totalMs: 300, noInternet: true);
        await Restart("internet todavía no volvió", true);
        sim.At = sim.At.AddHours(1);
        sim.Probes = () => sim.Modem.Probes(totalMs: 300, neverBack: true);
        await Restart(ModemRestart.NotBack, false, off: true);
        Equal(0, sim.Count("medir"), "mediciones");
    });

    // Con la clave borrada desde Windows, "Olvidar" no está a la vista: no puede quedar atado a un módem.
    static Task T_Hub_NoPasswordNoHome() => OnHubThread(sim =>
    {
        new Settings { ModemReady = true, ModemMac = "CC0000000003" }.Save();
        sim.Login = null;
        sim.Hub.Start();
        Check(sim.Hub is { HasLogin: false, Settings.ModemMac: "" }, "quedó atado a un módem que no se puede olvidar");
        return Task.CompletedTask;
    });

    static Task T_Hub_WrongPassword() => OnHubThread(async sim =>
    {
        new Settings { ModemReady = true, ModemMac = sim.Mac }.Save();
        const string wrong = "otra-" + FakePassword;
        sim.Login = ("admin", wrong);
        var hub = sim.Hub;
        hub.Start();
        Check(hub.HasLogin, "arranca con la clave guardada");
        await hub.RestartModem();
        Check(hub is { HasLogin: false, Busy: false, Restart.Restarted: false } && hub.ModemNote == hub.Restart.Message && hub.ModemNote.Contains("clave"), "no avisó: " + hub.Restart);
        await hub.ReadModem();
        await hub.RestartModem();
        Check(hub.Restart!.Message.Contains("hace falta la clave"), hub.Restart.Message);
        Check(Settings.Load() is { ModemReady: false, ModemMac: "" }, "no quedó anotado para el próximo arranque, o sigue atado a un módem sin clave que olvidar");
        Equal(1, sim.Modem.Count("POST /goform/logon"), "la clave rechazada se volvió a usar");

        // Probar una mala no pisa la que hay guardada; una buena sí.
        sim.Login = ("admin", "vieja");
        var bad = await hub.TestModem("admin", wrong);
        Check(!bad.Ok && bad.Message == hub.ModemNote && sim.Login == ("admin", "vieja") && !hub.HasLogin, "clave mala");
        var ok = await hub.TestModem("admin", FakePassword);
        Check(ok.Ok, ok.Message);
        Check(hub is { HasLogin: true, ModemNote: null, Modem.Down.Count: 24 } && Settings.Load().ModemReady && sim.Login == ("admin", FakePassword), "clave buena");
        Equal(3, sim.Modem.Count("POST /goform/logon"), "un ingreso por prueba");
        Equal(0, sim.Modem.OpenSessions, "sesiones abiertas");
        Equal(0, sim.Modem.Count("POST /goform/ad_restart_gateway"), "órdenes de reinicio");

        hub.SaveLogin = (_, _) => throw new System.ComponentModel.Win32Exception(5);
        Check(await hub.TestModem("admin", FakePassword) is { Ok: false, Message: var note } && note.Contains("no me dejó guardarla"), "sin permiso para guardar");
        hub.ForgetModem();
        Check(hub is { HasLogin: false, Modem: null } && sim.Login == null && !Settings.Load().ModemReady, "olvidar la clave");
        NoSecrets([bad.Message, ok.Message, .. Directory.GetFiles(DataFolder.Path).Select(File.ReadAllText),
            JsonSerializer.Serialize(new { hub.ModemNote, hub.Restart, hub.Modem, hub.Settings, sim.Calls, sim.Notices })]);
    });

    // En otra casa puede haber un módem igual: ni se le manda la clave ni se pierde porque la rechace.
    static Task T_Hub_PasswordIsForOneModem() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        Check((await hub.TestModem("admin", FakePassword)).Ok, "prueba en casa");
        var home = sim.Mac;
        Equal(home, Settings.Load().ModemMac, "módem guardado");

        (sim.Mac, hub.Modem) = ("BB0000000002", null);
        var before = sim.Modem.Log.Count;
        await hub.ReadModem();
        await hub.RestartModem();
        Equal(before, sim.Modem.Log.Count, "pedidos al módem de la otra casa");
        Check(hub.HasLogin && Settings.Load().ModemReady && hub.ModemNote == hub.Restart!.Message && hub.ModemNote.Contains("no es el módem de tu casa"), "otra casa: " + hub.ModemNote);

        foreach (var here in new[] { home, "" })   // "" = Windows no sabe la dirección
        {
            (sim.Mac, hub.Modem) = (here, null);
            await hub.ReadModem();
            Check(hub is { Modem: not null, ModemNote: null }, $"de vuelta en casa ('{here}'): {hub.ModemNote}");
        }

        sim.Mac = "CC0000000003";
        Check((await hub.TestModem("admin", FakePassword)).Ok, "módem nuevo");
        Equal("CC0000000003", Settings.Load().ModemMac, "adoptó el módem nuevo");
        hub.ForgetModem();
        Equal("", Settings.Load().ModemMac, "olvidar la clave");
    });

    // La clave cambió en el módem: prueba la nueva mientras el programa todavía usa la vieja.
    static Task T_Hub_NewPasswordOutlivesTheOldOne() => OnHubThread(async sim =>
    {
        new Settings { ModemReady = true }.Save();
        var hub = sim.Hub;
        hub.Start();
        sim.Modem.SlowPath = "/st_docsis.html";   // la prueba tarda un segundo y medio, como con el módem de verdad
        foreach (var (what, use) in new (string, Func<Task>)[] { ("leer", hub.ReadModem), ("reiniciar", hub.RestartModem) })
        {
            (sim.Login, hub.Modem) = (("admin", "vieja"), null);
            var test = hub.TestModem("admin", FakePassword);
            await Until(() => sim.Modem.OpenSessions == 1, "la prueba en marcha");
            var other = use();
            var (ok, said) = await test;
            await other;
            Check(ok && hub is { HasLogin: true, ModemNote: null } && Settings.Load().ModemReady, $"{what}: la prueba dijo '{said}' y quedó '{hub.ModemNote}'");
        }
    });

    static Task T_Hub_ReadsModemOnlyWhenNeeded() => OnHubThread(async sim =>
    {
        new Settings { ModemReady = true }.Save();
        sim.At = DateTime.Now;   // la lectura trae la hora real
        var hub = sim.Hub;
        hub.Start();
        async Task Read(int expected, string what)
        {
            await hub.ReadModem();
            Equal(expected, sim.Count("módem"), what);
            Check(!hub.ReadingModem, what + ": quedó leyendo");
        }
        await Read(1, "la primera");
        await Read(1, "enseguida");
        hub.Settings.LastRestart = sim.At = sim.At.AddMinutes(1);
        await Read(2, "después de reiniciarlo");
        hub.Settings.LastRestart = null;
        sim.At = sim.At.AddMinutes(6);
        sim.Modem.OtherModel = true;
        await Read(3, "a los 5 minutos");
        Check(hub.ModemNote!.Contains("CGA2121") && hub is { HasLogin: true, Modem: not null }, "falla sin rechazo: " + hub.ModemNote);
        sim.Modem.OtherModel = false;
        await Read(4, "después de una falla");
        Equal(null, hub.ModemNote, "nota vieja");
    });

    static Task T_Hub_CutNotices() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        hub.HasLogin = true;
        async Task Cut(double seconds, string expected, string what)
        {
            sim.Notices.Clear();
            var from = sim.At;
            await sim.Run(20, sim.Dead);
            Equal(0, sim.Notices.Count, what + ": avisó antes de los 20 segundos");
            await sim.Run(seconds - 20, sim.Dead);
            Equal(seconds > 12, hub.Cut != null, what + ": corte en curso");
            await sim.Run(60, () => sim.Good());
            Equal(null, hub.Cut, what + ": corte terminado");
            Equal(expected, string.Join("; ", sim.Notices), what);
        }
        var start = $"Se cortó internet | Tu módem responde, pero no hay salida a internet. La falla está en el módem o en tu proveedor, no en esta compu.";
        await sim.Run(60, () => sim.Good());
        await Cut(20, "", "corto");
        await Cut(180, start + "; Volvió internet | Estuvo cortada 3 minutos.", "largo");
        hub.Settings.NotifyCuts = false;
        await Cut(60, "", "sin avisos");
        hub.Settings.NotifyCuts = true;

        // El del reinicio que pidió la persona no se avisa; uno que ya estaba y se avisó, sí cuando vuelve.
        var restart = new TaskCompletionSource<RestartResult>();
        hub.RunRestart = (_, _, _, _) => restart.Task;
        var restarting = hub.RestartModem();
        await Until(() => sim.Count("módem") == 1, "el reinicio");
        await Cut(120, "", "propio");
        restart.SetResult(new(false, default, "No"));
        await restarting;
        await sim.Run(60, () => sim.Good());

        sim.Notices.Clear();
        await sim.Run(60, sim.Dead);
        restart = new();
        restarting = hub.RestartModem();
        await Until(() => sim.Count("módem") == 2, "el segundo reinicio");
        await sim.Run(120, sim.Dead);
        await sim.Run(60, () => sim.Good());
        Equal(start + "; Volvió internet | Estuvo cortada 3 minutos.", string.Join("; ", sim.Notices), "corte de antes del reinicio");
        restart.SetResult(new(false, default, "No"));
        await restarting;
        await sim.Run(60, () => sim.Good());

        // La compu se durmió o cambió de red en pleno corte: nadie sabe si volvió, y no hay que decirlo.
        sim.Notices.Clear();
        await sim.Run(60, sim.Dead);
        sim.At = sim.At.AddHours(2);
        await sim.Run(10, sim.Dead);
        await sim.Run(60, () => sim.Good());
        Equal(start, string.Join("; ", sim.Notices), "dormida en pleno corte");
        sim.Notices.Clear();
        await sim.Run(60, sim.Dead);
        await sim.Run(60, () => sim.Good(), newNetwork: true);
        Equal((start, null), (string.Join("; ", sim.Notices), hub.Cut), "se pasó a la red del celular en pleno corte");

        // Un reinicio que terminó sin internet: si sigue cortada, se avisa.
        sim.Notices.Clear();
        restart = new();
        restarting = hub.RestartModem();
        await Until(() => sim.Count("módem") == 3, "el tercer reinicio");
        await sim.Run(300, sim.Dead);
        Check(hub.Cut is { Ours: true } && sim.Notices.Count == 0, "avisó durante el reinicio");
        restart.SetResult(new(true, TimeSpan.FromMinutes(5), "El módem se reinició, pero internet todavía no volvió."));
        await restarting;
        await sim.Run(120, sim.Dead);
        Check(hub.Cut is { Ours: false }, "sigue figurando como reinicio");
        Equal(start, string.Join("; ", sim.Notices), "sigue cortada después del reinicio");
        await sim.Run(60, () => sim.Good());

        Equal("45 segundos,1 minuto,2 minutos,59 minutos,1 hora,1 hora y 1 minuto,2 horas y 30 minutos", string.Join(",",
            new[] { 45, 61, 100, 3540, 3590, 3660, 9000 }.Select(s => Format.Long(TimeSpan.FromSeconds(s)))), "duraciones");
    });

    static void T_Hub_TimeToMeasure()
    {
        // Minuto a minuto durante dos meses, con la compu prendida de una hora a otra.
        static List<DateTime> Days(int perDay, int from, int to)
        {
            var found = new List<DateTime>();
            for (var now = Dawn; now < Dawn.AddDays(60); now = now.AddMinutes(1))
                if (now.Hour >= from && now.Hour < to && Hub.TimeToMeasure(now, from == 0 ? Dawn : now.Date.AddHours(from), found.LastOrDefault(), perDay, false, false, false, false)) found.Add(now);
            return found;
        }
        var always = Days(2, 0, 24);
        Equal((120, 240, 0), (always.Count, Days(4, 0, 24).Count, Days(0, 0, 24).Count), "2, 4 y 0 por día durante 60 días");
        Check(always.GroupBy(t => t.Date).All(d => d.Count() == 2), "algún día no midió dos veces");
        Check(always.Zip(always.Skip(1), (a, b) => b - a).All(t => t >= TimeSpan.FromHours(3)), "dos muy seguidas");
        Check(always.Select(t => t.Hour).Distinct().Count() > 20, "siempre en las mismas horas");
        var office = Days(2, 9, 18);
        Check(office.Select(t => t.Date).Distinct().Count() == 60, "algún día de 9 a 18 no midió");
        Check(office.All(t => t.TimeOfDay >= TimeSpan.FromHours(9) + Min(5)), "midió en los primeros 5 minutos");
        Check(office.Where(t => t.Hour == 9).Select(t => t.Minute / 10).Distinct().Count() >= 5, "siempre a la misma hora después de prenderla");

        var due = always[10];
        bool Time(DateTime? awake = null, DateTime last = default, bool busy = false, bool cut = false, bool callMode = false, bool metered = false) =>
            Hub.TimeToMeasure(due, awake ?? Dawn, last, 2, busy, cut, callMode, metered);
        Check(Time() && Time(last: due.AddHours(5)), "tocaba medir (la segunda, con el reloj que atrasó)");
        Check(!Time(awake: due.AddMinutes(-4)), "recién prendida");
        Check(!Time(last: due.AddMinutes(-30)), "recién medida");
        Check(!Time(busy: true) && !Time(cut: true) && !Time(callMode: true) && !Time(metered: true), "ocupada, cortada, en modo llamada o con datos medidos");
    }

    static Task T_Hub_MeasuresAlone() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        sim.At = Dawn;
        hub.Start();
        var away = false;
        async Task Hours(double hours, Tick tick)
        {
            for (var end = sim.At.AddHours(hours); sim.At < end; sim.At = sim.At.AddSeconds(30))
            {
                tick = tick with { At = sim.At };
                hub.OnTick(tick, hub.Now, sim.Link, [tick with { At = sim.At.AddSeconds(-5) }, tick], away);
                await Idle();
            }
        }
        sim.Metered = true;
        await Hours(12, sim.Good());
        Check(sim.Count("medida") > 0 && sim.Count("medir") == 0, "midió con datos medidos");
        sim.Metered = false;
        await Hours(1, sim.Good(pc: 9));
        await Hours(11, sim.Good() with { Home = new(1, 6) });
        Equal(0, sim.Count("medir"), "midió con la línea en uso");
        away = true;
        await Hours(24, sim.Good());
        Equal(0, sim.Count("medir"), "midió en otra red");
        away = false;

        sim.Speed = _ => throw new IOException("no hay caso");
        await Hours(24, sim.Good());
        Equal(2, sim.Count("medir liviana sola"), "una que falla no se repite hasta el próximo tramo");
        Equal(null, hub.SpeedNote, "nota");
        hub.Settings.AutoTests = 0;
        await Hours(24, sim.Good());
        Equal(2, sim.Count("medir"), "midió estando apagado");
        // El reloj se atrasó: la última que salió bien quedó en el futuro.
        (hub.Settings.AutoTests, hub.Last) = (2, new(sim.At.AddDays(400), 180, 17, 12, 30, 60, 2, 0, 27, true));
        await Hours(24, sim.Good());
        Equal(4, sim.Count("medir liviana sola"), "con el reloj atrasado insiste a cada rato");
    });

    // Windows puede tardar en decir si la conexión es de datos medidos: dos preguntas cruzadas no miden dos veces.
    static Task T_Hub_SlowAnswersMeasureOnce() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        sim.At = Dawn;
        hub.Start();
        using ManualResetEventSlim first = new(), second = new();
        var asked = 0;
        hub.Metered = () => { (Interlocked.Increment(ref asked) == 1 ? first : second).Wait(); return false; };
        for (var end = sim.At.AddDays(1); Volatile.Read(ref asked) < 2 && sim.At < end; sim.At = sim.At.AddSeconds(30))
        {
            hub.OnTick(sim.Good(), hub.Now, sim.Link, [sim.Good() with { At = sim.At.AddSeconds(-5) }, sim.Good()]);
            await Idle();
        }
        sim.At = sim.At.AddMinutes(1);
        first.Set();
        await Until(() => sim.Count("medir liviana sola") == 1 && !hub.Busy, "la primera medición");
        second.Set();
        await Task.Delay(100);
        await Until(() => !hub.Busy, "terminar");
        Equal(1, sim.Count("medir"), "mediciones");
    });

    static Task T_Hub_CallModeAndWifi() => OnHubThread(async sim =>
    {
        var hub = sim.Hub;
        hub.Start();
        void Look(Link? link, double seconds = 10)
        {
            sim.At = sim.At.AddSeconds(seconds);
            hub.OnTick(sim.Good(), hub.Now, link, [sim.Good()]);
        }
        Look(sim.Link);
        await Until(() => hub.Wifi?.Rssi == -40, "la señal");
        for (var i = 0; i < 4; i++) Look(sim.Link, 2);
        await Task.Delay(50);
        Equal(1, sim.Count("wifi"), "más de una vez cada 10 segundos");
        Look(null);
        await Until(() => hub.Wifi == null, "sin Wi-Fi no hay señal");

        hub.SetCallMode(true);
        await Until(() => hub.CallMode, "el modo llamada");
        sim.CallMode = sim.CallModeWorks = false;   // Windows lo apagó: la placa se desconectó
        Look(null);
        await Until(() => !hub.CallMode, "decir la verdad");
        sim.CallModeWorks = true;
        Look(sim.Link);
        await Until(() => hub.CallMode, "pedirlo de nuevo cuando hay Wi-Fi");
        hub.SetCallMode(false);
        await Until(() => !hub.CallMode, "apagarlo");

        // Si no se pudo prender, tampoco se prende más tarde.
        sim.CallModeWorks = false;
        await Idle();
        var answered = false;
        hub.Changed += () => answered = true;
        hub.SetCallMode(true);
        await Until(() => answered, "la respuesta");
        sim.CallModeWorks = true;
        Look(sim.Link);
        await Task.Delay(50);
        Equal((false, false), (hub.CallMode, sim.CallMode), "se prendió solo");
    });

    static Task T_Hub_TweaksProgramsAndStartup() => OnHubThread(async sim =>
    {
        using var pc = new FakePc();
        var hub = sim.Hub;
        hub.Start();
        await hub.LoadTweaks();
        var first = hub.Tweaks;
        Equal(6, first!.Count, "mejoras");
        await hub.LoadTweaks();
        Check(ReferenceEquals(first, hub.Tweaks), "releyó antes del minuto");
        sim.At = sim.At.AddMinutes(1);
        await hub.LoadTweaks();
        Check(!ReferenceEquals(first, hub.Tweaks), "no releyó al minuto");
        await hub.Apply("energia");
        Equal("Listo, quedó como estaba antes.", await hub.Undo("energia"), "deshacer");
        Equal(TweakState.CanImprove, hub.Tweaks!.Single(t => t.Id == "energia").State, "relee después de deshacer");

        await hub.LoadPrograms();
        await hub.LoadPrograms();
        Equal(("chrome", 1), (hub.Programs!.Single().Program, sim.Count("programas")), "programas");
        sim.At = sim.At.AddMinutes(5);
        hub.TopPrograms = _ => Task.FromResult<IReadOnlyList<(string, double)>>([]);
        await hub.LoadPrograms();
        hub.TopPrograms = _ => Task.FromResult<IReadOnlyList<(string, double)>>([("edge", 3)]);
        await hub.LoadPrograms();
        Equal("edge", hub.Programs!.Single().Program, "si no se pudo saber, se prueba de nuevo");

        Equal(false, hub.StartWithWindows, "apagado de fábrica");
        hub.StartWithWindows = true;
        Equal(($"\"{Environment.ProcessPath}\" --tray", true), (sim.Startup, hub.StartWithWindows), "prendido");
        sim.Startup = "\"C:\\otra carpeta\\HiperMegaRed.exe\" --tray";
        Equal(false, hub.StartWithWindows, "otra ruta");
        hub.StartWithWindows = false;
        Equal(null, sim.Startup, "apagado");
    });

    static Task T_Hub_StopsFast() => OnHubThread(async sim =>
    {
        new Settings { ModemReady = true }.Save();
        var hub = sim.Hub;
        hub.Start();
        sim.Modem.SlowPath = "/ad_restart_gateway.html";   // la sesión queda abierta mientras espera
        var restarting = hub.RestartModem();
        await Until(() => sim.Modem.OpenSessions == 1, "la sesión del módem");
        var clock = Stopwatch.StartNew();
        hub.Stop();
        Check(clock.ElapsedMilliseconds < 1500, $"tardó {clock.ElapsedMilliseconds} ms");
        Equal(0, sim.Modem.OpenSessions, "dejó la sesión abierta");
        await restarting;
        Check(hub is { Busy: false, Restart.Message: "Cancelado. No le mandé nada al módem." }, hub.Restart?.Message ?? "sin resultado");
        await hub.Measure(false);
        sim.Hub.Watch!.Process(sim.Good());
        await Idle();
        Equal((0, 0), (sim.Count("medir"), hub.Recent.Count), "siguió andando");
    });

    static Task T_Hub_StopsWhileMeasuring() => OnHubThread(async sim =>
    {
        var (hub, stopped) = (sim.Hub, false);
        hub.Start();
        sim.Speed = async ct => { try { await Task.Delay(-1, ct); } finally { stopped = true; } return null!; };
        var measure = hub.Measure(true);
        await Until(() => sim.Count("medir") == 1, "la medición");
        hub.Stop();
        Check(stopped, "no esperó a la medición");
        await measure;
        Check(!hub.Busy, "quedó midiendo");
    });

    static void T_Errors_KeepNothingPrivate()
    {
        static void Fail(Exception inner) { try { throw new IOException(@"C:\Users\Fulano\ajustes.json", inner); } catch (Exception e) { Errors.Log(e); } }
        string Text() => File.ReadAllText(DataFolder.File("errores.txt"));
        Fail(new UriFormatException("192.168.0.1"));
        var one = Text();
        Check(one.Contains("System.IO.IOException") && one.Contains("System.UriFormatException") && one.Contains("Fail"), one);
        Check(!one.Contains("Fulano") && !one.Contains("192.168") && !one.Contains(".cs"), one);
        Fail(new UriFormatException("otra dirección"));
        Equal(one, Text(), "anotó dos veces lo mismo");
        DataFolder.Write("errores.txt", new string('a', 60_000));
        Fail(new TimeoutException());
        Equal((50_000, true), (Text().Length, Text()[^1000..].Contains("System.TimeoutException")), "largo y última falla");
    }

    static void T_Tray_TextFits()
    {
        Equal("Tu internet anda bien", Tray.Clip("Tu internet anda bien"), "corto");
        Equal((127, '…'), (Tray.Clip(new string('a', 300)).Length, Tray.Clip(new string('a', 300))[^1]), "largo");
    }
}
