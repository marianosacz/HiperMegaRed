using System.ComponentModel;
using System.IO;
using System.Net;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HiperMegaRed;

// Lo que comparten la bandeja y la ventana. Se crea en el hilo de la interfaz, y ahí cambia y avisa.
// Sin Start() no toca la red ni la PC: las propiedades se llenan a mano y --render arma cualquier estado.
sealed class Hub
{
    public Settings Settings { get; set; } = new();

    // Vigía
    public Diagnosis Now { get; set; } = Judge.Diagnose([], null, new(), false);
    public Link? Link { get; set; }
    public WifiInfo? Wifi { get; set; }
    public IReadOnlyList<Tick> Recent { get; set; } = [];        // últimos 15 minutos
    public Outage? Cut { get; set; }                             // corte en curso; null = hay internet

    // Medición
    public SpeedResult? Last { get; set; }
    public SpeedProgress? Measuring { get; set; }                // null = no se está midiendo
    public string? SpeedNote { get; set; }                       // por qué no se pudo medir la última vez

    // Reinicio
    public RestartStage? Restarting { get; set; }                // null = no hay un reinicio en marcha
    public DateTime RestartSince { get; set; }
    public RestartResult? Restart { get; set; }                  // el último, hasta que la persona lo cierra
    public double LossBefore { get; set; } = double.NaN;         // % que se perdía antes de reiniciar
    public SpeedResult? SpeedBefore { get; set; }

    // Módem
    public bool HasLogin { get; set; }
    public ModemInfo? Modem { get; set; }
    public string? ModemNote { get; set; }                       // por qué no se pudo leer
    public bool ReadingModem { get; set; }

    // Mejoras
    public IReadOnlyList<Tweak>? Tweaks { get; set; }            // null = todavía no se miraron
    public string? Applying { get; set; }                        // Id de la mejora en marcha
    public bool CallMode { get; set; }

    public IReadOnlyList<(string Program, double MegaBytes)>? Programs { get; set; }   // de esta compu, últimas 24 horas

    public bool NotHome { get; set; }                            // en otra red que la de la casa

    public bool Busy => Measuring != null || Restarting != null || Applying != null;
    public double Loss => Judge.NetLoss(Recent);                 // % en los últimos 5 minutos; NaN = todavía no hay datos suficientes

    public event Action? Changed;
    internal event Action<string, string>? Notice;               // título y texto de un aviso para la bandeja

