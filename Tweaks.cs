using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace HiperMegaRed;

// Static4 / Static6 vacíos = DNS automático. PerNetwork = elegido a mano en las propiedades de esa red Wi-Fi.
sealed record DnsState(int Index, IPAddress[] Static4, IPAddress[] Static6, IPAddress[] Effective, bool PerNetwork);
sealed record PowerState(Guid Scheme, uint Ac, uint Dc);

static class Tweaks
{
    // MS: 2026-12-22: todo lo que toca la PC pasa por estos campos, para que las pruebas nunca cambien nada de verdad.
    internal static Func<Link?> CurrentLink = Net.Current;
    internal static Func<Link, WifiInfo?> WifiOf = Net.Wifi;
    internal static Func<IPAddress, string, int, Task<double>> Query = Net.Dns;
    internal static Func<Guid, DnsState?> ReadDns = ReadDnsState;
    internal static Func<Guid?, PowerState?> ReadPower = ReadPowerState;   // null = plan activo
    internal static Func<string, string, Task<(int Code, string Output)>> Run = RunHidden;
    internal static Func<ProcessStartInfo, Task<int>> Elevate = RunElevated;

    // El ganador de la última medición: se aplica el mismo servidor que se le mostró a la persona.
    internal static (Guid Adapter, IPAddress Server)? Best;

    static readonly SemaphoreSlim Gate = new(1, 1);

    const string FileName = "cambios.json";
    const string BrokenFile = "No puedo leer los cambios guardados (cambios.json), así que no toco nada.";
    const string Nothing = "No se aplicó ningún cambio.";
    const string Undone = "Listo, quedó como estaba antes.";
    const string Slow = "Windows está tardando en terminar el cambio. Volvé a mirar en un minuto.";
    const string WifiPower = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1";
    const string PowerSaving = "12bbebe6-58d6-4636-95bb-3217ef867c1a";

    static readonly string[] Levels = ["disabled", "highlyrestricted", "restricted", "normal", "experimental"];

    static readonly string[] Sites = ["www.google.com", "www.youtube.com", "www.mercadolibre.com.ar", "www.whatsapp.com", "www.netflix.com", "www.wikipedia.org"];

    static readonly (string Name, IPAddress[] V4, IPAddress[] V6)[] Providers =
    [
        ("Cloudflare", Ips("1.1.1.1", "1.0.0.1"), Ips("2606:4700:4700::1111", "2606:4700:4700::1001")),
        ("Google", Ips("8.8.8.8", "8.8.4.4"), Ips("2001:4860:4860::8888", "2001:4860:4860::8844")),
        ("Quad9", Ips("9.9.9.9", "149.112.112.112"), Ips("2620:fe::fe", "2620:fe::9")),
    ];

    // Original de la persona, tal como estaba antes del primer cambio.
    sealed record DnsBefore(Guid Adapter, bool Auto4, string[] V4, bool Auto6, string[] V6);
    sealed record Changes(DnsBefore? Dns = null, PowerState? Power = null, string? Tuning = null);

    // ---------- Leer ----------

    public static async Task<IReadOnlyList<Tweak>> Read(CancellationToken ct)
    {
        Changes? saved = null;
        try { saved = Load(); } catch (Exception) { /* queda null = archivo roto */ }

        var link = Task.Run(() => CurrentLink());
        var system = Task.Run(ReadSystem);

        return await Task.WhenAll(
            Safe("dns", async () => await ReadDnsTweak(saved, await link, ct), ct),
            Safe("energia", () => Task.FromResult(ReadEnergy(saved)), ct),
            Safe("recepcion", async () => ReadTuning(saved, (await system).Tuning), ct),
            Safe("wifi", async () => ReadWifi(await link), ct),
            Safe("entrega", async () => ReadDelivery((await system).Delivery), ct),
            Safe("reparar", async () => ReadRepair(await link), ct));
    }

