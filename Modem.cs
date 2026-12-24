using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace HiperMegaRed;

// Mensaje listo para mostrar. Nunca lleva datos del módem ni la excepción original.
sealed class ModemException(string message) : Exception(message)
{
    // Quien lo recibe no vuelve a usar esa clave.
    public const string BadLogin = "El módem no aceptó el usuario o la clave. Revisalos en Ajustes: son los de la página del módem, no los del Wi-Fi.";
}

// Cliente del Technicolor CGA2121: lee el estado y lo reinicia. No sabe hacer nada más.
sealed class Modem(IPAddress gateway, string user, string password, int port = 80) : IDisposable
{
    // MS: 2026-12-22: lista blanca y no negra: el módem tiene páginas que borran la configuración o dejan la casa sin
    // internet, y no todas están documentadas. Sumar una ruta acá es una decisión, no un detalle.
    internal static readonly IReadOnlySet<(string Method, string Path)> Allowed = new HashSet<(string, string)>
    {
        ("GET", "/st_gateway.html"), ("GET", "/st_docsis.html"), ("GET", "/st_docsis_event.html"),
        ("GET", "/ad_restart_gateway.html"), ("GET", "/logout.html"),
        ("POST", "/goform/logon"), ("POST", "/goform/ad_restart_gateway"),
    };

    const string NoAnswer = "El módem no responde. Fijate que esté prendido y que estés conectado a la red de tu casa, y probá de nuevo.";
    const string TooSlow = "El módem está tardando demasiado en responder. Esperá un minuto y probá de nuevo.";
    const string OtherModem = "Este módem no es el Technicolor CGA2121 que conoce el programa, así que no lo toco.";
    const string ByHand = "Para reiniciarlo, desenchufalo de la corriente, esperá 10 segundos y volvé a enchufarlo.";

    // MS: 2026-12-22: una sesión a la vez en todo el programa: si una lectura y un reinicio se cruzan, el cierre de una corta a la otra.
    static readonly SemaphoreSlim Gate = new(1, 1);

    string? cookie;
    bool open, reentered;

    internal TimeSpan Timeout = TimeSpan.FromSeconds(15), Stale = TimeSpan.FromMinutes(2);   // las pruebas los acortan

    public void Dispose() { }   // cada pedido abre y cierra su conexión: no queda nada para soltar

    public Task<ModemInfo> Read(CancellationToken ct) => Session(async () => Parse(
        await Page("/st_gateway.html", ct) ?? "",
        await Page("/st_docsis.html", ct) ?? "",
        await Page("/st_docsis_event.html", ct) ?? "", DateTime.Now), ct);

