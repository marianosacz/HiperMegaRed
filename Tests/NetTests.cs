using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HiperMegaRed;

static partial class SelfTest
{
    static async Task T_Net_local()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var mute = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var queries = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var q = await dns.ReceiveAsync();
                if (Interlocked.Increment(ref queries) == 1) continue; // el primer paquete "se pierde"
                var end = 12;
                while (q.Buffer[end] != 0) end += q.Buffer[end] + 1;
                byte[] answer = [q.Buffer[0], q.Buffer[1], 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, .. q.Buffer[12..(end + 5)],
                    0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4];
                await dns.SendAsync(answer, q.RemoteEndPoint);
            }
        });
        try
        {
            Check(await Net.Ping(IPAddress.Loopback, 1000) >= 0, "ping a 127.0.0.1");
            Check(await Net.Tcp(IPAddress.Loopback, port, 1000) >= 0, "conexión TCP local");
            var server = (IPEndPoint)dns.Client.LocalEndPoint!;
            Check(await Net.Dns(server, "prueba.example", 1000) >= 0, "DNS contra el servidor local");
            Check(await Net.Dns(server, "prueba.example", 1000) >= 0, "segunda consulta DNS");
            Equal(3, queries, "paquetes DNS: el perdido, su reintento y la segunda consulta (nada de memoria)");
            Equal(-1.0, await Net.Dns((IPEndPoint)mute.Client.LocalEndPoint!, "prueba.example", 300), "DNS mudo");

            listener.Stop();
            Equal(-1.0, await Net.Tcp(IPAddress.Loopback, port, 500), "TCP a un puerto cerrado");

            var gone = new Link("{00000000-0000-0000-0000-000000000000}", -1, true, IPAddress.Loopback);
            Equal((-1L, -1L), Net.Bytes(gone), "bytes de una placa que no está");
            Check(Net.Wifi(gone) == null, "Wi-Fi de una placa que no está");
            Equal("", Net.Mac(IPAddress.Loopback), "dirección física de algo que no es un módem");

            // 192.0.2.1 está reservada para ejemplos: nadie contesta.
            var clock = Stopwatch.StartNew();
            Check(await Net.HomeBytes(IPAddress.Parse("192.0.2.1")) == null, "contadores de un módem que no está");
            Check(clock.Elapsed.TotalSeconds < 3, "HomeBytes pasó su límite de 2 s");
        }
        finally { listener.Stop(); }
    }

    static async Task T_Net_DnsAnswer()
    {
        // Servidor DNS de mentira en esta misma PC: contesta con la consulta marcada como respuesta.
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)server.Client.LocalEndPoint!;
        async Task<double> Answer(byte answers, byte error)
        {
            var asked = Net.Dns(endpoint, "www.example.com", 2000);
            var query = await server.ReceiveAsync();
            var reply = query.Buffer.ToArray();
            (reply[2], reply[3], reply[7]) = (0x81, error, answers);
            await server.SendAsync(reply, query.RemoteEndPoint);
            return await asked;
        }
        Check(await Answer(1, 0) >= 0, "no midió una respuesta buena");
        Equal(-1.0, await Answer(0, 3), "un nombre que no existe no es una respuesta");
        Equal(-1.0, await Net.Dns(endpoint, "www.example.com", 200), "sin respuesta");
    }

    static void T_Net_parsers()
    {
        var xml = "<u:R><NewTotalBytesSent xmlns:dt=\"x\" dt:dt=\"ui4\">-2</NewTotalBytesSent></u:R>";
        Equal(4294967294u, unchecked((uint)Net.SoapNumber(xml, "NewTotalBytesSent")!.Value), "contador con signo");
        Check(Net.SoapNumber("<html>error</html>", "NewUptime") == null, "respuesta que no es UPnP");

        var list = Net.ParsePrograms("""
            [{"n":"","i":"\\device\\harddiskvolume3\\a\\chrome.exe","b":2000000},
             {"n":null,"i":"\\device\\harddiskvolume3\\b\\chrome.exe","b":1000000},
             {"n":"","i":"Microsoft.WindowsStore_8wekyb3d8bbwe","b":5000000},
             {"n":"","i":"","b":10}]
            """);
        Equal("Microsoft.WindowsStore=5;chrome=3", string.Join(";", list.Select(p => $"{p.Program}={p.MegaBytes:0}")), "programas");
        Equal(0, Net.ParsePrograms("no es json").Count, "salida rota");

        // ICMP bloqueado: la demora sale de TCP, y el que tarda 300 ms de más cuenta como perdido.
        var s = SpeedTest.Stats([(-1, 10), (-1, 12), (-1, 310), (-1, -1)]);
        Equal((12.0, 50.0), (s.Ms, s.Loss), "demora y pérdida");
    }

    // La línea de mentira: subida y bajada con velocidad conocida, compartida entre las conexiones.
    static async Task T_Speed_local()
    {
        using var slow = new FakeLine(down: 180, up: 17);
        using var fast = new FakeLine(down: 40, up: 100);
        var stages = new List<SpeedStage>();
        var a = SpeedTest.Run(true, false, new Inline(p => { if (!stages.Contains(p.Stage)) stages.Add(p.Stage); }), default, slow.Url);
        var b = SpeedTest.Run(true, true, null, default, fast.Url);
        var (first, second) = (await a, await b);

        Near(180, first.Down, "bajada a 180");
        Near(17, first.Up, "subida a 17");
        Near(40, second.Down, "bajada a 40");
        Near(100, second.Up, "subida a 100");
        Check(first.IdleMs >= 0 && first.DownMs >= 0 && first.UpMs >= 0 && first.LossPct == 0, "faltan las demoras");
        Check(!first.Auto && second.Auto && first.MegaBytes > 30, "datos del resultado");
        Equal("Idle,Down,Up,Done", string.Join(",", stages), "etapas informadas");

        static void Near(double real, double got, string what) =>
            Check(Math.Abs(got - real) <= real * 0.1, $"{what}: dio {got} Mbps");
    }

    static async Task T_Speed_errors()
    {
        await Task.WhenAll(
            Fails("no hay bajada y sigue la conexión", new FakeLine(100, 100) { StallDownAfter = 0.8 }, "bajada"),
            Fails("se cae a mitad de la subida", new FakeLine(100, 16) { DieOnUpAfter = 0.8 }, "subida"),
            Fails("la compu duerme en la bajada", new FakeLine(100, 100), "bajada", Nap(SpeedStage.Down)),
            Fails("la compu duerme en la subida", new FakeLine(100, 100), "subida", Nap(SpeedStage.Up)),
            Blocked(429, 120, 120),
            Blocked(403, null, 1800),
            Cancel(SpeedStage.Idle), Cancel(SpeedStage.Down), Cancel(SpeedStage.Up));

        static Inline Nap(SpeedStage stage)
        {
            var slept = false;
            return new(p =>
            {
                if (p.Stage != stage || p.Fraction < 0.3 || slept) return;
                slept = true;
                Thread.Sleep(1500);
            });
        }

        static async Task Fails(string what, FakeLine line, string word, Inline? progress = null)
        {
            using var _ = line;
            try
            {
                var r = await SpeedTest.Run(true, false, progress, default, line.Url);
                Check(false, $"{what}: dio un número ({r.Down}/{r.Up}) en vez de un error");
            }
            catch (IOException e) { Check(e.Message.Contains(word), $"{what}: {e.Message}"); }
        }

        static async Task Blocked(int status, int? retryAfter, int seconds)
        {
            using var line = new FakeLine(100, 100) { Status = status, RetryAfter = retryAfter };
            try
            {
                await SpeedTest.Run(true, false, null, default, line.Url);
                Check(false, $"{status}: no avisó el bloqueo");
            }
            catch (SpeedBlockedException e)
            {
                Check(Math.Abs((e.Until - DateTime.Now).TotalSeconds - seconds) < 15, $"{status}: espera hasta {e.Until:HH:mm:ss}");
            }
        }

        static async Task Cancel(SpeedStage stage)
        {
            using var line = new FakeLine(100, 16);
            using var cts = new CancellationTokenSource();
            var since = new Stopwatch();
            var progress = new Inline(p =>
            {
                if (p.Stage != stage || p.Fraction < 0.3 || since.IsRunning) return;
                since.Start();
                cts.Cancel();
            });
            try
            {
                await SpeedTest.Run(true, false, progress, cts.Token, line.Url);
                Check(false, $"cancelar en {stage}: terminó igual");
            }
            catch (OperationCanceledException)
            {
                Check(since.IsRunning && since.Elapsed.TotalSeconds < 1, $"cancelar en {stage} tardó {since.ElapsedMilliseconds} ms");
            }
        }
    }

    sealed class Inline(Action<SpeedProgress> report) : IProgress<SpeedProgress>
    {
        public void Report(SpeedProgress value) => report(value);
    }

    // Lo mínimo de HTTP/1.1 para __down y __up, frenado a una velocidad exacta y con 30 ms de demora.
    sealed class FakeLine : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource life = new();
        readonly Pacer down, up;

        public int Status = 200;
        public int? RetryAfter;
        public double StallDownAfter = double.MaxValue, DieOnUpAfter = double.MaxValue;
        public Uri Url { get; }

        public FakeLine(double down, double up)
        {
            (this.down, this.up) = (new(down), new(up));
            listener.Start();
            Url = new Uri($"http://{listener.LocalEndpoint}/");
            _ = Accept();
        }

        async Task Accept()
        {
            try
            {
                while (true) _ = Serve(await listener.AcceptTcpClientAsync(life.Token));
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        async Task Serve(TcpClient client)
        {
            using var _ = client;
            var ct = life.Token;
            try
            {
                client.ReceiveBufferSize = 1 << 20; // búfer grande: el cliente "envía" mucho antes de que llegue
                var stream = client.GetStream();
                var buffer = new byte[16 * 1024];
                var have = 0;
                while (true)
                {
                    int headerEnd;
                    while ((headerEnd = buffer.AsSpan(0, have).IndexOf("\r\n\r\n"u8)) < 0)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(have), ct);
                        if (n == 0) return;
                        have += n;
                    }
                    var head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                    var lengthLine = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    var body = lengthLine == null ? 0 : int.Parse(lengthLine[15..]);
                    var extra = have - headerEnd - 4; // cuerpo que ya vino con los encabezados
                    have = 0;

                    if (head.StartsWith("POST"))
                    {
                        await up.Wait(extra, ct);
                        for (var left = body - extra; left > 0;)
                        {
                            var n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left)), ct);
                            if (n == 0) return;
                            left -= n;
                            await up.Wait(n, ct);
                            if (up.Seconds > DieOnUpAfter)
                            {
                                life.Cancel();
                                listener.Stop();
                                return;
                            }
                        }
                    }
                    await Task.Delay(30, ct);

                    var send = head.StartsWith("GET") ? int.Parse(head.Split(' ')[1].Split('=')[1]) : 2;
                    var retry = RetryAfter == null ? "" : $"Retry-After: {RetryAfter}\r\n";
                    if (Status != 200) send = 0;
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {Status} X\r\n{retry}Content-Length: {send}\r\n\r\n"), ct);
                    for (var left = send; left > 0;)
                    {
                        var n = Math.Min(buffer.Length, left);
                        if (head.StartsWith("GET"))
                        {
                            await down.Wait(n, ct);
                            if (down.Seconds > StallDownAfter) await Task.Delay(Timeout.Infinite, ct);
                        }
                        await stream.WriteAsync(buffer.AsMemory(0, n), ct);
                        left -= n;
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { }
        }

        public void Dispose()
        {
            life.Cancel();
            listener.Stop();
        }

        // Reparte turnos sobre un reloj propio: la imprecisión de Task.Delay no se acumula.
        sealed class Pacer(double mbps)
        {
            readonly Stopwatch clock = new();
            double next;

            public double Seconds => clock.Elapsed.TotalSeconds;

            public Task Wait(int bytes, CancellationToken ct)
            {
                double wait;
                lock (this)
                {
                    clock.Start();
                    var now = clock.Elapsed.TotalSeconds;
                    next = Math.Max(next, now - 0.03) + bytes * 8 / 1e6 / mbps;
                    wait = next - now;
                }
                return wait > 0.002 ? Task.Delay(TimeSpan.FromSeconds(wait), ct) : Task.CompletedTask;
            }
        }
    }
}