    static async Task<Tweak> Safe(string id, Func<Task<Tweak>> read, CancellationToken ct)
    {
        try { return await Task.Run(read).WaitAsync(TimeSpan.FromSeconds(11.5), ct); }
        catch (Exception e)
        {
            return Make(id, TweakState.Unavailable, e switch
            {
                TimeoutException => "Windows tardó demasiado en responder.",
                OperationCanceledException => "Se canceló la lectura.",
                _ => "Windows no dejó leer este dato.",
            });
        }
    }

    // Lo que se muestra mientras se mira la compu.
    public static IEnumerable<Tweak> Pending => from id in new[] { "dns", "energia", "recepcion", "wifi", "entrega", "reparar" } select Make(id, TweakState.Info, "");

    internal static Tweak Make(string id, TweakState state, string detail, string? button = null, bool canUndo = false)
    {
        var (title, why) = id switch
        {
            "dns" => ("Servidor DNS más rápido", "Las páginas empiezan a abrir un poco antes. No sube los megas de tu plan ni acelera las descargas."),
            "energia" => ("Wi-Fi sin ahorro de energía", "Evita demoras y cortes cuando la placa se duerme para ahorrar, a cambio de gastar un poco más de batería. No sube los megas de tu plan."),
            "recepcion" => ("Ajuste de recepción de Windows", "Si algo lo achicó, las descargas vuelven a poder usar toda la línea. No sube los megas de tu plan."),
            "wifi" => ("Señal del Wi-Fi", "Con buena señal hay menos cortes y demoras. No sube los megas de tu plan."),
            "entrega" => ("Actualizaciones compartidas", "Si tu compu le manda actualizaciones a desconocidos, ocupa tu subida. Evitarlo no sube los megas de tu plan."),
            _ => ("Reparar la conexión", "Puede destrabar páginas que no abren; corta internet unos segundos. No sube los megas de tu plan."),
        };
        // Solo el plan de energía se cambia sin permiso de administrador.
        return new(id, title, why, state, detail, button, button != null && id != "energia", canUndo);
    }

    static Tweak Applied(string id, string detail) => Make(id, TweakState.Applied, detail, "Deshacer", true);

    static async Task<Tweak> ReadDnsTweak(Changes? saved, Link? link, CancellationToken ct)
    {
        if (saved == null) return Make("dns", TweakState.Unavailable, BrokenFile);
        if (saved.Dns is { } before)
        {
            if (ReadDns(before.Adapter) is not { } was)
                return Make("dns", TweakState.Unavailable, "Cambiaste el DNS de otra placa de red. Conectala para poder deshacerlo.");
            if (!Same(was, before))
                return Applied("dns", was.Static4.Length > 0 && Provider(was.Static4[0]) is { } p
                    ? $"Ahora usás el DNS de {p.Name}."
                    : "Cambió desde que lo aplicaste. Deshacer vuelve a como estaba al principio.");
        }
        if (Adapter(link) is not { } adapter || ReadDns(adapter) is not { Effective.Length: > 0 } now)
            return Make("dns", TweakState.Unavailable, "No hay una red conectada.");
        if (now.PerNetwork)
            return Make("dns", TweakState.Info, "Elegiste el DNS a mano para esta red en Windows. No lo toco.");
        if (await Measure(Mine(now), ct) is not { } m)
            return Make("dns", TweakState.Unavailable, "No pude medir los servidores. Probá de nuevo más tarde.");

        Best = m.Winner == null ? null : (adapter, m.Winner);
        return m.Winner == null
            ? Make("dns", TweakState.Good, $"El tuyo contesta en {m.MineMs:0} ms. No vale la pena cambiarlo.")
            : Make("dns", TweakState.CanImprove, $"{Provider(m.Winner)!.Value.Name} contesta en {m.WinnerMs:0} ms; "
                + (m.MineMs >= 600 ? "el tuyo casi no contesta." : $"el tuyo, en {m.MineMs:0} ms."), "Cambiar");
    }

