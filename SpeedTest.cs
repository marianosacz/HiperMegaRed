using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace HiperMegaRed;

static class SpeedTest
{
    const int Connections = 4;
    const int DownRequest = 10_000_000;                 // Cloudflare rechaza con 403 desde 100 MB
    const int MinPost = 32 * 1024, MaxPost = 4 * 1024 * 1024;
    static readonly byte[] Noise = RandomNumberGenerator.GetBytes(MaxPost); // al azar: nada en el medio puede comprimirlo

    // server: solo para las pruebas; tiene que ser una dirección IP con puerto.
    // Errores: SpeedBlockedException (429/403), IOException con el mensaje para mostrar, OperationCanceledException.
    public static async Task<SpeedResult> Run(bool light, bool auto, IProgress<SpeedProgress>? progress, CancellationToken ct, Uri? server = null)
    {
        var url = server ?? new Uri("https://speed.cloudflare.com/");
        var probeTarget = server == null ? new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443) : IPEndPoint.Parse(server.Authority);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 64 * 1024 };

        // 1. Demora en reposo.
        var idle = new List<Task<(double Icmp, double Tcp)>>();
        for (var i = 0; i < 15; i++)
        {
            progress?.Report(new(SpeedStage.Idle, i / 15.0, 0, MedianSoFar(idle)));
            idle.Add(Probe(probeTarget));
            await Task.Delay(150, ct);
        }
        var (idleMs, jitter, loss) = Stats(await Task.WhenAll(idle).WaitAsync(ct));

        var clock = new Stopwatch();
        long received = 0, offered = 0;
        var lastByte = 0.0;

        // 2. Bajada.
        double downSeconds = light ? 2.5 : 5, downCap = light ? 45e6 : 120e6;
        var samples = new List<(double T, long Bytes)> { (0, 0) };
        var downMs = await Load(SpeedStage.Down, downSeconds, async (_, stop) =>
        {
            using var response = await http.GetAsync(new Uri(url, $"__down?bytes={DownRequest}"), HttpCompletionOption.ResponseHeadersRead, stop);
            Accept(response);
            // MS: 2026-12-22: un portal cautivo o un filtro contesta 200 con otra cosa; eso no es una medición.
            if (response.Content.Headers.ContentLength is long length && length != DownRequest)
                throw new HttpRequestException("respuesta inesperada");
            await using var body = await response.Content.ReadAsStreamAsync(stop);
            var buffer = new byte[64 * 1024];
            int n;
            while ((n = await body.ReadAsync(buffer, stop)) > 0)
            {
                Interlocked.Add(ref received, n);
                lastByte = clock.Elapsed.TotalSeconds;
            }
        }, now =>
        {
            var total = Interlocked.Read(ref received);
            samples.Add((now, total));
            var from = samples.FindLast(s => s.T <= now - 1);
            return (now >= downSeconds || total >= downCap, (total - from.Bytes) * 8 / 1e6 / Math.Max(now - from.T, 0.05));
        });

        var end = samples[^1];
        // Se descarta el primer segundo (arranque de TCP), o menos si el tope de datos cortó antes.
        var begin = samples.FindLast(s => s.T <= Math.Min(1, end.T * 0.4));
        // Si dejó de llegar antes del final, el promedio saldría mentiroso.
        if (end.T - lastByte > 1 || end.Bytes <= begin.Bytes) throw Cut(SpeedStage.Down);
        var down = (end.Bytes - begin.Bytes) * 8 / 1e6 / (end.T - begin.T);

        // 3. Subida.
        // MS: 2026-12-22: HttpClient da por enviado lo que quedó en los búferes, así que solo cuenta un POST
        // cuando el servidor contestó, es decir, cuando lo recibió entero. Sus bytes se reparten en el tiempo que
        // tardó y se toma la parte que cae dentro de la ventana; los que quedan a caballo del final se esperan.
        double upSeconds = light ? 3 : 6, upCap = light ? 40e6 : 100e6, windowEnd = upSeconds;
        var posts = new List<(double Start, double End, int Size)>();
        var startedAt = new double[Connections];
        var size = new int[Connections];
        Array.Fill(startedAt, double.MaxValue);
        Array.Fill(size, MinPost);

        double Rate(double from, double to)
        {
            lock (posts)
                return posts.Sum(p => p.Size * Math.Max(0, Math.Min(p.End, to) - Math.Max(p.Start, from)) / (p.End - p.Start))
                    * 8 / 1e6 / (to - from);
        }

        var upMs = await Load(SpeedStage.Up, upSeconds, async (i, stop) =>
        {
            var bytes = size[i];
            var start = clock.Elapsed.TotalSeconds;
            startedAt[i] = start;
            try
            {
                using var content = new ByteArrayContent(Noise, 0, bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                Interlocked.Add(ref offered, bytes);
                using var response = await http.PostAsync(new Uri(url, "__up"), content, stop);
                Accept(response);
                var finish = clock.Elapsed.TotalSeconds;
                lock (posts) posts.Add((start, Math.Max(finish, start + 0.001), bytes));
                // Cada POST se agranda o achica para durar un cuarto de segundo: así hay muchos para promediar.
                size[i] = (int)Math.Clamp(bytes * Math.Min(4, 0.25 / Math.Max(finish - start, 0.001)), MinPost, MaxPost);
            }
            finally { startedAt[i] = double.MaxValue; }
        }, now =>
        {
            if (Interlocked.Read(ref offered) >= upCap) windowEnd = Math.Min(windowEnd, now);
            double last;
            lock (posts) last = posts.Count == 0 ? 0 : posts.Max(p => p.End);
            var live = last > 0 ? Rate(Math.Max(0, last - 1), last) : 0;
            if (now < windowEnd) return (false, live);
            if (startedAt.All(s => s >= windowEnd)) return (true, live);
            if (now > windowEnd + 5) throw Cut(SpeedStage.Up);
            return (false, live);
        });

        var up = Rate(Math.Min(1.5, windowEnd * 0.4), windowEnd);
        if (up <= 0) throw Cut(SpeedStage.Up);

        var result = new SpeedResult(DateTime.Now, Math.Round(down, 1), Math.Round(up, 1), idleMs, downMs, upMs, jitter, loss,
            Math.Round((received + offered) / 1e6, 1), auto);
        progress?.Report(new(SpeedStage.Done, 1, result.Down, idleMs));
        return result;

        // Carga la línea con varias conexiones hasta que step diga basta, y devuelve la demora medida mientras tanto.
        async Task<double> Load(SpeedStage stage, double seconds, Func<int, CancellationToken, Task> request,
            Func<double, (bool Done, double Mbps)> step)
        {
            var errors = 0;
            SpeedBlockedException? blocked = null;
            var probes = new List<Task<(double Icmp, double Tcp)>>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

            async Task Worker(int i)
            {
                while (!stop.IsCancellationRequested)
                {
                    try { await request(i, stop.Token); }
                    catch (Exception) when (stop.IsCancellationRequested) { }
                    catch (SpeedBlockedException e)
                    {
                        blocked = e;
                        return;
                    }
                    catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
                    {
                        Interlocked.Increment(ref errors);
                        await Task.Delay(200, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                }
            }

            clock.Restart();
            var workers = Enumerable.Range(0, Connections).Select(Worker).ToArray();
            try
            {
                double nextProbe = 0, nextReport = 0, last = 0;
                while (true)
                {
                    await Task.Delay(50, ct);
                    if (blocked != null) throw blocked;
                    // Un tropiezo aislado se reintenta; una falla por conexión ya es un corte.
                    if (errors >= Connections) throw Cut(stage);
                    var now = clock.Elapsed.TotalSeconds;
                    // MS: 2026-12-22: la compu durmió en el medio: lo que llegó se repartiría en todo ese rato y daría una velocidad mentirosa.
                    if (now - last > 1) throw Cut(stage);
                    last = now;
                    if (now >= nextProbe && now < seconds)
                    {
                        probes.Add(Probe(probeTarget));
                        nextProbe = now + 0.15;
                    }
                    var (done, mbps) = step(now);
                    if (done) break;
                    if (now >= nextReport)
                    {
                        progress?.Report(new(stage, Math.Min(1, now / seconds), mbps, MedianSoFar(probes)));
                        nextReport = now + 0.1;
                    }
                }
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(workers);
            }
            return Stats(await Task.WhenAll(probes).WaitAsync(ct)).Ms;
        }

        IOException Cut(SpeedStage stage) => new(Interlocked.Read(ref received) == 0
            ? "No pude conectar con el servidor de medición. Fijate si tenés internet."
            : $"Se cortó la conexión durante la {(stage == SpeedStage.Down ? "bajada" : "subida")}. Probá medir de nuevo.");
    }

    static void Accept(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
        {
            var retry = response.Headers.RetryAfter;
            var wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.Now) ?? TimeSpan.FromMinutes(30);
            throw new SpeedBlockedException(DateTime.Now + TimeSpan.FromTicks(Math.Clamp(wait.Ticks, 0, TimeSpan.TicksPerDay)));
        }
        response.EnsureSuccessStatusCode();
    }

    static async Task<(double Icmp, double Tcp)> Probe(IPEndPoint target)
    {
        var icmp = Net.Ping(target.Address, 1000);
        var tcp = Net.Tcp(target.Address, target.Port, 1000);
        return (await icmp, await tcp);
    }

    static double MedianSoFar(List<Task<(double Icmp, double Tcp)>> probes) =>
        Stats(probes.Where(p => p.IsCompleted).Select(p => p.Result).ToArray()).Ms;

    // Mediana, variación (diferencia media entre sondas seguidas) y % de sondas perdidas. -1 = sin dato.
    internal static (double Ms, double Jitter, double Loss) Stats(IReadOnlyList<(double Icmp, double Tcp)> probes)
    {
        var icmp = probes.Select(p => p.Icmp).ToList();
        var tcp = probes.Select(p => p.Tcp).ToList();
        // Si la red bloquea el ping, la demora sale de las conexiones TCP.
        var times = (icmp.Any(v => v >= 0) ? icmp : tcp).Where(v => v >= 0).ToList();
        if (times.Count == 0) return (-1, -1, -1);
        var sorted = times.Order().ToList();
        var median = (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
        var jitter = times.Count < 2 ? -1 : times.Zip(times.Skip(1), (a, b) => Math.Abs(a - b)).Average();
        int lost = 0, sent = 0;
        if (icmp.Any(v => v >= 0))
        {
            lost += icmp.Count(v => v < 0);
            sent += icmp.Count;
        }
        if (tcp.Any(v => v >= 0))
        {
            // Una conexión que tarda 250 ms de más necesitó reintentar: es un paquete perdido.
            var usual = tcp.Where(v => v >= 0).Order().ElementAt(tcp.Count(v => v >= 0) / 2);
            lost += tcp.Count(v => v < 0 || v > usual + 250);
            sent += tcp.Count;
        }
        return (Math.Round(median, 1), Math.Round(jitter, 1), Math.Round(100.0 * lost / sent, 1));
    }
}