    // Si vuelve sin excepción, la orden salió (o pudo haber salido): hay que mirar si el módem se apaga, nunca repetirla.
    // Si lanza, incluso por cancelación, la orden no salió.
    // asked = desde que la persona lo confirmó. Devuelve cuánto marcaba al salir la orden.
    public Task<TimeSpan> SendRestart(CancellationToken ct, Stopwatch? asked = null) => Session(async () =>
    {
        var html = await Page("/ad_restart_gateway.html", ct) ?? throw new ModemException("Tu módem no deja reiniciarlo desde la compu. " + ByHand);
        if (Regex.IsMatch(html, @"mask_administrRestartGw\s*=\s*[""']?0"))
            throw new ModemException("Tu proveedor desactivó el reinicio desde la compu. " + ByHand);
        // MS: 2026-12-22: si el formulario no es exactamente el conocido, 0x00 podría significar otra cosa: no se manda.
        var token = Regex.Match(html, @"<input(?=[^>]*\bname=""csrftoken"")[^>]*\bvalue=""(\w+)""", Html).Groups[1].Value;
        if (token == "" || !html.Contains("action=\"/goform/ad_restart_gateway\"")
            || !Regex.IsMatch(html, @"<input(?=[^>]*\bname=""tch_devicerestart"")[^>]*\bvalue=""0x00""", Html))
            throw new ModemException("La página de reinicio de tu módem no es la que conoce el programa, así que no mandé nada. " + ByHand);

        ct.ThrowIfCancellationRequested();
        // MS: 2026-12-22: si la compu se durmió justo antes, la orden saldría al despertar, horas después de confirmada.
        var left = asked?.Elapsed ?? default;
        if (left > Stale) throw new ModemException("Pasó mucho tiempo desde que lo pediste, así que no mandé la orden. Si todavía querés reiniciarlo, pedilo de nuevo.");
        // MS: 2026-12-22: desde acá no se cancela, para saber siempre si la orden salió. La respuesta no se mira: nadie
        // documentó cuál es, y el módem puede cortar tanto porque se apaga como porque la rechazó.
        try { await Send(HttpMethod.Post, "/goform/ad_restart_gateway", new() { ["csrftoken"] = token, ["tch_devicerestart"] = "0x00" }, CancellationToken.None); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        return left;
    }, ct);

    async Task<T> Session<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            (cookie, open, reentered) = (null, false, false);
            await CheckModel(ct);
            await Login(ct);
            return await work();
        }
        catch (HttpRequestException) { throw new ModemException(NoAnswer); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ModemException(TooSlow); }
        finally
        {
            await Logout();
            Gate.Release();
        }
    }

    // MS: 2026-12-22: la clave viaja sin cifrar. En otra red (un bar, un hotel) no hay que dársela al equipo que haya ahí.
    // Un corte no dice nada, porque no se sabe si este módem corta o muestra el ingreso cuando no hay sesión: se sigue.
    async Task CheckModel(CancellationToken ct)
    {
        try
        {
            var r = await Send(HttpMethod.Get, "/st_gateway.html", null, ct);
            if (!r.ToLogin && !r.Html.Contains("CGA2121")) throw new ModemException(OtherModem);
        }
        catch (HttpRequestException) { }
    }

    // Un solo intento: no se sabe si el módem bloquea después de varios.
    async Task Login(CancellationToken ct)
    {
        cookie = null;
        open = true;
        var r = await Send(HttpMethod.Post, "/goform/logon",
            new() { ["username_login"] = user, ["password_login"] = password, ["language_selector"] = "en" }, ct);
        if (r is { Cookie: not null, Location: not null, ToLogin: false }) { cookie = r.Cookie; return; }
        open = false;
        throw new ModemException(r.Location != null || r.IsLogin ? ModemException.BadLogin : OtherModem);
    }

    async Task Logout()
    {
        if (!open) return;
        open = false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await Send(HttpMethod.Get, "/logout.html", null, limit.Token); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ModemException) { }   // si se está reiniciando, la sesión se cierra sola
        cookie = null;
    }

    // Página sin comentarios, o null si este módem no la tiene.
    async Task<string?> Page(string path, CancellationToken ct)
    {
        for (var cut = false; ;)
        {
            Reply r;
            try { r = await Send(HttpMethod.Get, path, null, ct); }
            catch (HttpRequestException) when (!cut) { cut = true; continue; }
            catch (HttpRequestException) { return null; }
            // MS: 2026-12-22: los comentarios traen copias viejas de las mismas tablas.
            if (!r.IsLogin) return r.Status == HttpStatusCode.OK ? Regex.Replace(r.Html, "<!--.*?-->", "", Html) : null;
            if (reentered) throw new ModemException("El módem cierra la sesión apenas entro. Si tenés su página abierta en el navegador, cerrala y probá de nuevo.");
            reentered = true;
            await Login(ct);
        }
    }

    sealed record Reply(HttpStatusCode Status, string? Location, string? Cookie, string Html)
    {
        public bool ToLogin => Location?.EndsWith("logon.html", StringComparison.OrdinalIgnoreCase) == true;
        public bool IsLogin => ToLogin || Html.Contains("/goform/logon", StringComparison.OrdinalIgnoreCase);
    }

    // Lanza ModemException si no llegó a conectarse (no salió nada) y HttpRequestException si el módem cortó después.
    // MS: 2026-12-22: único lugar que habla con el módem. Se comparan los textos tal cual llegan, antes de armar la
    // dirección, porque Uri "arregla" los "..", las barras dobles y los códigos.
    async Task<Reply> Send(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct)
    {
        if (!Allowed.Contains((method.Method, path))) throw new InvalidOperationException("Ruta del módem no permitida.");
        var connected = false;
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            // MS: 2026-12-22: cuando el módem corta sin responder, .NET repite el pedido solo hasta 4 veces y no hay opción
            // para evitarlo. Con una única conexión por pedido, repetir es imposible: importa sobre todo en el reinicio.
            ConnectCallback = async (_, token) =>
            {
                if (connected) throw new IOException();
                var socket = new Socket(gateway.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try { await socket.ConnectAsync(gateway, port, token); }
                catch { socket.Dispose(); throw; }
                connected = true;
                return new NetworkStream(socket, true);
            },
        }) { Timeout = Timeout, MaxResponseContentBufferSize = 1 << 20 };
        using var request = new HttpRequestMessage(method, new Uri(new UriBuilder("http", gateway.ToString(), port).Uri, path));
        if (form != null) request.Content = new FormUrlEncodedContent(form);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", "sec=" + cookie);
        request.Headers.ConnectionClose = true;
        HttpResponseMessage answer;
        try { answer = await http.SendAsync(request, ct); }
        catch (Exception e) when (!connected && !ct.IsCancellationRequested && (e is HttpRequestException or OperationCanceledException)) { throw new ModemException(NoAnswer); }
        using var response = answer;
        string? Header(string name) => response.Headers.TryGetValues(name, out var all) ? string.Join("\n", all) : null;
        var sec = Regex.Match(Header("Set-Cookie") ?? "", @"^sec=([^;\s]+)", RegexOptions.Multiline).Groups[1];
        return new(response.StatusCode, Header("Location"), sec.Success ? sec.Value : null, Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(ct)));
    }

    // Para la prueba de la lista blanca.
    internal Task TrySend(HttpMethod method, string path) => Send(method, path, null, CancellationToken.None);

    const RegexOptions Html = RegexOptions.IgnoreCase | RegexOptions.Singleline;

    // Recibe las páginas ya sin comentarios.
    static ModemInfo Parse(string gatewayPage, string docsisPage, string eventPage, DateTime now)
    {
        string? Field(string key) => Regex.Match(gatewayPage, $@"data-i18n=""{key}""[^>]*>[^<]*</th>\s*<td\b[^>]*>(.*?)</td>", Html) is { Success: true } m
            && Text(m.Groups[1].Value) is { Length: > 0 } text ? text : null;

        var up = Regex.Match(Field("atg_system_uptime") ?? "", @"^(?:(\d{1,5}) days? )?(\d{1,2})h:(\d{1,2})m:(\d{1,2})s$");
        int Part(int i) => up.Groups[i].Success ? int.Parse(up.Groups[i].Value, CultureInfo.InvariantCulture) : 0;

        return new(now, up.Success ? new TimeSpan(Part(1), Part(2), Part(3), Part(4)) : null,
            [.. from r in Table(docsisPage, "ds_link_ds_ch_id") where Number(r, "ds_link_ds_ch_id") >= 0
                select new DownChannel((int)Number(r, "ds_link_ds_ch_id"), Number(r, "ds_link_ds_snr"), Number(r, "ds_link_ds_pw_lv"))],
            [.. from r in Table(docsisPage, "ds_link_us_ch_id") where Number(r, "ds_link_us_ch_id") >= 0
                select new UpChannel((int)Number(r, "ds_link_us_ch_id"), Number(r, "ds_link_us_pw_lv"))],
            [.. from r in Table(eventPage, "adv_st_docsis_event_id")
                select new ModemEvent(
                    DateTime.TryParseExact(r.GetValueOrDefault("adv_st_docsis_event_time"), "M/d/yyyy H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
                    r["adv_st_docsis_event_id"])]);
    }

    // Filas de la tabla cuyo encabezado tiene la columna id, por nombre de columna.
    static IEnumerable<Dictionary<string, string>> Table(string html, string id)
    {
        List<string>? head = null;
        foreach (Match row in Regex.Matches(html, @"<tr\b.*?</tr>|</table>", Html))
        {
            var cells = Regex.Matches(row.Value, @"<t([hd])\b.*?</t\1>", Html).Select(c => (
                Key: Regex.Match(c.Value, @"data-i18n=""([^""]*)""", Html).Groups[1].Value, Text: Text(c.Value))).ToList();
            if (cells.Any(c => c.Key == id)) head = [.. cells.Select(c => c.Key)];
            else if (head?.Count != cells.Count) head = null;
            else
            {
                var values = new Dictionary<string, string>();
                // Las celdas que el módem traduce vienen sin texto: ahí el dato es la clave.
                for (var i = 0; i < head.Count; i++) values[head[i]] = cells[i].Text != "" ? cells[i].Text : cells[i].Key;
                yield return values;
            }
        }
    }

    static string Text(string html) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", " ")), @"\s+", " ").Trim();

    static double Number(Dictionary<string, string> row, string key) =>
        double.TryParse(Regex.Match(row.GetValueOrDefault(key, ""), @"^-?\d{1,6}(\.\d+)?").Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
}

static class ModemRestart
{
    // Con qué se mira el módem y cada cuánto. Las pruebas ponen los suyos.
    internal sealed record Probes(Func<Task<bool>> Modem, Func<Task<bool>> Internet, Func<Task<TimeSpan?>> Uptime, TimeSpan Every, TimeSpan OffLimit, TimeSpan Total);

    public const string Back = "Listo: el módem se reinició y ya tenés internet.",
        NotBack = "El módem se apagó y todavía no volvió. Fijate que tenga las luces prendidas; si no, desenchufalo 10 segundos y volvé a enchufarlo.";

    static int running;
    static long blockedUntil;

    // No lanza: los errores y la cancelación vuelven como Restarted = false con el mensaje para mostrar.
    public static Task<RestartResult> Run(Modem modem, IPAddress gateway, IProgress<RestartStage>? progress, CancellationToken ct) => Run(modem, new Probes(
        async () => await Net.Ping(gateway, 1000) >= 0,
        async () => await Net.Ping(new IPAddress([1, 1, 1, 1]), 1500) >= 0 || await Net.Tcp(new IPAddress([1, 0, 0, 1]), 443, 2000) >= 0,
        () => Net.ModemUptime(gateway),
        TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)), progress, ct);

    internal static async Task<RestartResult> Run(Modem modem, Probes probes, IProgress<RestartStage>? progress, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return Busy();
        var clock = Stopwatch.StartNew();
        var sent = false;
        // MS: 2026-12-22: el reloj sigue mientras la compu duerme, y el módem sigue con lo suyo: al despertar se mira otro rato antes de opinar.
        TimeSpan last = default, woke = default;
        bool Over(TimeSpan limit)
        {
            var now = clock.Elapsed;
            if (now - last > probes.Every * 30) woke = now;
            last = now;
            return now > limit && now - woke > probes.OffLimit;
        }
        RestartResult End(bool restarted, string message) { Over(default); return new(restarted, clock.Elapsed, message, woke > TimeSpan.Zero); }

        try
        {
            if (Environment.TickCount64 < blockedUntil) return Busy();
            progress?.Report(RestartStage.Sending);
            var (before, beforeAt) = (await Try(probes.Uptime), clock.Elapsed);
            // MS: 2026-12-22: si el contador siguió de largo, no hubo reinicio (null = no se sabe).
            // Se compara con el anterior y no con cero porque el reloj del módem puede saltar al ponerse en hora.
            async Task<bool?> StillOn() => before is { } b && await Try(probes.Uptime) is { } after
                ? (after - b - (clock.Elapsed - beforeAt)).Duration() < TimeSpan.FromSeconds(30) : null;

            // MS: 2026-12-22: se cuenta desde que salió la orden. Un ingreso lento no es una siesta, pero la compu también puede dormirse
            // mientras espera la respuesta o cierra la sesión: despierta, eso tarda 18 s como mucho.
            var sentAt = last = await modem.SendRestart(ct, clock);
            sent = true;
            progress?.Report(RestartStage.Sent);

            for (var missed = 0; missed < 3; missed = await Try(probes.Modem) ? 0 : missed + 1)
            {
                var late = Over(sentAt + probes.OffLimit);
                // MS: 2026-12-22: solo si durmió. Es el tiempo que lleva conectado, y también vuelve a cero si se rehace la conexión sola.
                if (woke > TimeSpan.Zero && await StillOn() == false) break;   // se reinició mientras la compu dormía
                if (late) return End(false, "No se reinició: mandé la orden, pero el módem nunca se apagó. Probá de nuevo o desenchufalo 10 segundos.");
                await Task.Delay(probes.Every, ct);
            }
            progress?.Report(RestartStage.ModemOff);

            while (!await Try(probes.Modem))
            {
                if (Over(probes.Total)) return End(false, NotBack);
                await Task.Delay(probes.Every, ct);
            }
            progress?.Report(RestartStage.ModemOn);

            var online = await Try(probes.Internet);
            while (!online && !Over(probes.Total))
            {
                await Task.Delay(probes.Every, ct);
                online = await Try(probes.Internet);
            }
            if (online) progress?.Report(RestartStage.InternetBack);

            // MS: 2026-12-22: tres pings perdidos también pueden ser un bache del Wi-Fi.
            if (await StillOn() == true) return End(false, "No se reinició: perdí de vista al módem un momento, pero sigue prendido desde antes. Probá de nuevo.");
            return End(true, online ? Back
                : "El módem se reinició, pero internet todavía no volvió. Si en unos minutos sigue igual, llamá a tu proveedor.");
        }
        catch (ModemException e) { return End(false, e.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!sent) return End(false, "Cancelado. No le mandé nada al módem.");
            // MS: 2026-12-22: el módem sigue con lo suyo aunque nadie mire: otra orden ahora lo agarraría arrancando.
            blockedUntil = Environment.TickCount64 + (long)Math.Max(0, (probes.Total - clock.Elapsed).TotalMilliseconds);
            return End(false, "Dejé de mirar, pero la orden ya salió y no se puede deshacer: el módem se reinicia igual e internet vuelve en unos minutos.");
        }
        finally { Volatile.Write(ref running, 0); }
    }

    static RestartResult Busy() => new(false, TimeSpan.Zero, "Ya hay un reinicio en marcha. Esperá unos minutos antes de pedir otro.");

    // MS: 2026-12-22: durante el reinicio la red desaparece; una sonda que falla de forma rara cuenta como "no respondió" y no corta el seguimiento.
    static async Task<T?> Try<T>(Func<Task<T>> probe)
    {
        try { return await probe(); }
        catch (Exception) { return default; }
    }
}

