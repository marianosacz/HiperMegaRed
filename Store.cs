using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace HiperMegaRed;

sealed class Settings
{
    const string FileName = "ajustes.json";

    public const string DefaultProvider = "tu proveedor";

    public string Provider { get; set; } = DefaultProvider;
    public double PlanDown { get; set; }          // megas; 0 = no se sabe
    public double PlanUp { get; set; }
    public bool ModemReady { get; set; }          // la clave ya funcionó una vez
    public string ModemMac { get; set; } = "";    // en qué módem; "" = no se sabe
    public int AutoTests { get; set; } = 2;       // por día: 0, 2 o 4
    public bool NotifyCuts { get; set; } = true;
    public DateTime? SpeedBlockedUntil { get; set; }
    public DateTime? LastRestart { get; set; }
    public double RestartSeconds { get; set; }    // cuánto tardó el último reinicio; 0 = no se sabe
    public bool TrayNoticeShown { get; set; }

    public static Settings Load()
    {
        var file = DataFolder.File(FileName);
        try
        {
            if (!File.Exists(file)) return new();
            var s = JsonSerializer.Deserialize<Settings>(Disk.Retry(() => File.ReadAllText(file))) ?? throw new JsonException();
            s.Normalize();
            return s;
        }
        catch (JsonException)
        {
            Disk.Retry(() => File.Copy(file, file + ".roto", true));
            return new();
        }
    }

    public void Save()
    {
        Normalize();
        lock (Disk.Gate) Disk.Retry(() => DataFolder.Write(FileName, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })));
    }

    void Normalize()
    {
        static double Positive(double v) => double.IsFinite(v) && v > 0 ? v : 0;
        Provider = string.IsNullOrWhiteSpace(Provider) ? DefaultProvider : Provider.Trim();
        ModemMac ??= "";
        PlanDown = Positive(PlanDown);
        PlanUp = Positive(PlanUp);
        RestartSeconds = Positive(RestartSeconds);
        if (AutoTests is not (0 or 2 or 4)) AutoTests = 2;
    }
}

static class Disk
{
    public static readonly Lock Gate = new();

    // MS: 2026-12-22: el antivirus o una copia de seguridad pueden tener el archivo tomado un instante.
    public static T Retry<T>(Func<T> action)
    {
        for (var i = 0; ; i++)
            try { return action(); }
            catch (Exception e) when (i < 4 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
    }

    public static void Retry(Action action) => Retry(() => { action(); return 0; });
}

// Usuario y clave del módem en el Administrador de credenciales de Windows. Los dos pueden ir vacíos.
static class ModemLogin
{
    const string Name = "HiperMegaRed/modem";
    const int Generic = 1, LocalMachine = 2, NotFound = 1168;

    public static (string User, string Password)? Load() => Load(Name);
    public static void Save(string user, string password) => Save(Name, user, password);
    public static void Delete() => Delete(Name);