    static Tweak ReadEnergy(Changes? saved)
    {
        if (saved == null) return Make("energia", TweakState.Unavailable, BrokenFile);
        if (saved.Power is { } before && ReadPower(before.Scheme) is { } was && was != before)
            return Applied("energia", was is { Ac: 0, Dc: 0 }
                ? "La placa Wi-Fi queda siempre despierta."
                : "Cambió desde que lo aplicaste. Deshacer vuelve a como estaba al principio.");
        if (ReadPower(null) is not { } now)
            return Make("energia", TweakState.Unavailable, "Este equipo no deja ver el ahorro de energía del Wi-Fi.");
        return now is { Ac: 0, Dc: 0 }
            ? Make("energia", TweakState.Good, "La placa Wi-Fi ya trabaja a pleno.")
            : Make("energia", TweakState.CanImprove, now.Ac != 0 ? "La placa puede dormirse para ahorrar, incluso enchufada." : "La placa puede dormirse cuando usás batería.", "Aplicar");
    }

    static Tweak ReadTuning(Changes? saved, string? level)
    {
        if (saved == null) return Make("recepcion", TweakState.Unavailable, BrokenFile);
        if (level == null) return Make("recepcion", TweakState.Unavailable, "Windows no informó este ajuste.");
        if (saved.Tuning != null && saved.Tuning != level)
            return Applied("recepcion", level == "normal" ? "Está en el valor normal de Windows." : "Cambió desde que lo aplicaste. Deshacer vuelve a como estaba al principio.");
        return level == "normal"
            ? Make("recepcion", TweakState.Good, "Está en el valor normal de Windows.")
            : Make("recepcion", TweakState.CanImprove, "Alguien lo cambió y puede estar frenando las descargas.", "Aplicar");
    }

    static Tweak ReadWifi(Link? link)
    {
        if (link == null) return Make("wifi", TweakState.Unavailable, "No hay una red conectada.");
        if (!link.Wifi) return Make("wifi", TweakState.Info, "Estás conectado por cable: no hay señal para revisar.");
        if (WifiOf(link) is not { } w) return Make("wifi", TweakState.Unavailable, "Tu placa no informa la señal.");

        var slowBand = w.MHz < 4900;
        var signal = w.Rssi >= -60 ? "buena" : w.Rssi >= -70 ? "regular" : "floja";
        var band = w.MHz >= 5925 ? "6 GHz" : slowBand ? "2,4 GHz" : "5 GHz";
        var advice = w.Rssi < -70 ? "Acercate al módem o sacá lo que haya en el medio."
            : slowBand ? "Si ves la red de 5 GHz de tu módem, conectate a esa."
            : "No hay nada para tocar.";
        return Make("wifi", w.Rssi < -70 || slowBand ? TweakState.CanImprove : TweakState.Good, $"Señal {signal} en {band}. {advice}");
    }

    static Tweak ReadDelivery(string? mode) => mode switch
    {
        "CdnOnly" or "Simple" or "Bypass" => Make("entrega", TweakState.Good, "Tu compu no comparte actualizaciones con otras."),
        "Lan" => Make("entrega", TweakState.Good, "Solo comparte con compus de tu red: no gasta internet."),
        "Group" => Make("entrega", TweakState.Info, "Comparte con compus de tu mismo grupo o empresa."),
        "Internet" => Make("entrega", TweakState.CanImprove, "Comparte con compus de internet. Se apaga en Configuración, Windows Update, Opciones avanzadas, Optimización de entrega."),
        _ => Make("entrega", TweakState.Unavailable, "Windows no informó este ajuste."),
    };

    static Tweak ReadRepair(Link? link) => link == null
        ? Make("reparar", TweakState.Unavailable, "No encuentro la placa de red en uso.")
        : Make("reparar", TweakState.Info, "Usalo si las páginas no abren. Se corta internet unos segundos.", "Reparar");

    // ---------- Aplicar y deshacer ----------

    public static Task<string> Apply(string id, CancellationToken ct) => Locked(saved => id switch
    {
        "dns" => ApplyDns(saved, ct),
        "energia" => ApplyEnergy(saved),
        "recepcion" => ApplyTuning(saved),
        "reparar" => Repair(),
        _ => Task.FromResult("Esto no se puede cambiar desde acá."),
    }, ct);