    // MS: 2026-12-22: lo que toca la red, el módem o Windows pasa por estos campos, para que las pruebas pongan los suyos.
    internal Func<DateTime> Clock = () => DateTime.Now;
    internal Action<Watch> RunWatch = watch => watch.Start();
    internal Func<Link?> CurrentLink = Net.Current;
    internal Func<IPAddress, string> MacOf = Net.Mac;
    internal Func<Link, WifiInfo?> WifiOf = Net.Wifi;
    internal Func<bool> Metered = Net.Metered, ReadCallMode = () => Net.CallMode;
    internal Func<bool, bool> WriteCallMode = Net.SetCallMode;
    internal Func<TimeSpan, Task<IReadOnlyList<(string Program, double MegaBytes)>>> TopPrograms = Net.TopPrograms;
    internal Func<bool, bool, IProgress<SpeedProgress>?, CancellationToken, Uri?, Task<SpeedResult>> RunSpeed = SpeedTest.Run;
    internal Func<(string User, string Password)?> LoadLogin = ModemLogin.Load;
    internal Action<string, string> SaveLogin = ModemLogin.Save;
    internal Action DeleteLogin = ModemLogin.Delete;
    internal Func<IPAddress, string, string, Modem> Connect = (gateway, user, password) => new(gateway, user, password);
    internal Func<Modem, IPAddress, IProgress<RestartStage>?, CancellationToken, Task<RestartResult>> RunRestart = ModemRestart.Run;
    internal TimeSpan Settle = TimeSpan.FromSeconds(15);         // lo que se le da a la línea entre un reinicio y la medición
    internal Func<string?> ReadStartup = () => Registry.GetValue(@"HKEY_CURRENT_USER\" + RunKey, RunName, null) as string;
    internal Action<string?> WriteStartup = WriteRunKey;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "HiperMegaRed";
    const string NoNetwork = "Esta compu no está conectada a ninguna red. Conectate a la de tu casa y probá de nuevo.";

    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly CancellationTokenSource _stop = new();
    readonly List<Task> _running = [];
    bool _on;

    internal Watch? Watch { get; private set; }

    int _notifying;
    public void Notify()                                         // varios cambios seguidos, un solo aviso
    {
        if (Interlocked.Exchange(ref _notifying, 1) == 1) return;
        _ui.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _notifying = 0;
            Changed?.Invoke();
        });
    }

    public void Start()
    {
        if (_on) return;
        _on = true;
        Errors.Safe(() => Settings = Settings.Load());
        Errors.Safe(() => Last = History.Speeds(DateTime.MinValue).LastOrDefault());
        // MS: 2026-12-22: ModemReady se apaga cuando el módem rechaza la clave: guardada pero rechazada es como no tenerla.
        Errors.Safe(() => HasLogin = Settings.ModemReady && LoadLogin() != null);
        if (!HasLogin) Settings.ModemMac = "";   // sin clave no hay qué olvidar: no puede quedar atado a un módem
        _awake = Clock();

        // El vigía avisa desde otro hilo: se copia lo de esa pasada y se sigue en el de la interfaz.
        var watch = Watch = new Watch(Settings);
        watch.Ticked += tick =>
        {
            var (now, link, recent, notHome) = (watch.Now, watch.Link, watch.Recent, watch.NotHome);
            _ui.BeginInvoke(() => OnTick(tick, now, link, recent, notHome));
        };
        watch.Cut += (cut, over) => _ui.BeginInvoke(() => OnCut(cut, over));
        RunWatch(watch);
        Notify();
    }

    // Frena todo. A lo que está en marcha lo espera un momento, sobre todo para cerrar la sesión del módem.
    internal void Stop()
    {
        if (!_on) return;
        _on = false;
        _stop.Cancel();
        Watch!.Dispose();
        try { Task.WaitAll([.. _running], TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
    }

    public void SetVisible(bool visible)                         // con la ventana a la vista el vigía mira más seguido
    {
        if (_on) Watch!.Fast = visible;
    }

    public void SaveSettings()
    {
        if (!_on) return;
        Errors.Safe(Settings.Save);
        Notify();
    }

    // Fuera del hilo de la interfaz, y Stop lo espera.
    Task<T> Away<T>(Func<Task<T>> work)
    {
        var task = Task.Run(work);
        _running.RemoveAll(t => t.IsCompleted);
        _running.Add(task);
        return task;
    }

    bool Older(DateTime at, double minutes) => (Clock() - at).Duration() >= TimeSpan.FromMinutes(minutes);

    // ---------- Cada pasada del vigía ----------

    DateTime _awake, _peeked, _asked;   // desde cuándo está prendida la compu; última vez que se miró el Wi-Fi y si toca medir
    bool _peeking, _told;               // _told: del corte en curso ya se avisó

    internal void OnTick(Tick tick, Diagnosis now, Link? link, IReadOnlyList<Tick> recent, bool notHome = false)
    {
        if (!_on) return;
        // La velocidad de la casa no dice nada de otra red, ni al revés.
        if (notHome != NotHome) Errors.Safe(() => Last = notHome ? null : History.Speeds(DateTime.MinValue).LastOrDefault());
        NotHome = notHome;
        if (Recent.Count > 0 && CutDetector.Slept(Recent[^1], tick)) _awake = tick.At;
        (Now, Link, Recent) = (now, link, recent);
        if (SpeedNote != null && SpeedNote == _obstacle && Obstacle() == null) SpeedNote = null;   // ya se puede medir

        if (!_told && Settings.NotifyCuts && Restarting == null && Cut is { Ours: false } cut
            && !CutDetector.Online(tick) && tick.At - cut.Start >= TimeSpan.FromSeconds(20))
        {
            _told = true;
            Notice?.Invoke(now.Title, now.Detail);
        }
        if ((tick.At - _peeked).Duration() >= TimeSpan.FromSeconds(10))
        {
            _peeked = tick.At;
            _ = Peek(link);
        }
        if ((tick.At - _asked).Duration() >= TimeSpan.FromMinutes(1))
        {
            _asked = tick.At;
            _ = MeasureIfDue();
        }
        Notify();
    }

    void OnCut(Outage cut, bool over)
    {
        if (!_on) return;
        Cut = over ? null : cut;
        // Un corte también se cierra al dormir la compu o al cambiar de red, y eso no quiere decir que internet haya vuelto.
        if (over && _told && Settings.NotifyCuts && !cut.AtLeast) Notice?.Invoke("Volvió internet", $"Estuvo cortada {Format.Long(cut.End - cut.Start)}.");
        if (over) _told = false;
        Notify();
    }

    // Windows puede tardar en contestar: mientras no lo haga, no se le vuelve a preguntar.
    async Task Peek(Link? link)
    {
        if (_peeking) return;
        _peeking = true;
        try { (Wifi, CallMode) = await Task.Run(() => (link is { Wifi: true } ? WifiOf(link) : null, SyncCallMode())); }
        finally { _peeking = false; }
        Notify();
    }

    // ---------- Modo llamada ----------

    readonly Lock _callGate = new();
    volatile bool _wantCallMode;

    // Lo deja como lo quiere la persona y devuelve cómo quedó. Windows lo apaga solo si la placa se desconecta.
    bool SyncCallMode()
    {
        lock (_callGate)
        {
            if (ReadCallMode() != _wantCallMode) WriteCallMode(_wantCallMode);
            return ReadCallMode();
        }
    }

    public async void SetCallMode(bool on)
    {
        if (!_on) return;
        _wantCallMode = on;
        CallMode = await Task.Run(SyncCallMode);
        if (on && !CallMode) _wantCallMode = false;   // no se pudo, por ejemplo con cable: que no se prenda solo más tarde
        Notify();
    }

    // ---------- Medición ----------

    CancellationTokenSource? _cancel;
    Task _speed = Task.CompletedTask;
    string? _obstacle;
    DateTime _tried, _measured;   // última automática, haya salido bien o no; cuándo terminó la última

    public async Task Measure(bool auto)
    {
        if (!_on || Busy) return;
        var before = SpeedNote;
        if (Obstacle() is { } why)
        {
            if (!auto) SpeedNote = _obstacle = why;
            Notify();
            return;
        }
        if (auto) _tried = Clock();
        var ((home, pc), notHome) = (InUse(), NotHome);
        (Measuring, SpeedNote) = (new(SpeedStage.Idle, 0, 0, -1), null);
        Notify();
        using var cancel = _cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var progress = new Progress<SpeedProgress>(p =>
        {
            if (Measuring != null) Measuring = p;
            Notify();
        });
        try
        {
            var run = Away(async () =>
            {
                var result = await RunSpeed(auto, auto, progress, cancel.Token, null);
                var line = new Rates(result.Down, result.Up);
                result = result with { InUse = Most(Judge.Outside(home, line), Judge.Outside(pc, line, true)), WifiMbps = CurrentLink() is { Wifi: true } link ? link.Mbps : 0 };
                if (!notHome) Errors.Safe(() => History.Add(result));
                return result;
            });
            _speed = run;
            Last = await run;
        }
        catch (OperationCanceledException) { SpeedNote = before; }
        catch (Exception e)
        {
            var note = "No pude medir la velocidad. Probá de nuevo en un rato.";
            if (e is SpeedBlockedException blocked)
            {
                Settings.SpeedBlockedUntil = blocked.Until;
                SaveSettings();
                note = _obstacle = e.Message;
            }
            else if (e is IOException) note = e.Message;
            else Errors.Log(e);
            SpeedNote = auto ? before : note;
        }
        (Measuring, _cancel, _measured) = (null, null, Clock());
        Notify();
    }

    public void CancelMeasure() => _cancel?.Cancel();

    // Por qué ahora no se puede medir; null = se puede.
    string? Obstacle()
    {
        if (Recent is [.., { Link: false }]) return "No estás conectado a ninguna red. Vas a poder medir cuando te conectes.";
        if (Cut != null) return "Internet está cortada. Vas a poder medir cuando vuelva.";
        return Blocked;
    }

    // El servidor pidió esperar. Nunca es por más de un día: si falta más que eso, lo que está mal es el reloj.
    internal string? Blocked => Settings.SpeedBlockedUntil is { } until && until > Clock() && until - Clock() <= TimeSpan.FromDays(1)
        ? new SpeedBlockedException(until).Message : null;

    async Task MeasureIfDue()
    {
        var (home, pc) = InUse();
        // Con el reloj atrasado, la última medición guardada queda en el futuro: no puede tapar a la que se acaba de intentar.
        // MS: 2026-12-23: la hora se mira en cada cuenta: con la de antes de preguntarle a Windows, dos preguntas cruzadas medían dos veces.
        bool Due(bool metered) => Clock() is var now && TimeToMeasure(now, _awake, Last is { } last && last.At > _tried && last.At <= now ? last.At : _tried, Settings.AutoTests,
            Busy || NotHome || Most(home, pc).Much, Cut != null || !CutDetector.Online(Recent[^1]), CallMode, metered);
        if (Due(false) && Due(await Task.Run(Metered))) await Measure(true);
    }

    // Lo que ya usa la casa, según el módem (una muestra por minuto) y según esta compu.
    (Rates Home, Rates Pc) InUse()
    {
        // MS: 2026-12-22: cada muestra promedia desde la anterior: la primera después de una medición todavía trae lo que gastó esa.
        var clean = Recent.Where(t => t.At > _measured).ToArray();
        return (clean.Where(t => t.Home != null).Skip(1).LastOrDefault().Home ?? default, clean.Skip(1).LastOrDefault().Pc);
    }

    // Lo mayor de cada uno, si es mucho.
    static Rates Most(Rates a, Rates b) => new Rates(Math.Max(a.Down, b.Down), Math.Max(a.Up, b.Up)) is { Much: true } used ? used : default;

    // MS: 2026-12-22: el día se parte en tantos tramos como mediciones, y en cada uno se mide una vez, a una hora al azar.
    // Si a esa hora la compu estaba apagada, se mide entre 5 minutos y una hora después de prenderla. El azar sale del
    // propio tramo: la cuenta da siempre lo mismo y no hay que guardar nada. last sin valor = nunca se midió.
    internal static bool TimeToMeasure(DateTime now, DateTime awake, DateTime last, int perDay, bool busy, bool cut, bool callMode, bool metered)
    {
        if (perDay <= 0 || busy || cut || callMode || metered) return false;
        var part = TimeSpan.FromHours(24.0 / perDay);
        var start = now.Date + part * Math.Floor(now.TimeOfDay / part);
        if (last <= now && (last >= start || now - last < part / 4)) return false;
        var dice = new Random(start.GetHashCode());
        return now >= start + part * dice.NextDouble() && now - awake >= TimeSpan.FromMinutes(5 + 55 * dice.NextDouble());
    }

    // ---------- Módem ----------

    // MS: 2026-12-22: no se sabe si el módem bloquea después de varios intentos: una clave rechazada no se usa más hasta que la persona
    // la cambie. Si la cambió mientras tanto, la que está guardada ya es otra, que anduvo.
    void DropLogin((string User, string Password)? used)
    {
        if (LoadLogin() != used) return;
        (HasLogin, ModemNote, Settings.ModemReady, Settings.ModemMac) = (false, ModemException.BadLogin, false, "");
        SaveSettings();
    }

    // MS: 2026-12-22: la clave es de un módem. En otra casa puede haber uno igual: no hay que mandársela, ni descartarla porque la
    // rechace. testing = la persona la acaba de escribir para el que tiene adelante.
    IPAddress Gateway(bool testing = false)
    {
        var gateway = (CurrentLink() ?? throw new ModemException(NoNetwork)).Gateway;
        if (!testing && Settings.ModemMac != "" && MacOf(gateway) is { Length: > 0 } mac && mac != Settings.ModemMac)
            throw new ModemException("Este no es el módem de tu casa, así que no le mandé la clave. Si te lo cambiaron, tocá Olvidar en Ajustes y poné la clave del nuevo.");
        return gateway;
    }

    public async Task RestartModem()                             // la confirmación ya la pidió la ventana
    {
        if (!_on || Busy) return;
        var (last, hasLogin) = (Last, HasLogin);
        (Restart, Restarting, RestartSince, LossBefore, SpeedBefore) = (null, RestartStage.Sending, Clock(), Loss, last);
        Watch!.ModemRestarting = true;
        Notify();
        var online = false;
        var progress = new Progress<RestartStage>(stage =>
        {
            if (Restarting != null) Restarting = stage;
            online = stage == RestartStage.InternetBack;
            Notify();
        });
        RestartResult result;
        (string User, string Password)? used = null;
        try
        {
            result = await Away(async () =>
            {
                if (!hasLogin || (used = LoadLogin()) is not { } login) throw new ModemException("Para reiniciarlo desde acá hace falta la clave del módem.");
                var gateway = Gateway();
                using var modem = Connect(gateway, login.User, login.Password);
                return await RunRestart(modem, gateway, progress, _stop.Token);
            });
        }
        catch (ModemException e) { result = new(false, default, e.Message); }
        catch (Exception e)
        {
            Errors.Log(e);
            result = new(false, Clock() - RestartSince, "Algo falló y no pude seguir el reinicio. Fijate en las luces del módem si se está reiniciando.");
        }
        Watch.ModemRestarting = false;
        (Restart, Restarting) = (result, null);
        if (result.Restarted || result.Message == ModemRestart.NotBack)   // apagarse y no haber vuelto todavía también es un reinicio
        {
            Settings.LastRestart = Clock();
            if (online && !result.Slept) Settings.RestartSeconds = result.Elapsed.TotalSeconds;
            SaveSettings();
        }
        else if (result.Message == ModemException.BadLogin) DropLogin(used);
        Notify();

        if (!result.Restarted || !online) return;
        await Task.Delay(Settle, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        // Completa y con el motivo a la vista si falla: la persona quiere saber si mejoró. Salvo que en ese rato ya haya medido ella.
        if (Last == last) await Measure(false);
    }

    public void DismissRestart()
    {
        if (!_on || Restarting != null) return;
        (Restart, LossBefore, SpeedBefore) = (null, double.NaN, null);
        Notify();
    }

    Task<(ModemInfo Info, string Mac)> Read(string user, string password, bool testing = false) => Away(async () =>
    {
        var gateway = Gateway(testing);
        using var modem = Connect(gateway, user, password);
        return (await modem.Read(_stop.Token), MacOf(gateway));
    });

    static string Explain(Exception e)
    {
        if (e is ModemException) return e.Message;
        if (e is not OperationCanceledException) Errors.Log(e);
        return "No pude leer el módem. Probá de nuevo en un rato.";
    }

    // Prueba la clave y, si anda, la guarda.
    public async Task<(bool Ok, string Message)> TestModem(string user, string password)
    {
        if (!_on) return default;
        if (Restarting != null) return (false, "El módem se está reiniciando. Probá cuando vuelva internet.");
        try
        {
            var (info, mac) = await Read(user, password, true);
            SaveLogin(user, password);
            (Modem, ModemNote, HasLogin, Settings.ModemReady, Settings.ModemMac) = (info, null, true, true, mac);
            SaveSettings();
            return (true, "La clave anda y quedó guardada.");
        }
        catch (Win32Exception) { return (false, "La clave anda, pero Windows no me dejó guardarla. Probá de nuevo."); }
        catch (Exception e) { return (false, Explain(e)); }
    }

    public void ForgetModem()
    {
        if (!_on) return;
        Errors.Safe(DeleteLogin);
        (HasLogin, Modem, ModemNote, Settings.ModemReady, Settings.ModemMac) = (false, null, null, false, "");
        SaveSettings();
    }

    Task _modemRead = Task.CompletedTask;

    // Quien llega con una lectura en marcha espera esa misma.
    public Task ReadModem() => _modemRead.IsCompleted ? _modemRead = ReadModemNow() : _modemRead;

    async Task ReadModemNow()
    {
        if (!_on || !HasLogin || ReadingModem || Restarting != null) return;
        // Lo leído antes de reiniciarlo ya no vale.
        if (ModemNote == null && Modem != null && !Older(Modem.At, 5) && !(Modem.At < Settings.LastRestart)) return;
        ReadingModem = true;
        Notify();
        (string User, string Password)? used = null;
        try
        {
            if ((used = LoadLogin()) is { } login) (Modem, ModemNote) = ((await Read(login.User, login.Password)).Info, null);
            else HasLogin = false;
        }
        catch (ModemException e) when (e.Message == ModemException.BadLogin) { DropLogin(used); }
        catch (Exception e) { ModemNote = Explain(e); }
        ReadingModem = false;
        Notify();
    }

    // ---------- Mejoras ----------

    DateTime _tweaksAt, _programsAt;
    int _reading;

    public async Task LoadTweaks()
    {
        if (!_on || Applying != null || !Older(_tweaksAt, 1)) return;
        _tweaksAt = Clock();
        await Task.WhenAny(_speed);   // con la línea llena, cualquier DNS parece lento
        await ReadTweaks();
    }

    async Task ReadTweaks()
    {
        _tweaksAt = Clock();
        var turn = ++_reading;
        var found = await Away(() => HiperMegaRed.Tweaks.Read(_stop.Token));
        if (turn == _reading) Tweaks = found;   // si no, esta empezó antes de un cambio y terminó después
        Notify();
    }

    public Task<string> Apply(string id) => Change(id, HiperMegaRed.Tweaks.Apply);
    public Task<string> Undo(string id) => Change(id, HiperMegaRed.Tweaks.Undo);

    async Task<string> Change(string id, Func<string, CancellationToken, Task<string>> action)
    {
        if (!_on || Busy) return "";
        Applying = id;
        Notify();
        try
        {
            var message = await Away(() => action(id, _stop.Token));
            await ReadTweaks();
            return message;
        }
        catch (OperationCanceledException) { return ""; }
        finally
        {
            Applying = null;
            Notify();
        }
    }

    public async Task LoadPrograms()
    {
        if (!_on || !Older(_programsAt, 5)) return;
        _programsAt = Clock();
        Programs = await Task.Run(() => TopPrograms(TimeSpan.FromHours(24)));
        if (Programs.Count == 0) _programsAt = default;   // no se pudo saber: la próxima vez se prueba de nuevo
        Notify();
    }

    // ---------- Iniciar con Windows ----------

    static string StartupCommand => $"\"{Environment.ProcessPath}\" --tray";
    bool _startup;

    public bool StartWithWindows
    {
        get => _on ? StartupCommand.Equals(ReadStartup(), StringComparison.OrdinalIgnoreCase) : _startup;
        set
        {
            if (!_on) { _startup = value; return; }
            Errors.Safe(() => WriteStartup(value ? StartupCommand : null));
            Notify();
        }
    }

    static void WriteRunKey(string? command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (command == null) key.DeleteValue(RunName, false);
        else key.SetValue(RunName, command);
    }
}
