using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HiperMegaRed;

sealed record Link(string Id, int Index, bool Wifi, IPAddress Gateway, double Mbps = 0);
sealed record WifiInfo(int Rssi, int MHz);

// MS: 2026-12-22: nada de acá lanza por culpa de la red: ante cualquier falla devuelve null, -1 o false.
static class Net
{
    public static Link? Current()
    {
        var found = new List<Link>();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var ip = n.GetIPProperties();
                    var gateway = ip.GatewayAddresses.Select(g => g.Address)
                        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                    if (gateway == null || !ip.UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork)) continue;
                    found.Add(new Link(n.Id, ip.GetIPv4Properties().Index, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211, gateway, Math.Max(0, n.Speed / 1e6)));
                }
                catch (NetworkInformationException) { } // la placa se fue o se quedó sin IPv4 mientras la mirábamos
            }
            // MS: 2026-12-22: con varias placas, la ruta que elige Windows para salir es la de menor métrica.
            if (found.Count > 1 && GetBestInterface(0x01010101, out var best) == 0)
                return found.FirstOrDefault(l => l.Index == best) ?? found[0];
        }
        catch (NetworkInformationException) { }
        return found.FirstOrDefault();
    }

    public static WifiInfo? Wifi(Link link)
    {
        try
        {
            if (!link.Wifi || !Guid.TryParse(link.Id, out var guid) || WlanOpenHandle(2, 0, out _, out var handle) != 0) return null;
            try
            {
                // MS: 2026-12-22: opcode 19 (realtime_connection_quality) es el único que da señal y canal sin pedir ubicación.
                if (WlanQueryInterface(handle, guid, 19, 0, out var size, out var data, 0) != 0) return null;
                try
                {
                    if (size < 40 || Marshal.ReadInt32(data, 20) < 1) return null; // sin ningún enlace
                    var mhz = Marshal.ReadInt32(data, 28);
                    if (mhz > 100_000) mhz /= 1000; // la documentación dice kHz; en la placa probada vino en MHz
                    return new WifiInfo(Marshal.ReadInt32(data, 36), mhz);
                }
                finally { WlanFreeMemory(data); }
            }
            finally { WlanCloseHandle(handle, 0); }
        }
        catch (Exception) { return null; }
    }

    public static async Task<double> Ping(IPAddress ip, int timeoutMs)
    {
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            var reply = await ping.SendPingAsync(ip, timeoutMs);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : -1;
        }
        catch (Exception) { return -1; }
    }

    public static async Task<double> Tcp(IPAddress ip, int port, int timeoutMs)
    {
        try
        {
            using var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var limit = new CancellationTokenSource(timeoutMs);
            var clock = Stopwatch.StartNew();
            await socket.ConnectAsync(ip, port, limit.Token);
            return clock.Elapsed.TotalMilliseconds;
        }
        catch (Exception) { return -1; }
    }

    public static async Task<IPAddress?> IspHop()
    {
        var outside = IPAddress.Parse("1.1.1.1");
        for (var i = 0; i < 3; i++)
        {
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                // TTL 2: el primer salto es el módem y el segundo ya es del proveedor, que contesta "se venció".
                var reply = await ping.SendPingAsync(outside, TimeSpan.FromSeconds(1), new byte[32], new PingOptions(2, true));
                if (reply.Status == IPStatus.TtlExpired) return reply.Address;
            }
            catch (Exception) { }
        }
        return null;
    }

    public static Task<double> Dns(IPAddress server, string host, int timeoutMs) => Dns(new IPEndPoint(server, 53), host, timeoutMs);

    // MS: 2026-12-22: la consulta se arma a mano porque System.Net.DnsResolver contesta de la caché de Windows
    // (daba 0 ms sin tocar el servidor), y acá se trata justamente de saber si el servidor responde y cuánto tarda.
    internal static async Task<double> Dns(IPEndPoint server, string host, int timeoutMs)
    {
        try
        {
            var query = new List<byte> { 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 }; // id, "resolvé vos", una pregunta
            foreach (var label in host.TrimEnd('.').Split('.'))
            {
                if (label.Length is 0 or > 63) return -1;
                query.Add((byte)label.Length);
                query.AddRange(Encoding.ASCII.GetBytes(label));
            }
            query.AddRange([0, 0, 1, 0, 1]); // fin del nombre, tipo A, clase Internet
            var packet = query.ToArray();
            RandomNumberGenerator.Fill(packet.AsSpan(0, 2));

            using var udp = new UdpClient(server.AddressFamily);
            udp.Connect(server);
            var clock = Stopwatch.StartNew();
            // Un reintento a mitad de plazo, como hace Windows: un paquete perdido no es un DNS caído.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var limit = new CancellationTokenSource(timeoutMs / 2);
                try
                {
                    await udp.SendAsync(packet, limit.Token);
                    while (true)
                    {
                        var reply = (await udp.ReceiveAsync(limit.Token)).Buffer;
                        if (reply.Length < 12 || reply[0] != packet[0] || reply[1] != packet[1] || (reply[2] & 0x80) == 0) continue;
                        // Sin error y con alguna respuesta.
                        return (reply[3] & 0x0F) == 0 && (reply[6] | reply[7]) != 0 ? clock.Elapsed.TotalMilliseconds : -1;
                    }
                }
                catch (OperationCanceledException) { }
            }
            return -1;
        }
        catch (Exception) { return -1; }
    }

    // (-1, -1) = la placa ya no está.
    public static (long Down, long Up) Bytes(Link link)
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == link.Id);
            if (nic == null) return (-1, -1);
            var stats = nic.GetIPStatistics();
            return (stats.BytesReceived, stats.BytesSent);
        }
        catch (Exception) { return (-1, -1); }
    }

    // UPnP del módem, sin clave. Sin proxy: es un equipo de la casa.
    static readonly HttpClient Upnp = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
    { MaxResponseContentBufferSize = 64 * 1024 };

    public static async Task<(uint Down, uint Up)?> HomeBytes(IPAddress gateway)
    {
        using var limit = new CancellationTokenSource(2000);
        // MS: 2026-12-22: el CGA2121 informa los sentidos al revés: "Sent" es lo que baja a la casa.
        var down = SoapNumber(await Soap(gateway, "WANCommonInterfaceConfig", "GetTotalBytesSent", limit.Token), "NewTotalBytesSent");
        if (down == null) return null;
        var up = SoapNumber(await Soap(gateway, "WANCommonInterfaceConfig", "GetTotalBytesReceived", limit.Token), "NewTotalBytesReceived");
        // Son contadores de 32 bits con signo: el recorte los deja listos para restar módulo 2^32.
        return up == null ? null : (unchecked((uint)down.Value), unchecked((uint)up.Value));
    }

    public static async Task<TimeSpan?> ModemUptime(IPAddress gateway)
    {
        using var limit = new CancellationTokenSource(2000);
        var seconds = SoapNumber(await Soap(gateway, "WANIPConnection", "GetStatusInfo", limit.Token), "NewUptime");
        return seconds is >= 0 and <= uint.MaxValue ? TimeSpan.FromSeconds(seconds.Value) : null;
    }

    // Dirección física del módem: distingue el de la casa de otro igual. "" = no se sabe.
    public static string Mac(IPAddress gateway)
    {
        var (mac, size) = (new byte[6], 6);
        return SendARP(BitConverter.ToInt32(gateway.GetAddressBytes()), 0, mac, ref size) == 0 && mac.Any(b => b != 0) ? Convert.ToHexString(mac) : "";
    }

    [DllImport("iphlpapi.dll")]
    static extern int SendARP(int target, int source, byte[] mac, ref int size);

    static async Task<string> Soap(IPAddress gateway, string service, string action, CancellationToken ct)
    {
        try
        {
            var urn = $"urn:schemas-upnp-org:service:{service}:1";
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{gateway}/{service}")
            {
                Content = new StringContent("<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                    "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
                    $"<u:{action} xmlns:u=\"{urn}\"></u:{action}></s:Body></s:Envelope>", Encoding.UTF8, "text/xml"),
            };
            request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{urn}#{action}\"");
            request.Headers.ConnectionClose = true; // entre consultas pasa hasta un minuto: nada de conexiones viejas
            using var response = await Upnp.SendAsync(request, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : "";
        }
        catch (Exception) { return ""; }
    }

    internal static long? SoapNumber(string xml, string tag) =>
        long.TryParse(Regex.Match(xml, $@"<{tag}(?:\s[^>]*)?>\s*(-?\d+)\s*<").Groups[1].Value, CultureInfo.InvariantCulture, out var n) ? n : null;

    // Consumo acumulado por programa. Vacío = no se pudo saber.
    public static async Task<IReadOnlyList<(string Program, double MegaBytes)>> TopPrograms(TimeSpan window)
    {
        try
        {
            var seconds = ((long)Math.Clamp(window.TotalSeconds, 1, 2_592_000)).ToString(CultureInfo.InvariantCulture);
            var utf8 = new UTF8Encoding(false);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -Command -")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = utf8,
                StandardOutputEncoding = utf8,
            };
            using var process = Process.Start(start)!;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var errors = process.StandardError.ReadToEndAsync(limit.Token);
                // MS: 2026-12-22: "-Command -" ejecuta línea por línea, así que cada instrucción va entera en la suya.
                await process.StandardInput.WriteAsync(Script.Replace("SECONDS", seconds).AsMemory(), limit.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(limit.Token);
                await errors;
                return ParsePrograms(await output);
            }
            finally
            {
                if (!process.HasExited) process.Kill(true);
            }
        }
        catch (Exception) { return []; }
    }

    const string Script = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $null = [Windows.Networking.Connectivity.NetworkInformation,Windows,ContentType=WindowsRuntime]
        $null = [Windows.Networking.Connectivity.AttributedNetworkUsage,Windows,ContentType=WindowsRuntime]
        $states = [Windows.Networking.Connectivity.NetworkUsageStates,Windows,ContentType=WindowsRuntime]::new()
        $connection = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
        $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
        $call = $connection.GetAttributedNetworkUsageAsync([DateTimeOffset]::Now.AddSeconds(-SECONDS), [DateTimeOffset]::Now, $states)
        $task = $asTask.MakeGenericMethod([System.Collections.Generic.IReadOnlyList[Windows.Networking.Connectivity.AttributedNetworkUsage]]).Invoke($null, @($call))
        $null = $task.Wait(15000)
        $rows = @($task.Result | ForEach-Object { @{ n = $_.AttributionName; i = $_.AttributionId; b = $_.BytesReceived + $_.BytesSent } })
        ConvertTo-Json -InputObject $rows -Compress

        """;

    internal static IReadOnlyList<(string Program, double MegaBytes)> ParsePrograms(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.Trim().TrimStart('\uFEFF'));
            return doc.RootElement.EnumerateArray()
                .Select(e => (Program: ProgramName(e.GetProperty("n").GetString(), e.GetProperty("i").GetString()), Bytes: e.GetProperty("b").GetDouble()))
                .GroupBy(e => e.Program, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Program: g.Key, MegaBytes: g.Sum(e => e.Bytes) / 1e6))
                .Where(e => e.MegaBytes >= 0.1)
                .OrderByDescending(e => e.MegaBytes)
                .ToList();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return []; }
    }

    // El id es la ruta del .exe o el nombre del paquete de la Tienda (Nombre_hash).
    static string ProgramName(string? name, string? id)
    {
        if (!string.IsNullOrWhiteSpace(name)) return name;
        if (string.IsNullOrWhiteSpace(id)) return "Otros";
        return id.Contains('\\') ? Path.GetFileNameWithoutExtension(id) : id.Split('_')[0];
    }

    static readonly Lock CallLock = new();
    static IntPtr callHandle;
    static Guid callInterface;

    // Se vuelve a preguntar porque Windows apaga el modo solo si la placa se desconecta.
    public static bool CallMode
    {
        get
        {
            lock (CallLock)
            {
                try
                {
                    if (callHandle == 0 || WlanQueryInterface(callHandle, callInterface, 3, 0, out _, out var data, 0) != 0) return false;
                    try { return Marshal.ReadInt32(data) != 0; }
                    finally { WlanFreeMemory(data); }
                }
                catch (Exception) { return false; }
            }
        }
    }

    public static bool SetCallMode(bool on)
    {
        lock (CallLock)
        {
            try
            {
                if (!on)
                {
                    ReleaseCallMode();
                    return true;
                }
                if (Current() is not { Wifi: true } link || !Guid.TryParse(link.Id, out var guid)) return false;
                if (callHandle == 0 && WlanOpenHandle(2, 0, out _, out callHandle) != 0) return false;
                callInterface = guid;
                // MS: 2026-12-22: opcode 3 (media_streaming_mode), un BOOL. Vale mientras el handle siga abierto:
                // si el programa se cierra o se cae, Windows lo deshace solo.
                if (WlanSetInterface(callHandle, guid, 3, sizeof(int), 1, 0) == 0) return true;
                ReleaseCallMode();
                return false;
            }
            catch (Exception) { return false; }
        }
    }

    static void ReleaseCallMode()
    {
        if (callHandle == 0) return;
        WlanSetInterface(callHandle, callInterface, 3, sizeof(int), 0, 0);
        WlanCloseHandle(callHandle, 0);
        callHandle = 0;
    }

    public static bool Metered()
    {
        try
        {
            var manager = (INetworkCostManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!)!;
            try
            {
                manager.GetCost(out var cost, 0);
                return (cost & 0x50006) != 0; // tope fijo, por consumo, tope superado o roaming
            }
            finally { Marshal.ReleaseComObject(manager); }
        }
        catch (Exception) { return false; }
    }

    [ComImport, Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface INetworkCostManager
    {
        void GetCost(out uint cost, IntPtr destination);
    }

    [DllImport("iphlpapi.dll")] static extern int GetBestInterface(uint destination, out int index);
    [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(int version, IntPtr reserved, out int negotiated, out IntPtr handle);
    [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern int WlanQueryInterface(IntPtr handle, in Guid guid, int opcode, IntPtr reserved, out int size, out IntPtr data, IntPtr valueType);
    [DllImport("wlanapi.dll")] static extern int WlanSetInterface(IntPtr handle, in Guid guid, int opcode, int size, in int data, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr memory);
}
