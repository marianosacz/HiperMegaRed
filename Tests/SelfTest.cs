using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace HiperMegaRed;

// MS: 2026-12-22: cada prueba es un método estático "T_..." en un archivo parcial de Tests; con eso alcanza para que corra.
static partial class SelfTest
{
    static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

    static void Equal<T>(T expected, T actual, string what) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: esperaba '{expected}', dio '{actual}'");

    // Devuelve cuántas fallaron. only = parte del nombre, para correr una sola.
    public static async Task<int> Run(Action<string> print, string? only = null)
    {
        var realFolder = DataFolder.Path;
        int ok = 0, bad = 0;
        foreach (var m in typeof(SelfTest).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (!m.Name.StartsWith("T_") || (only != null && !m.Name.Contains(only, StringComparison.OrdinalIgnoreCase))) continue;
            // MS: 2026-12-22: las pruebas nunca leen ni escriben los datos reales.
            DataFolder.Path = Path.Combine(Path.GetTempPath(), "HiperMegaRed-prueba-" + Guid.NewGuid().ToString("N"));
            var clock = Stopwatch.StartNew();
            string? error = null;
            try { if (m.Invoke(null, null) is Task t) await t.WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (Exception e) { error = (e is TargetInvocationException { InnerException: { } inner } ? inner : e).Message; }
            if (error == null) ok++; else bad++;
            print($"{(error == null ? "OK   " : "FALLA")} {m.Name[2..]} ({clock.ElapsedMilliseconds} ms){(error == null ? "" : ": " + error)}");
            try { Directory.Delete(DataFolder.Path, true); } catch (IOException) { }
        }
        DataFolder.Path = realFolder;
        print($"{ok} bien, {bad} mal");
        return bad;
    }
}