    public static Task<string> Undo(string id, CancellationToken ct) => Locked(saved => id switch
    {
        "dns" => UndoDns(saved),
        "energia" => UndoEnergy(saved),
        "recepcion" => UndoTuning(saved),
        _ => Task.FromResult("No hay nada para deshacer."),
    }, ct);

    // Un cambio por vez: todos leen y escriben el mismo archivo. Una vez empezado no se cancela a mitad.
    static async Task<string> Locked(Func<Changes, Task<string>> action, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Changes saved;
            try { saved = Load(); }
            catch (Exception) { return $"{BrokenFile} {Nothing}"; }
            return await Task.Run(() => action(saved), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return "Algo falló y no pude completar el cambio. Revisá cómo quedó."; }
        finally { Gate.Release(); }
    }

    // MS: 2026-12-22: el original se guarda antes de tocar; si al releer nada cambió, se descarta lo recién guardado.
    // Salvo que el comando siga en marcha: el cambio puede aparecer después, y sin el original no se podría deshacer.
    static async Task<string> Change(Changes saved, Changes keep, Func<Task<string?>> command, Func<Task<bool>> done, Func<Task<bool>> untouched)
    {
        Store(keep);
        var error = await command();
        if (await done()) return "Aplicada.";
        if (keep != saved && error != Slow && await untouched()) Store(saved);
        return error ?? $"No quedó aplicada: Windows no aceptó el cambio. {Nothing}";
    }

    // El original se borra recién cuando se comprobó que volvió.
    static async Task<string> Restore(Changes without, Func<Task<string?>> command, Func<Task<bool>> done)
    {
        var error = await command();
        if (!await done()) return error ?? "No pude dejarlo como estaba. El valor original sigue guardado: probá de nuevo.";
        Store(without);
        return Undone;
    }

    static async Task<string> ApplyDns(Changes saved, CancellationToken ct)
    {
        if (Adapter(CurrentLink()) is not { } adapter || ReadDns(adapter) is not { Effective.Length: > 0 } now)
            return $"No encuentro una red conectada. {Nothing}";
        if (now.PerNetwork) return $"Elegiste el DNS a mano para esta red en Windows. {Nothing}";

        // Un original de otra placa solo se puede reemplazar si esa placa ya está como estaba.
        if (saved.Dns is { } old && old.Adapter != adapter)
        {
            if (ReadDns(old.Adapter) is not { } other || !Same(other, old))
                return $"Primero deshacé el cambio de DNS que hiciste en la otra placa. {Nothing}";
            saved = saved with { Dns = null };
        }

        var winner = Best is { } b && b.Adapter == adapter ? b.Server : (await Measure(Mine(now), ct))?.Winner;
        if (winner == null || Provider(winner) is not { } provider) return $"No hay un DNS que valga la pena. {Nothing}";

        // Con DNS IPv6 en la placa, Windows lo usa primero: si no se cambia también, no se nota nada.
        IPAddress[] v6 = now.Effective.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6) ? provider.V6 : [];