static class Signal
{
    // MS: 2026-12-22: los límites de "mal" son los de la norma DOCSIS 3.0 para canales de 6 MHz; los de "bien" son criterio propio.
    public static (Level Level, string Text) Judge(ModemInfo info)
    {
        var down = info.Down.Where(c => double.IsFinite(c.Power) && double.IsFinite(c.Snr)).Select(c =>
            Math.Abs(c.Power) > 15 || c.Snr < (c.Power < -6 ? 33 : 30) ? Level.Bad : c.Power is >= -8 and <= 11 && c.Snr >= 35 ? Level.Good : Level.Fair);
        var top = info.Up.Count switch { 1 => 57, 2 => 54, _ => 51 };
        var up = info.Up.Where(c => double.IsFinite(c.Power)).Select(c => c.Power > top ? Level.Bad : c.Power is >= 40 and <= 48 ? Level.Good : Level.Fair);
        var all = down.Concat(up).ToList();
        int bad = all.Count(l => l == Level.Bad), fair = all.Count(l => l == Level.Fair);
        // T4 y pedidos de empezar de nuevo. Un incidente solo deja un par, por eso desde 3. El reloj del módem puede ir unas horas adelantado.
        var lost = info.Events.Count(e => e.Id is "R4.0" or "R7.0" && e.At is { } at && (at - info.At).Duration() <= TimeSpan.FromHours(24));

        var drops = lost >= 3 ? $" En el último día el módem perdió contacto con tu proveedor varias veces ({lost} avisos)." : "";
        if (bad > 0) return (Level.Bad, $"La señal del cable está mal: {bad} de {all.Count} canales fuera de lo permitido.{drops} Pedile a tu proveedor que mande un técnico.");
        if (fair > 0) return (Level.Fair, $"La señal del cable está floja: {fair} de {all.Count} canales cerca del límite.{drops} Si internet anda mal, contáselo a tu proveedor.");
        if (drops != "") return (Level.Fair, $"{(all.Count > 0 ? "La señal del cable está bien ahora, pero no es estable." : "La conexión del cable no es estable.")}{drops} Contáselo a tu proveedor.");
        return all.Count > 0 ? (Level.Good, "La señal del cable está bien.") : (Level.Unknown, "Tu módem no informa la señal del cable.");
    }
}
