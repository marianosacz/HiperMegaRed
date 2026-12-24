using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace HiperMegaRed;

static partial class SelfTest
{
    const string FakePassword = "clave-secreta-ñ&=1", FakeSerial = "SN0TESTSERIE42", FakeToken = "0123456789abcdef";

    static string ModemPage(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        return new StreamReader(s).ReadToEnd();
    }

    enum OnRestart { Answer, Close, Reset, Silence, Ignore }

    // Módem de mentira en 127.0.0.1, con páginas mínimas de prueba y las rarezas conocidas del CGA2121.
    sealed class FakeModem : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly ConcurrentDictionary<string, bool> sessions = new();
        int logins;

        public readonly ConcurrentQueue<string> Log = new();
        public string? LastRestartBody;
        public bool Restarting;
        public OnRestart Mode = OnRestart.Answer;
        public bool OtherModel, KeepAlive, NoSessionCuts;
        public (string User, string Password) Login = ("admin", FakePassword);
        public int ExpireTimes;                       // cuántas veces se vence la sesión al pedir una página
        public string? CutPath, SlowPath;
        public int CutTimes = int.MaxValue;
        public Func<string, string> Edit = html => html;

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int Count(string request) => Log.Count(l => l == request);
        public int OpenSessions => sessions.Count;

        public FakeModem() { listener.Start(); _ = Accept(); }
        public void Dispose() => listener.Stop();