        var keep = saved with
        {
            Dns = saved.Dns ?? new DnsBefore(adapter,
                now.Static4.Length == 0, Texts(now.Static4, now.Effective, AddressFamily.InterNetwork),
                now.Static6.Length == 0, Texts(now.Static6, now.Effective, AddressFamily.InterNetworkV6)),
        };
        return await Change(saved, keep,
            () => AsAdmin(PowerShell(SetDns(now.Index, [.. provider.V4, .. v6]))),
            () => Task.FromResult(ReadDns(adapter) is { } x && Matches(x, provider.V4, v6)),
            () => Task.FromResult(ReadDns(adapter) is { } x && Matches(x, now.Static4, now.Static6)));
    }

    static async Task<string> UndoDns(Changes saved)
    {
        if (saved.Dns is not { } before) return "No hay nada para deshacer.";
        if (ReadDns(before.Adapter) is not { } now)
            return "La placa donde hiciste el cambio no está conectada. Conectala y probá de nuevo.";

        var (v4, v6) = Original(before);
        var script = $"Set-DnsClientServerAddress -InterfaceIndex {now.Index} -ResetServerAddresses";
        // Primero todo a automático y después solo lo que era fijo: así cada familia vuelve a como estaba.
        if (v4.Length + v6.Length > 0) script += "; " + SetDns(now.Index, [.. v4, .. v6]);

        return await Restore(saved with { Dns = null },
            () => AsAdmin(PowerShell(script)),
            () => Task.FromResult(ReadDns(before.Adapter) is { } x && Same(x, before)));
    }

    static async Task<string> ApplyEnergy(Changes saved)
    {
        if (ReadPower(null) is not { } now) return $"Este equipo no deja cambiar el ahorro del Wi-Fi. {Nothing}";
        if (now is { Ac: 0, Dc: 0 }) return "Ya estaba sin ahorro de energía. No cambié nada.";

        if (saved.Power is { } old && old.Scheme != now.Scheme)
        {
            // Un plan que ya no existe no tiene nada para deshacer.
            if (ReadPower(old.Scheme) is { } other && other != old) return $"Primero deshacé el cambio que hiciste en el otro plan de energía. {Nothing}";
            saved = saved with { Power = null };
        }
        return await Change(saved, saved with { Power = saved.Power ?? now },
            () => SetPower(now.Scheme, 0, 0),
            () => Task.FromResult(ReadPower(now.Scheme) is { Ac: 0, Dc: 0 }),
            () => Task.FromResult(ReadPower(now.Scheme) == now));
    }

    static async Task<string> UndoEnergy(Changes saved) => saved.Power is not { } before
        ? "No hay nada para deshacer."
        : await Restore(saved with { Power = null },
            () => SetPower(before.Scheme, before.Ac, before.Dc),
            () => Task.FromResult(ReadPower(before.Scheme) == before));

    static async Task<string?> SetPower(Guid scheme, uint ac, uint dc)
    {
        var exe = System32("powercfg.exe");
        var active = ReadPower(null)?.Scheme ?? scheme;
        await Run(exe, $"/setacvalueindex {scheme} {WifiPower} {PowerSaving} {ac}");
        await Run(exe, $"/setdcvalueindex {scheme} {WifiPower} {PowerSaving} {dc}");
        // Recién al reactivar el plan la placa toma el valor. Se reactiva el que la persona tiene puesto, no otro.
        await Run(exe, $"/setactive {active}");
        return null;
    }

    static async Task<string> ApplyTuning(Changes saved)
    {
        var level = (await ReadSystem()).Tuning;
        if (level == null) return $"Windows no informó este ajuste. {Nothing}";
        if (level == "normal") return "Ya estaba en el valor normal. No cambié nada.";
        return await Change(saved, saved with { Tuning = saved.Tuning ?? level },
            () => AsAdmin(Netsh("normal")),
            async () => (await ReadSystem()).Tuning == "normal",
            async () => (await ReadSystem()).Tuning == level);
    }

    static async Task<string> UndoTuning(Changes saved) => saved.Tuning is not { } before
        ? "No hay nada para deshacer."
        : await Restore(saved with { Tuning = null },
            () => AsAdmin(Netsh(before)),
            async () => (await ReadSystem()).Tuning == before);

    static async Task<string> Repair()
    {
        if (CurrentLink() is not { } link) return "No encuentro la placa de red en uso. No se hizo nada.";
        var ipconfig = System32("ipconfig.exe");
        // MS: 2026-12-22: el nombre de la placa lo puede editar cualquiera, así que al comando elevado va solo el número.
        // Sin nombre, "ipconfig /renew" tocaría todas las placas: por eso se corta si no aparece.
        var (error, code) = await Admin(PowerShell(
            $"& '{ipconfig}' /flushdns; $n=(Get-NetAdapter -InterfaceIndex {link.Index}).Name; if(-not $n){{exit 2}}; & '{ipconfig}' /renew $n; exit $LASTEXITCODE"));
        return error ?? (code == 0
            ? "Listo: limpié la memoria de direcciones y renové la conexión."
            : "No pude confirmar que la conexión se haya renovado. Si seguís sin internet, reiniciá la compu.");
    }

    // ---------- Medición de DNS ----------

    // Winner = null cuando ningún candidato le gana al de la persona por 20 ms y 30 %.
    static async Task<(double MineMs, IPAddress? Winner, double WinnerMs)?> Measure(IPAddress mine, CancellationToken ct)
    {
        IPAddress[] servers = [mine, .. Providers.Select(p => p.V4[0]).Where(a => !a.Equals(mine))];
        var samples = servers.Select(_ => new List<double>()).ToArray();
        var clock = Stopwatch.StartNew();

        // La primera vuelta no cuenta: es la que llena la memoria de cada servidor.
        for (var round = 0; round < 3; round++)
            foreach (var site in Sites)
                for (var i = 0; i < servers.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var left = (int)(10_000 - clock.ElapsedMilliseconds);
                    if (left <= 0) goto done;
                    var limit = Math.Min(left, 600);   // con uno que no contesta, igual se llega a medir a todos
                    double ms;
                    try { ms = await Query(servers[i], site, limit).WaitAsync(TimeSpan.FromMilliseconds(limit + 100), ct); }
                    catch (TimeoutException) { ms = -1; }
                    // Lo que no contesta pesa como un segundo: un servidor que falla no puede ganar.
                    if (round > 0) samples[i].Add(ms < 0 ? 1000 : ms);
                }
        done:
        if (samples.Any(s => s.Count < 5)) return null;
        var medians = samples.Select(ChartMath.Median).ToArray();
        var best = Array.IndexOf(medians, medians.Min());
        if (medians[best] >= 1000) return null;
        var wins = medians[0] - medians[best] >= 20 && medians[0] - medians[best] >= medians[0] * 0.3;
        return (medians[0], wins ? servers[best] : null, medians[best]);
    }

    // ---------- Archivo y valores ----------

    static Changes Load()
    {
        var file = DataFolder.File(FileName);
        if (!File.Exists(file)) return new();
        var c = JsonSerializer.Deserialize<Changes>(File.ReadAllText(file)) ?? throw new InvalidDataException();
        // MS: 2026-12-22: estos valores terminan en un comando elevado y el archivo lo puede editar cualquiera.
        if (c.Dns is { } d) Original(d);
        if (c.Tuning != null && !Levels.Contains(c.Tuning)) throw new InvalidDataException();
        return c;
    }

    static void Store(Changes c) => DataFolder.Write(FileName, JsonSerializer.Serialize(c));

    static (IPAddress[] V4, IPAddress[] V6) Original(DnsBefore d) =>
        (d.Auto4 ? [] : [.. d.V4.Select(IPAddress.Parse)], d.Auto6 ? [] : [.. d.V6.Select(IPAddress.Parse)]);

    static bool Matches(DnsState now, IPAddress[] v4, IPAddress[] v6) => now.Static4.SequenceEqual(v4) && now.Static6.SequenceEqual(v6);

    static bool Same(DnsState now, DnsBefore before)
    {
        var (v4, v6) = Original(before);
        return Matches(now, v4, v6);
    }

    static string[] Texts(IPAddress[] manual, IPAddress[] effective, AddressFamily family) =>
        [.. (manual.Length > 0 ? manual : effective.Where(a => a.AddressFamily == family)).Select(a => a.ToString())];

    static Guid? Adapter(Link? link) => link != null && Guid.TryParse(link.Id, out var id) ? id : null;

    // La primera de la lista es la que Windows usa; si hay DNS IPv6, va adelante de las IPv4.
    static IPAddress Mine(DnsState s) => s.Effective[0];

    static (string Name, IPAddress[] V4, IPAddress[] V6)? Provider(IPAddress server)
    {
        foreach (var p in Providers)
            if (p.V4.Contains(server)) return p;
        return null;
    }

    static IPAddress[] Ips(params string[] texts) => [.. texts.Select(IPAddress.Parse)];

    // ---------- Comandos ----------

    static string System32(string name) => Path.Combine(Environment.SystemDirectory, name);

    static string SetDns(int index, IPAddress[] servers) =>
        $"Set-DnsClientServerAddress -InterfaceIndex {index} -ServerAddresses {string.Join(",", servers.Select(a => $"'{a}'"))}";

    // MS: 2026-12-22: solo módulos de Windows; si no, un módulo puesto en Documentos correría como administrador.
    static (string Exe, string Args) PowerShell(string script) =>
        (System32(@"WindowsPowerShell\v1.0\powershell.exe"),
         $"-NoProfile -NonInteractive -Command \"$env:PSModulePath=$PSHOME+'\\Modules'; {script}\"");

    static (string Exe, string Args) Netsh(string level) => (System32("netsh.exe"), $"int tcp set global autotuninglevel={level}");

    // Los nombres de estos valores salen en inglés en cualquier idioma de Windows; netsh, en cambio, traduce todo.
    static async Task<(string? Tuning, string? Delivery)> ReadSystem()
    {
        var (exe, args) = PowerShell("'tcp=' + (Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal; 'do=' + (Get-DOConfig).DownloadMode");
        var lines = (await Run(exe, args)).Output.Split('\n', StringSplitOptions.TrimEntries);
        string? Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key))?[key.Length..];
        var tuning = Value("tcp=")?.ToLowerInvariant();
        return (Levels.Contains(tuning) ? tuning : null, Value("do="));
    }

    static async Task<string?> AsAdmin((string Exe, string Args) command) => (await Admin(command)).Error;

    // Un proceso elevado no devuelve texto: quien llama vuelve a leer el valor.
    static async Task<(string? Error, int Code)> Admin((string Exe, string Args) command)
    {
        var info = new ProcessStartInfo(command.Exe, command.Args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        try { return (null, await Elevate(info)); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return (Nothing, -1); }
        catch (Win32Exception) { return ($"Windows no dio el permiso de administrador. {Nothing}", -1); }
        catch (TimeoutException) { return (Slow, -1); }
    }

    static async Task<int> RunElevated(ProcessStartInfo info)
    {
        using var process = Process.Start(info) ?? throw new Win32Exception();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return process.ExitCode;
    }

    static async Task<(int Code, string Output)> RunHidden(string exe, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            return (process.ExitCode, output);
        }
        catch (TimeoutException)
        {
            process.Kill(true);
            return (-1, "");
        }
    }

    // ---------- Lectura de Windows ----------

    static DnsState? ReadDnsState(Guid adapter)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == adapter);
        if (nic == null) return null;
        var ip = nic.GetIPProperties();

        string Value(string stack, string name)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{stack}\Parameters\Interfaces\{adapter:B}");
            return key?.GetValue(name) as string ?? "";
        }
        // El registro distingue DNS fijo de automático; la lista "efectiva" no.
        IPAddress[] Manual(string stack) => [.. Value(stack, "NameServer").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse)];

        return new(ip.GetIPv4Properties().Index, Manual("Tcpip"), Manual("Tcpip6"),
            // fec0:0:0:ffff::1 y compañía son relleno de Windows cuando no hay DNS IPv6.
            [.. ip.DnsAddresses.Where(a => !a.IsIPv6SiteLocal)],
            Value("Tcpip", "ProfileNameServer") != "" || Value("Tcpip6", "ProfileNameServer") != "");
    }

    static PowerState? ReadPowerState(Guid? wanted)
    {
        Guid scheme;
        if (wanted is { } given) scheme = given;
        else
        {
            if (PowerGetActiveScheme(0, out var pointer) != 0) return null;
            scheme = Marshal.PtrToStructure<Guid>(pointer);
            LocalFree(pointer);
        }
        var group = new Guid(WifiPower);
        var setting = new Guid(PowerSaving);
        return PowerReadACValueIndex(0, ref scheme, ref group, ref setting, out var ac) == 0
            && PowerReadDCValueIndex(0, ref scheme, ref group, ref setting, out var dc) == 0
            ? new(scheme, ac, dc) : null;
    }

    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(nint root, out nint scheme);
    [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(nint root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(nint root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);
}
