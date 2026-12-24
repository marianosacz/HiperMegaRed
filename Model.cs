using System.Globalization;
using System.IO;

namespace HiperMegaRed;

enum Health { Unknown, Good, Slow, Down }
enum Level { Good, Fair, Bad, Unknown }

// Dónde está el problema. Home = la línea está ocupada por equipos de la casa.
enum Spot { None, Pc, Wifi, Modem, Isp, Dns, Home }

enum Advice { None, RestartModem, CopyReport, OpenTweaks }

sealed record Diagnosis(Health Health, Spot Spot, string Title, string Detail, Advice Advice);

// Mbps. Much = más de lo que gasta una casa en la que nadie está usando internet.
readonly record struct Rates(double Down, double Up) { public bool Much => Math.Max(Down, Up) > 5; }

// Una pasada del vigía. Milisegundos: -1 = no respondió, NaN = no se midió en esta pasada.
readonly record struct Tick(DateTime At, bool Link, double Modem, double Isp, double NetA, double NetB, double Tcp, bool? Dns, Rates Pc, Rates? Home);

// Resumen de un minuto: es lo que se guarda y se grafica. Pérdidas en %, tiempos en ms, tráfico en Mbps; NaN = sin dato.
readonly record struct Minute(DateTime At, int Ticks, double LossModem, double LossIsp, double LossNet, double MsModem, double MsNet, double MsNetP95, double PcDown, double PcUp, double HomeDown, double HomeUp);

// Ours = lo provocó un reinicio pedido desde el programa. AtLeast = se dejó de mirar antes de que terminara: duró eso o más.
sealed record Outage(DateTime Start, DateTime End, Spot Spot, bool Ours, bool AtLeast = false)
{
    public string Lasted(Func<TimeSpan, string> words) => (AtLeast ? "al menos " : "") + words(End - Start);
}

// InUse = lo que la casa ya venía usando. WifiMbps = velocidad del enlace; 0 = por cable o no se sabe.
sealed record SpeedResult(DateTime At, double Down, double Up, double IdleMs, double DownMs, double UpMs, double JitterMs, double LossPct, double MegaBytes, bool Auto,
    Rates InUse = default, double WifiMbps = 0)
{
    // MS: 2026-12-22: por un Wi-Fi pasa poco más de la mitad de lo que dice su enlace: uno de 72 megas no llega nunca a 300.
    public double WifiTop => WifiMbps * .6;
    public bool WifiShort(double plan) => WifiMbps > 0 && WifiTop < plan * .7;
}

enum SpeedStage { Idle, Down, Up, Done }
readonly record struct SpeedProgress(SpeedStage Stage, double Fraction, double Mbps, double Ms);

sealed class SpeedBlockedException(DateTime until) : Exception($"El servidor de medición pide esperar hasta las {until:HH:mm}.")
{
    public DateTime Until => until;
}

sealed record DownChannel(int Id, double Snr, double Power);
sealed record UpChannel(int Id, double Power);
sealed record ModemEvent(DateTime? At, string Id);   // sin el texto, que trae direcciones MAC

// Listas vacías o null = el módem no informa ese dato.
sealed record ModemInfo(DateTime At, TimeSpan? Uptime, IReadOnlyList<DownChannel> Down, IReadOnlyList<UpChannel> Up, IReadOnlyList<ModemEvent> Events);

enum RestartStage { Sending, Sent, ModemOff, ModemOn, InternetBack }
sealed record RestartResult(bool Restarted, TimeSpan Elapsed, string Message, bool Slept = false);   // Slept: la compu durmió en el medio

enum TweakState { Good, CanImprove, Applied, Info, Unavailable }

// Button = null cuando no hay nada para tocar.
sealed record Tweak(string Id, string Title, string Why, TweakState State, string Detail, string? Button, bool Admin, bool CanUndo);

// Números y tiempos como los lee la persona.
static class Format
{
    public static readonly CultureInfo Ar = CultureInfo.GetCultureInfo("es-AR");

    // Con coma y sin decimales de más: 177, 16, 3,4.
    public static string Number(double v) => v >= 0 ? v.ToString(v < 10 ? "0.#" : "0", Ar) : "–";

    // "45 segundos", "3 minutos", "1 hora y 5 minutos"
    public static string Long(TimeSpan time)
    {
        static string Count(int n, string one) => $"{n} {one}{(n == 1 ? "" : "s")}";
        if (time.TotalSeconds < 59.5) return Count((int)Math.Round(time.TotalSeconds), "segundo");
        var minutes = (int)Math.Round(time.TotalMinutes);
        return minutes < 60 ? Count(minutes, "minuto") : Count(minutes / 60, "hora") + (minutes % 60 == 0 ? "" : " y " + Count(minutes % 60, "minuto"));
    }

    // "45 s", "3 min", "1 h 5 min", "2 días 3 h"
    public static string Short(TimeSpan time)
    {
        if (time.TotalSeconds < 59.5) return $"{time.TotalSeconds:0} s";
        var minutes = (int)Math.Round(time.TotalMinutes);
        return minutes < 60 ? $"{minutes} min" : minutes < 2880 ? $"{minutes / 60} h {minutes % 60} min" : $"{minutes / 1440} días {minutes / 60 % 24} h";
    }
}

// Carpeta de datos del programa. Las pruebas la apuntan a una temporal.
static class DataFolder
{
    public static string Path { get; set; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HiperMegaRed");

    public static string File(string name)
    {
        Directory.CreateDirectory(Path);
        return System.IO.Path.Combine(Path, name);
    }

    // MS: 2026-12-22: se escribe aparte y se reemplaza, para que un corte de luz no deje el archivo por la mitad.
    public static void Write(string name, string text)
    {
        var file = File(name);
        System.IO.File.WriteAllText(file + ".tmp", text);
        System.IO.File.Move(file + ".tmp", file, true);
    }
}