        async Task Accept()
        {
            try { while (true) _ = Serve(await listener.AcceptTcpClientAsync()); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        async Task Serve(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                string? answer;
                do
                {
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(one) == 0) return; head.Append((char)one[0]); }
                    var lines = head.ToString().Split("\r\n");
                    string? Header(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.OrdinalIgnoreCase))?[(name.Length + 2)..];
                    var body = new byte[int.Parse(Header("Content-Length") ?? "0")];
                    await stream.ReadExactlyAsync(body);
                    var (method, path) = (lines[0].Split(' ')[0], lines[0].Split(' ')[1]);
                    Log.Enqueue($"{method} {path}");
                    if ((answer = await Answer(method, path, Encoding.ASCII.GetString(body), Header("Cookie"))) == null)
                    {
                        client.LingerState = new LingerOption(true, 0);   // corte seco (RST)
                        return;
                    }
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                } while (answer.Contains("Content-Length"));   // sin largo, el final de la página es el cierre
            }
            catch (IOException) { }
        }

        string Page(string html) => KeepAlive
            ? $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\n\r\n{html}"
            : $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nConnection: close\r\n\r\n{html}";

        // null = cortar la conexión
        async Task<string?> Answer(string method, string path, string body, string? cookie)
        {
            if (OtherModel) return Page("<html><title>Otro router</title></html>");
            if (path == SlowPath) await Task.Delay(1500);
            if (path == CutPath && CutTimes-- > 0) return null;
            if ($"{method} {path}" == "POST /goform/logon")
            {
                var good = body == $"username_login={Login.User}&password_login={Uri.EscapeDataString(Login.Password)}&language_selector=en";
                if (!good) return "HTTP/1.0 302 Redirect\r\nLocation: /logon.html\r\n\r\n";
                var sec = "secreto" + ++logins;
                sessions[sec] = true;
                return $"HTTP/1.0 302 Redirect\r\nSet-Cookie: sec={sec}; Path=/\r\nLocation: /basicUX.html\r\n\r\n<html>Moved</html>";
            }
            var name = cookie?.Replace("sec=", "") ?? "";
            if (path == "/logout.html") { sessions.TryRemove(name, out _); return Page(ModemPage("logout.html")); }
            if (sessions.ContainsKey(name) && ExpireTimes > 0) { ExpireTimes--; sessions.TryRemove(name, out _); }
            if (!sessions.ContainsKey(name)) return NoSessionCuts ? null : Page(ModemPage("logon.html"));
            if ($"{method} {path}" == "POST /goform/ad_restart_gateway")
            {
                LastRestartBody = body;
                Restarting = Mode != OnRestart.Ignore;
                if (Mode == OnRestart.Silence) await Task.Delay(1500);
                return Mode switch { OnRestart.Reset => null, OnRestart.Close => "", _ => Page("<html>ok</html>") };
            }
            if (method != "GET" || !Modem.Allowed.Contains((method, path))) return null;
            return Page(Edit(ModemPage(path[1..]).Replace("[REDACTED]", FakeSerial)));
        }

        public Modem Client(string password = FakePassword) => new(IPAddress.Loopback, Login.User, password, Port);

        // Sondas contadas y no por tiempo: tras la orden, 2 respuestas buenas, 5 fallidas, y vuelve; internet tarda 3 más.
        public ModemRestart.Probes Probes(bool wifiBlip = false, int offMs = 3000, int totalMs = 10000, bool neverBack = false, bool noInternet = false)
        {
            int pings = 0, nets = 0, uptimes = 0;
            return new(
                () => Task.FromResult(!(Restarting || wifiBlip) || (++pings is <= 2 or > 7 && !(neverBack && pings > 7))),
                () => ++nets == 1 ? throw new SocketException() : Task.FromResult(nets > 3 && !noInternet),
                () => Task.FromResult<TimeSpan?>(uptimes++ == 0 || !Restarting ? TimeSpan.FromDays(18) : TimeSpan.FromSeconds(40)),
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(offMs), TimeSpan.FromMilliseconds(totalMs));
        }
    }

    sealed class Stages : IProgress<RestartStage>
    {
        public readonly List<RestartStage> Seen = [];
        public Action<RestartStage>? On;
        public void Report(RestartStage s) { Seen.Add(s); On?.Invoke(s); }
    }

    static async Task<string> ModemFails(Func<Task> action)
    {
        try { await action(); }
        catch (ModemException e) { return e.Message; }
        throw new InvalidOperationException("se esperaba un ModemException");
    }

    static void NoSecrets(params string[] texts)
    {
        string[] secrets = [FakePassword, "clave-secreta", FakeToken, "secreto1", "secreto2", FakeSerial, "02:00:00:00", "CM-MAC"];
        foreach (var t in texts) foreach (var s in secrets) Check(!t.Contains(s, StringComparison.OrdinalIgnoreCase), $"se filtró '{s}' en: {t[..Math.Min(80, t.Length)]}");
    }

    static async Task T_Modem_ListaBlanca()
    {
        Equal("GET /ad_restart_gateway.html,GET /logout.html,GET /st_docsis.html,GET /st_docsis_event.html,GET /st_gateway.html,POST /goform/ad_restart_gateway,POST /goform/logon",
            string.Join(",", Modem.Allowed.Select(a => $"{a.Method} {a.Path}").Order(StringComparer.Ordinal)), "lista blanca");

        using var fake = new FakeModem();
        using var modem = fake.Client();
        string[] paths = [
            "/ad_backup_restore.html", "/goform/ad_backup_restore", "/goform/st_channel_selection", "/goform/ad_wan_settings", "/goform/st_gateway",
            "/goform/wi_radio_settings", "/goform/wi_primary_network", "/goform/ad_change_password", "/goform/ad_remote_management", "/setup_wizard.html", "/logon.html", "/", "",
            "/ST_GATEWAY.html", "/goform/AD_RESTART_GATEWAY", "/Goform/logon", "/goform/../goform/logon", "/st_gateway.html/../ad_backup_restore.html",
            "//st_gateway.html", "//goform/logon", "/goform//ad_restart_gateway", "/st_gateway.html?x=1", "/goform/ad_restart_gateway?a=b", "/st_gateway.html#x",
            "/st_gateway%2ehtml", "/goform%2Fad_restart_gateway", "/goform/%61d_backup_restore", "/goform/logon/", " /st_gateway.html", "/st_gateway.html ", "/st_gateway.html\n",
            "\\st_gateway.html", "st_gateway.html", $"http://127.0.0.1:{fake.Port}/st_gateway.html", $"http://127.0.0.1:{fake.Port}/goform/ad_backup_restore",
        ];
        var tries = paths.SelectMany(p => new[] { (HttpMethod.Get, p), (HttpMethod.Post, p) })
            .Concat(Modem.Allowed.Select(a => (a.Method == "GET" ? HttpMethod.Post : HttpMethod.Get, a.Path)))
            .Concat(Modem.Allowed.SelectMany(a => new[] { (HttpMethod.Head, a.Path), (HttpMethod.Put, a.Path), (HttpMethod.Delete, a.Path) }));
        foreach (var (method, path) in tries)
        {
            try { await modem.TrySend(method, path); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException($"dejó pasar {method} '{path}'");
        }
        Equal(0, fake.Log.Count, "pedidos que llegaron a la red");
    }

    static async Task T_Modem_Lectura()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new("es-AR");
        try
        {
            using var fake = new FakeModem();
            using var modem = fake.Client();
            var info = await modem.Read(default);
            Equal(new TimeSpan(5, 1, 2, 3), info.Uptime, "tiempo encendido");
            Equal(24, info.Down.Count, "canales de bajada");
            Equal(new DownChannel(3, 41.5, 9.5), info.Down[2], "canal 3 (el comentario viejo dice 9.9)");
            Equal(4, info.Up.Count, "canales de subida");
            Equal(new UpChannel(4, 46.5), info.Up[3], "subida 4");
            Equal(32, info.Events.Count, "eventos");
            Equal(new ModemEvent(new(2025, 1, 2, 11, 0, 0), "R4.0"), info.Events[5], "evento 6");
            NoSecrets(JsonSerializer.Serialize(info));
            Equal(0, fake.OpenSessions, "sesiones abiertas");
            Equal(1, fake.Count("POST /goform/logon"), "ingresos");

            Equal(Level.Good, Signal.Judge(info).Level, "señal del módem de muestra");
            Equal(Level.Fair, Signal.Judge(info with { At = new(2025, 1, 7, 20, 0, 0) }).Level, "varios T4 en el día");
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    // MS: 2026-12-23: así viene de fábrica el CGA2121.
    static async Task T_Modem_SinClave()
    {
        using var fake = new FakeModem { Login = ("", "") };
        using var modem = fake.Client("");
        Equal(24, (await modem.Read(default)).Down.Count, "canales con los dos campos vacíos");
    }

    static async Task T_Modem_ClaveRechazada()
    {
        using var fake = new FakeModem();
        using var modem = fake.Client("otra-" + FakePassword);
        var read = await ModemFails(() => modem.Read(default));
        Check(read.Contains("clave"), "el mensaje nombra la clave: " + read);
        Equal(1, fake.Count("POST /goform/logon"), "ingresos de la lectura");
        var r = await ModemRestart.Run(modem, fake.Probes(), null, default);
        Check(!r.Restarted, "no reinició");
        Equal(read, r.Message, "mismo mensaje en el reinicio");
        Equal(2, fake.Count("POST /goform/logon"), "un ingreso por pedido, sin reintentos");
        Equal(0, fake.Count("POST /goform/ad_restart_gateway"), "órdenes");
        NoSecrets(read);
    }

    static async Task T_Modem_OtroModemNoRecibeLaClave()
    {
        using var fake = new FakeModem { OtherModel = true };
        using var modem = fake.Client();
        Check((await ModemFails(() => modem.Read(default))).Contains("CGA2121"), "mensaje de otro módem");
        Equal("GET /st_gateway.html", string.Join(",", fake.Log), "pedidos");
    }

    static async Task T_Modem_SesionVencida()
    {
        using (var fake = new FakeModem { ExpireTimes = 1 })
        using (var modem = fake.Client())
        {
            Equal(24, (await modem.Read(default)).Down.Count, "canales tras reingresar");
            Equal(2, fake.Count("POST /goform/logon"), "un solo reingreso");
            Equal(0, fake.OpenSessions, "sesiones abiertas");
        }
        using (var fake = new FakeModem { ExpireTimes = 99 })
        using (var modem = fake.Client())
        {
            NoSecrets(await ModemFails(() => modem.SendRestart(default)));
            Equal(2, fake.Count("POST /goform/logon"), "no insiste");
            Equal(0, fake.Count("POST /goform/ad_restart_gateway"), "órdenes");
        }
    }

    static async Task T_Modem_CortesYLentitud()
    {
        using (var fake = new FakeModem { CutPath = "/st_docsis_event.html", NoSessionCuts = true })
        using (var modem = fake.Client())
        {
            var info = await modem.Read(default);
            Equal(2, fake.Count("GET /st_docsis_event.html"), "un reintento");
            Check(info.Events.Count == 0 && info.Down.Count == 24, "falta solo lo que no se pudo leer");
            Equal(0, fake.OpenSessions, "sesiones abiertas");
        }
        using (var fake = new FakeModem { CutPath = "/st_docsis.html", CutTimes = 1 })
        using (var modem = fake.Client()) Equal(24, (await modem.Read(default)).Down.Count, "se recupera de un corte");
        using (var fake = new FakeModem { SlowPath = "/st_docsis.html" })
        using (var modem = fake.Client())
        {
            Equal(24, (await modem.Read(default)).Down.Count, "página lenta");
            modem.Timeout = TimeSpan.FromMilliseconds(400);
            Check((await ModemFails(() => modem.Read(default))).Contains("tardando"), "mensaje de lentitud");
            using var stop = new CancellationTokenSource(200);
            try { await modem.Read(stop.Token); Check(false, "se esperaba la cancelación"); } catch (OperationCanceledException) { }
            Equal(0, fake.OpenSessions, "sesiones abiertas");
        }
        using (var fake = new FakeModem { CutPath = "/goform/logon" })
        using (var modem = fake.Client())
        {
            await ModemFails(() => modem.Read(default));
            Equal(1, fake.Count("POST /goform/logon"), "un corte al ingresar no se reintenta");
            Equal(1, fake.Count("GET /logout.html"), "cierra igual, por si llegó a entrar");
        }
        var dead = new FakeModem();
        using (var modem = dead.Client())
        {
            dead.Dispose();
            Check((await ModemFails(() => modem.Read(default))).Contains("no responde"), "mensaje de módem apagado");
        }
    }

    static async Task T_Reinicio_Completo()
    {
        foreach (var mode in new[] { OnRestart.Answer, OnRestart.Close, OnRestart.Reset, OnRestart.Silence })
            foreach (var keepAlive in new[] { false, true })
            {
                using var fake = new FakeModem { Mode = mode, KeepAlive = keepAlive };
                using var modem = fake.Client();
                if (mode == OnRestart.Silence) modem.Timeout = TimeSpan.FromMilliseconds(500);
                var stages = new Stages();
                var r = await ModemRestart.Run(modem, fake.Probes(), stages, default);
                Check(r.Restarted, $"{mode}: {r.Message}");
                Equal("Sending,Sent,ModemOff,ModemOn,InternetBack", string.Join(",", stages.Seen), $"{mode}: etapas");
                Equal(1, fake.Count("POST /goform/ad_restart_gateway"), $"{mode}, keepAlive {keepAlive}: órdenes");
                Equal($"csrftoken={FakeToken}&tch_devicerestart=0x00", fake.LastRestartBody, "cuerpo");
                Equal(0, fake.OpenSessions, $"{mode}: sesiones abiertas");
                NoSecrets(r.ToString());
            }
    }

    static async Task T_Reinicio_QueNoOcurre()
    {
        using (var fake = new FakeModem { Mode = OnRestart.Ignore })
        using (var modem = fake.Client())
        {
            var stages = new Stages();
            var r = await ModemRestart.Run(modem, fake.Probes(offMs: 200), stages, default);
            Check(!r.Restarted && r.Message.StartsWith("No se reinició"), r.Message);
            Equal("Sending,Sent", string.Join(",", stages.Seen), "etapas");
            Equal(1, fake.Count("POST /goform/ad_restart_gateway"), "órdenes");
            Equal(0, fake.OpenSessions, "sesiones abiertas");
            // Sin perder un ping: el tiempo conectado volvió a cero porque la conexión se rehízo sola.
            var asked = 0;
            r = await ModemRestart.Run(modem, fake.Probes(offMs: 200) with { Every = TimeSpan.FromMilliseconds(50), Uptime = () => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(asked++ == 0 ? 90_000 : 45)) }, null, default);
            Check(!r.Restarted && r.Message.Contains("nunca se apagó"), "conexión rehecha: " + r.Message);
            r = await ModemRestart.Run(modem, fake.Probes(wifiBlip: true), null, default);
            Check(!r.Restarted && r.Message.Contains("sigue prendido"), "bache del Wi-Fi: " + r.Message);
            r = await ModemRestart.Run(modem, fake.Probes(wifiBlip: true, noInternet: true, totalMs: 400), null, default);
            Check(!r.Restarted && r.Message.Contains("sigue prendido"), "bache y sin internet: " + r.Message);
        }
        using (var fake = new FakeModem())
        using (var modem = fake.Client())
        {
            var r = await ModemRestart.Run(modem, fake.Probes(totalMs: 600, neverBack: true), null, default);
            Check(!r.Restarted && r.Message.Contains("todavía no volvió"), r.Message);
            r = await ModemRestart.Run(modem, fake.Probes(totalMs: 600, noInternet: true), null, default);
            Check(r.Restarted && r.Message.Contains("internet todavía no volvió"), r.Message);
        }
    }

    // El reloj sigue mientras la compu duerme, y el módem sigue con lo suyo.
    static async Task T_Reinicio_LaCompuSeDuerme()
    {
        using var fake = new FakeModem();
        using var modem = fake.Client();
        async Task<RestartResult> Run(Func<int, Task<bool>> ping, int offMs, int totalMs, int uptimeMs = 0)
        {
            int pings = 0, uptimes = 0;
            return await ModemRestart.Run(modem, new ModemRestart.Probes(() => ping(++pings), () => Task.FromResult(true),
                async () => { await Task.Delay(uptimeMs); return uptimes++ == 0 ? TimeSpan.FromDays(18) : TimeSpan.FromMinutes(20); },
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(offMs), TimeSpan.FromMilliseconds(totalMs)), null, default);
        }
        var r = await Run(async n => { if (n == 1) await Task.Delay(400); return true; }, 200, 5000);
        Check(r.Restarted, "se durmió apenas salió la orden: " + r.Message);
        r = await Run(async n => { if (n == 5) await Task.Delay(700); return n > 7; }, 300, 600);   // al despertar, el Wi-Fi tarda en engancharse
        Check(r.Restarted, "se durmió con el módem apagado: " + r.Message);
        r = await Run(async n => { if (n == 5) await Task.Delay(1500); return false; }, 100, 1200);
        Check(r.Message == ModemRestart.NotBack && r.Elapsed < TimeSpan.FromSeconds(2.4), "se durmió y el módem no volvió: tardó en decirlo: " + r);
        r = await Run(async n => { if (n == 1) await Task.Delay(400); return true; }, 60_000, 60_000);
        Check(r is { Restarted: true, Slept: true } && r.Elapsed < TimeSpan.FromSeconds(20), $"al despertar con todo andando siguió esperando: {r}");
        foreach (var path in new[] { "/goform/ad_restart_gateway", "/logout.html" })
            foreach (var misses in new[] { 0, 5 })   // pings que fallan mientras el Wi-Fi se engancha
            {
                fake.SlowPath = path;
                r = await Run(n => Task.FromResult(n > misses), 300, 1200);
                Check(r is { Restarted: true, Slept: true }, $"se durmió al mandar la orden ({path}, {misses}): {r}");
            }
        fake.SlowPath = "/ad_restart_gateway.html";
        r = await Run(n => Task.FromResult(n > 3), 5000, 5000);
        Check(r is { Restarted: true, Slept: false }, "un ingreso lento contó como siesta: " + r);
        fake.SlowPath = null;
        Equal(9, fake.Count("POST /goform/ad_restart_gateway"), "órdenes");

        modem.Stale = TimeSpan.FromMilliseconds(100);
        r = await Run(_ => Task.FromResult(true), 200, 5000, uptimeMs: 200);
        Check(!r.Restarted && r.Message.StartsWith("Pasó mucho tiempo"), "se durmió antes de la orden: " + r.Message);
        Equal(9, fake.Count("POST /goform/ad_restart_gateway"), "salió una orden vieja");
        Equal(0, fake.OpenSessions, "sesiones abiertas");
    }

    static async Task T_Reinicio_PaginaDistinta()
    {
        (Func<string, string> Edit, string Expected)[] cases = [
            (h => h.Replace("mask_administrRestartGw = \"1\"", "mask_administrRestartGw = \"0\""), "proveedor"),
            (h => h.Replace("0x00", "0x01"), "no mandé nada"),
            (h => h.Replace("csrftoken", "otro"), "no mandé nada"),
        ];
        foreach (var (edit, expected) in cases)
        {
            using var fake = new FakeModem { Edit = edit };
            using var modem = fake.Client();
            var r = await ModemRestart.Run(modem, fake.Probes(), null, default);
            Check(!r.Restarted && r.Message.Contains(expected), r.Message);
            Equal(0, fake.Count("POST /goform/ad_restart_gateway"), "órdenes");
            Equal(0, fake.OpenSessions, "sesiones abiertas");
        }
    }

    static async Task T_Reinicio_FrenoYCancelar()
    {
        using var fake = new FakeModem();
        using var modem = fake.Client();

        // Cancelar antes de la orden: no sale nada y se puede volver a pedir.
        var early = await ModemRestart.Run(modem, fake.Probes(), null, new CancellationToken(true));
        Check(early.Message.Contains("No le mandé nada"), early.Message);
        Equal(0, fake.Log.Count, "pedidos");

        using var stop = new CancellationTokenSource();
        Task<RestartResult>? second = null;
        var stages = new Stages { On = s =>
        {
            if (s == RestartStage.Sent) second = ModemRestart.Run(modem, fake.Probes(), null, default);
            if (s == RestartStage.ModemOff) stop.Cancel();
        } };
        var first = await ModemRestart.Run(modem, fake.Probes(totalMs: 1500), stages, stop.Token);
        Check(first.Message.Contains("la orden ya salió"), first.Message);
        Check((await second!).Message.StartsWith("Ya hay un reinicio"), "dos a la vez");
        Check((await ModemRestart.Run(modem, fake.Probes(), null, default)).Message.StartsWith("Ya hay un reinicio"), "justo después de cancelar");
        Equal(1, fake.Count("POST /goform/ad_restart_gateway"), "órdenes");
        await Task.Delay(1600);
        Check((await ModemRestart.Run(modem, fake.Probes(), null, default)).Restarted, "pasado el tiempo se puede de nuevo");
    }

    static void T_Modem_Senal()
    {
        static Level Down(double power, double snr) => Signal.Judge(new(DateTime.Now, null, [new(1, snr, power)], [], [])).Level;
        static Level Up(int channels, double power) => Signal.Judge(new(DateTime.Now, null, [], [.. Enumerable.Range(1, channels).Select(i => new UpChannel(i, power))], [])).Level;
        Equal("Good,Good,Fair,Fair,Fair,Bad,Bad,Bad,Fair,Bad,Fair", string.Join(",",
            Down(-8, 35), Down(11, 42), Down(-8.1, 40), Down(11.1, 40), Down(0, 34.9), Down(15.1, 40), Down(-15.1, 40), Down(0, 29.9), Down(-6, 32), Down(-6.1, 32.9), Down(-15, 33)), "bajada");
        Equal("Good,Good,Fair,Fair,Fair,Bad,Fair,Bad,Fair,Bad", string.Join(",",
            Up(4, 40), Up(4, 48), Up(4, 39), Up(4, 20), Up(4, 51), Up(3, 51.1), Up(2, 54), Up(2, 54.1), Up(1, 57), Up(1, 57.1)), "subida");
        Equal(Level.Unknown, Signal.Judge(new(DateTime.Now, null, [], [], [])).Level, "sin datos");
        Equal(Level.Unknown, Down(double.NaN, 40), "sin potencia");
    }
}