    // null = no hay nada guardado, o Windows no lo deja leer: en los dos casos hay que volver a pedirla.
    internal static (string User, string Password)? Load(string target)
    {
        if (!CredRead(target, Generic, 0, out var p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<Credential>(p);
            return (c.UserName ?? "", c.BlobSize == 0 ? "" : Marshal.PtrToStringUni(c.Blob, c.BlobSize / 2));
        }
        finally { CredFree(p); }
    }

    internal static void Save(string target, string user, string password)
    {
        var blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var c = new Credential { Type = Generic, TargetName = target, BlobSize = password.Length * 2, Blob = blob, Persist = LocalMachine, UserName = user };
            if (!CredWrite(c, 0)) throw new Win32Exception();
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    internal static void Delete(string target)
    {
        if (!CredDelete(target, Generic, 0) && Marshal.GetLastPInvokeError() is var error && error != NotFound) throw new Win32Exception(error);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public int Flags, Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int BlobSize;
        public IntPtr Blob;
        public int Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(in Credential credential, int flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, int type, int flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr credential);
}

// Tres CSV: una línea por dato, cultura invariable y hora local. Lo que no se entiende se saltea.
static class History
{
    public const string SpeedsFile = "mediciones.csv";
    const string OutagesFile = "cortes.csv", MinutesFile = "minutos.csv", Iso = "yyyy-MM-ddTHH:mm:ss";

    public static void Add(SpeedResult r) => Append(SpeedsFile, r.At, r.Down, r.Up, r.IdleMs, r.DownMs, r.UpMs, r.JitterMs, r.LossPct, r.MegaBytes, r.Auto, r.InUse.Down, r.InUse.Up, r.WifiMbps);
    public static void Add(Outage o) => Append(OutagesFile, o.Start, o.End, o.Spot, o.Ours, o.AtLeast);
    public static void Add(Minute m) => Append(MinutesFile, m.At, m.Ticks, m.LossModem, m.LossIsp, m.LossNet, m.MsModem, m.MsNet, m.MsNetP95, m.PcDown, m.PcUp, m.HomeDown, m.HomeUp);

    public static List<SpeedResult> Speeds(DateTime since) => Read(SpeedsFile, 13, since,
        f => new SpeedResult(Date(f[0]), Num(f[1]), Num(f[2]), Num(f[3]), Num(f[4]), Num(f[5]), Num(f[6]), Num(f[7]), Num(f[8]), bool.Parse(f[9]),
            new(Num(f[10]), Num(f[11])), Num(f[12])), r => r.At);

    // Entra también el corte que empezó antes y terminó adentro del período.
    public static List<Outage> Outages(DateTime since) => Read(OutagesFile, 5, since,
        f => new Outage(Date(f[0]), Date(f[1]), Enum.IsDefined(Enum.Parse<Spot>(f[2])) ? Enum.Parse<Spot>(f[2]) : throw new FormatException(), bool.Parse(f[3]), bool.Parse(f[4])), o => o.End);

    public static List<Minute> Minutes(DateTime since) => Read(MinutesFile, 12, since,
        f => new Minute(Date(f[0]), int.Parse(f[1], CultureInfo.InvariantCulture), Num(f[2]), Num(f[3]), Num(f[4]), Num(f[5]), Num(f[6]), Num(f[7]), Num(f[8]), Num(f[9]), Num(f[10]), Num(f[11])), m => m.At);

    public static void Prune()
    {
        Keep(MinutesFile, DateTime.Now.AddDays(-30));
        Keep(SpeedsFile, DateTime.Now.AddYears(-1));
        Keep(OutagesFile, DateTime.Now.AddYears(-1));
    }

    static void Keep(string name, DateTime since)
    {
        lock (Disk.Gate)
        {
            var lines = Lines(name);
            // MS: 2026-12-22: se tira solo lo que se sabe viejo; una línea que no se entiende no se borra.
            var keep = lines.Where(l => !DateTime.TryParseExact(l.Split(',')[0], Iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) || at >= since).ToArray();
            if (keep.Length < lines.Length) Disk.Retry(() => DataFolder.Write(name, string.Concat(keep.Select(l => l + "\n"))));
        }
    }

    static void Append(string name, params object[] fields)
    {
        var line = string.Join(",", fields.Select(f => f switch
        {
            DateTime d => d.ToString(Iso, CultureInfo.InvariantCulture),
            double n => n.ToString("0.##", CultureInfo.InvariantCulture),
            _ => Convert.ToString(f, CultureInfo.InvariantCulture),
        })) + "\n";
        lock (Disk.Gate)
        {
            using var file = Disk.Retry(() => new FileStream(DataFolder.File(name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read));
            // Un corte de luz puede dejar la última línea por la mitad: que no arruine también esta.
            if (file.Length > 0)
            {
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != '\n') line = "\n" + line;
            }
            file.Write(Encoding.UTF8.GetBytes(line));
        }
    }

    static List<T> Read<T>(string name, int count, DateTime since, Func<string[], T> parse, Func<T, DateTime> date)
    {
        string[] lines;
        lock (Disk.Gate) lines = Lines(name);
        var found = new List<T>();
        foreach (var line in lines)
        {
            var fields = line.Split(',');
            if (fields.Length != count) continue;
            try { if (parse(fields) is var item && date(item) >= since) found.Add(item); }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { }
        }
        return found;
    }

    static string[] Lines(string name) =>
        DataFolder.File(name) is var file && File.Exists(file) ? Disk.Retry(() => File.ReadAllLines(file)) : [];

    static DateTime Date(string s) => DateTime.ParseExact(s, Iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);

    static double Num(string s) =>
        double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture) is var n && !double.IsInfinity(n) ? n : throw new FormatException();
}

// Texto para mandarle al proveedor. Los textos de los eventos del módem traen direcciones MAC: solo se cuentan.
static class Report
{
    // open: el corte que todavía sigue.
    public static string Build(DateTime since, Settings s, ModemInfo? modem, Outage? open = null)
    {
        var now = DateTime.Now;
        var text = new StringBuilder();
        void Line(FormattableString l) => text.Append(l.ToString(Format.Ar)).Append("\r\n");

        var outages = History.Outages(since);
        if (open != null) outages.Add(open = open with { End = now });
        var minutes = History.Minutes(since);
        var speeds = History.Speeds(since);
        Line($"INFORME DE LA CONEXIÓN A INTERNET - {s.Provider}");
        Line($"Del {since:dd/MM/yyyy HH:mm} al {now:dd/MM/yyyy HH:mm}, con {Format.Short(TimeSpan.FromMinutes(minutes.Count))} de control automático.");

        Line($"");
        Line($"PÉRDIDA DE DATOS (sin contar los cortes ni los momentos con la línea llena)");
        // MS: 2026-12-22: ni los cortes, ni los reinicios pedidos por la persona, ni lo que se pierde con la línea llena son una falla.
        // Cuánto da la línea se toma de la medición que valía en ese momento, igual que el diagnóstico.
        bool Full(Minute m)
        {
            var line = Judge.Line(speeds.LastOrDefault(r => r.At <= m.At) ?? speeds.FirstOrDefault(), s);
            return Judge.Full(new(m.HomeDown, m.HomeUp), line) || Judge.Full(new(m.PcDown, m.PcUp), line, true);
        }
        var normal = minutes.Where(m => !Full(m) && !outages.Any(o => m.At <= o.End && m.At.AddMinutes(1) >= o.Start)).ToList();
        Line($"- De la computadora al módem: {Loss(normal, m => m.LossModem)}");
        Line($"- Hasta el primer equipo de {s.Provider}: {Loss(normal, m => m.LossIsp)}");
        Line($"- Hasta internet (Cloudflare, Google y Quad9): {Loss(normal, m => m.LossNet)}");

        // Los de la placa apagada son de la compu: no se le reclaman al proveedor.
        var cuts = outages.Where(o => !o.Ours && o.Spot is Spot.Isp or Spot.Modem).ToList();
        Line($"");
        Line($"CORTES: {(cuts.Count == 0 ? "ninguno" : $"{cuts.Count}, {Format.Short(TimeSpan.FromTicks(cuts.Sum(o => (o.End - o.Start).Ticks)))} en total")}");
        foreach (var o in cuts.TakeLast(20))
            Line($"- {o.Start:dd/MM HH:mm}, {o.Lasted(Format.Short)}{(o == open ? " y sigue" : "")}: {(o.Spot == Spot.Isp ? "el módem respondía, sin salida a internet" : "el módem no respondía")}");
        if (cuts.Count > 20) Line($"(se muestran los últimos 20)");

        Line($"");
        Line($"MEDICIONES DE VELOCIDAD: {(speeds.Count == 0 ? "ninguna" : speeds.Count.ToString(Format.Ar))}");
        if (s.PlanDown > 0) Line($"Plan contratado: {s.PlanDown:0} megas de bajada{(s.PlanUp > 0 ? $" y {s.PlanUp:0} de subida" : "")}");
        // MS: 2026-12-22: lo que la casa ya usaba también llegó, y un Wi-Fi que no da para el plan no es culpa del proveedor.
        var fair = speeds.Where(r => !r.WifiShort(s.PlanDown)).ToList();
        if (fair.Count > 0)
        {
            var down = fair.Average(r => r.Down + r.InUse.Down);
            Line($"Promedio: {down:0} megas de bajada{(s.PlanDown > 0 ? $" ({100 * down / s.PlanDown:0} % del plan)" : "")} y {fair.Average(r => r.Up + r.InUse.Up):0} de subida");
        }
        foreach (var r in speeds.TakeLast(10))
            Line($"- {r.At:dd/MM HH:mm}: {r.Down:0} de bajada, {r.Up:0} de subida{(r.IdleMs >= 0 ? $", demora {r.IdleMs:0} ms" : "")}{(r.WifiShort(s.PlanDown) ? ", por un Wi-Fi que no da para más (no cuenta en el promedio)" : r.WifiMbps > 0 ? ", por Wi-Fi" : "")}{(r.InUse.Much ? $", mientras la casa usaba {r.InUse.Down:0} de bajada y {r.InUse.Up:0} de subida" : "")}");
        if (speeds.Count > 10) Line($"(se muestran las últimas 10)");

        if (modem != null && !(modem.At < s.LastRestart))   // lo de antes de un reinicio ya no vale
        {
            Line($"");
            Line($"MÓDEM (leído el {modem.At:dd/MM HH:mm})");
            if (modem.Uptime is { } up) Line($"- Encendido hace {Format.Short(up)}");
            var (downs, ups) = (modem.Down.Where(c => double.IsFinite(c.Power) && double.IsFinite(c.Snr)).ToList(), modem.Up.Where(c => double.IsFinite(c.Power)).ToList());
            if (downs.Count > 0)
                Line($"- Señal de bajada: {downs.Min(c => c.Power):0.0} a {downs.Max(c => c.Power):0.0} dBmV, SNR mínimo {downs.Min(c => c.Snr):0.0} dB, canales: {downs.Count}");
            if (ups.Count > 0)
                Line($"- Señal de subida: {ups.Min(c => c.Power):0.0} a {ups.Max(c => c.Power):0.0} dBmV, canales: {ups.Count}");
            foreach (var (ids, name) in new[] { ("R2.0 R5.0", "T3"), ("R4.0", "T4") })
            {
                var events = modem.Events.Where(e => ids.Split(' ').Contains(e.Id.Trim()) && (e.At == null || e.At >= since)).ToList();
                if (events.Count > 0) Line($"- Errores {name} del módem: {events.Count}{(events.Max(e => e.At) is { } at ? $", el último el {at:dd/MM HH:mm}" : "")}");
            }
        }
        return text.ToString();
    }

    static string Loss(List<Minute> minutes, Func<Minute, double> pick)
    {
        // MS: 2026-12-22: cada minuto vale lo mismo. Con la ventana abierta se mira más seguido, y se abre justo cuando anda mal.
        var known = minutes.Select(pick).Where(double.IsFinite).ToList();
        return known.Count == 0 ? "sin datos" : known.Average().ToString("0.0", Format.Ar) + " %";
    }
}
