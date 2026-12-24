using System.Diagnostics;

namespace HiperMegaRed;

static partial class SelfTest
{
    static readonly DateTime ChartStart = new(2026, 12, 1, 0, 0, 0);

    static Sample ChartSample(int minute, double value = 10, double loss = 0) =>
        new(ChartStart.AddMinutes(minute), value, value, value, value, value, loss);

    static void T_Chart_GroupKeepsHolesAndPeaks()
    {
        // 24 horas con la compu apagada de 6 a 12 y un solo minuto con 15 % de pérdida.
        var day = Enumerable.Range(0, 1440).Where(m => m is < 360 or >= 720).Select(m => ChartSample(m, loss: m == 100 ? 15 : 0)).ToArray();
        var points = ChartMath.Group(day, ChartStart, ChartStart.AddDays(1), TimeSpan.FromMinutes(1));
        Equal(200, points.Length, "puntos");
        Check(points.Where(p => p.At >= ChartStart.AddMinutes(367) && p.At < ChartStart.AddMinutes(712)).All(p => double.IsNaN(p.Down) && double.IsNaN(p.Loss) && double.IsNaN(p.Ms)), "el hueco tiene que quedar vacío");
        Equal(15.0, points.Max(p => p.LossPeak is var v && double.IsNaN(v) ? 0 : v), "pico");
        Check(points.Max(p => double.IsNaN(p.Loss) ? 0 : p.Loss) is > 0 and < 3, "el promedio baja el pico");
    }

    static void T_Chart_GroupMeanAndMedian()
    {
        Sample[] two = [ChartSample(0, 10), ChartSample(1, 20, loss: 40), ChartSample(2, 900, loss: double.NaN)];
        var p = ChartMath.Group(two, ChartStart, ChartStart.AddMinutes(3), TimeSpan.FromMinutes(3))[0];
        Equal((20.0, 40.0), (p.Loss, p.LossPeak), "pérdida: promedio de los minutos y el peor");
        Equal(20.0, p.Ms, "mediana");
        Equal(310.0, p.Down, "promedio");
    }

    static void T_Chart_CutsAreNotLoss()
    {
        var minutes = Enumerable.Range(0, 10).Select(m => ChartSample(m, loss: m is >= 3 and <= 5 ? 100 : 8)).ToArray();
        Outage cut = new(ChartStart.AddMinutes(3.5), ChartStart.AddMinutes(5.2), Spot.Isp, false);
        Equal("8,8,8,,,,8,8,8,8", string.Join(",", ChartMath.OutsideCuts(minutes, [cut], TimeSpan.FromMinutes(1)).Select(s => double.IsNaN(s.Loss) ? "" : $"{s.Loss}")), "minutos");
        // En vivo cada dato es una pasada: la primera buena después del corte ya cuenta.
        Equal("8,8,8,100,,,8,8,8,8", string.Join(",", ChartMath.OutsideCuts(minutes, [cut with { End = ChartStart.AddMinutes(6) }], default).Select(s => double.IsNaN(s.Loss) ? "" : $"{s.Loss}")), "pasadas");
        Equal(10.0, ChartMath.OutsideCuts(minutes, [cut], default)[4].Down, "lo demás queda");
    }

    static void T_Chart_GroupNothingAndOne()
    {
        var none = ChartMath.Group([], ChartStart, ChartStart.AddHours(1), TimeSpan.FromMinutes(1));
        Equal(60, none.Length, "tramos");
        Check(none.All(p => double.IsNaN(p.Down)), "sin datos");
        Equal(1, ChartMath.Group([ChartSample(30)], ChartStart, ChartStart.AddHours(1), TimeSpan.FromMinutes(1)).Count(p => !double.IsNaN(p.Down)), "un punto");
        Equal(0, ChartMath.Group([ChartSample(0)], ChartStart, ChartStart, TimeSpan.FromMinutes(1)).Length, "período vacío");
        Equal(0, ChartMath.FromTicks([]).Length, "sin pasadas");
    }

    static void T_Chart_TicksSpreadHomeAndCountLoss()
    {
        Tick At(int s, double a, Rates? home) => new(ChartStart.AddSeconds(s), true, 1, 5, a, -1, 20, null, new(2, 1), home);
        var samples = ChartMath.FromTicks([At(0, 10, null), At(5, -1, null), At(10, 14, new(50, 5)), At(15, 12, null)]);
        Equal(50.0, samples[0].Down, "vale desde la muestra anterior");
        Check(double.IsNaN(samples[3].Down), "todavía no llegó el siguiente");
        Equal(50.0, samples[1].Loss, "pérdida: NetB nunca contestó y no cuenta");
        Check(double.IsNaN(samples[1].Ms), "sin respuesta no hay demora");
    }

    static void T_Chart_Scale()
    {
        Equal(200.0, ChartMath.Nice(180), "180");
        Equal(20.0, ChartMath.Nice(16), "16");
        Equal(60.0, ChartMath.Nice(45), "45");
        Equal(10.0, ChartMath.Scale(0, 0, 10), "vacío");
        Equal(10.0, ChartMath.Scale(double.NaN, 0, 10), "NaN");
        Equal(200.0, ChartMath.Scale(90, 200, 10), "no baja por poco");
        Equal(40.0, ChartMath.Scale(30, 200, 10), "baja si cae mucho");
        Equal(400.0, ChartMath.Scale(210, 200, 10), "sube enseguida");
    }

    static void T_Chart_TimeMarksAreRound()
    {
        var day = ChartMath.TimeMarks(ChartStart.AddMinutes(17 * 60 + 50), ChartStart.AddMinutes(41 * 60 + 50));
        Equal("18:00,00:00,06:00,12:00", string.Join(",", day.Select(m => m.Text)), "24 horas");
        Equal(7, ChartMath.TimeMarks(ChartStart.AddHours(15), ChartStart.AddDays(7).AddHours(15)).Count, "7 días");
    }

    static void T_Chart_CutLabelsDoNotOverlap()
    {
        var marks = Enumerable.Range(0, 20).Select(i => (X: 40.0 + i * 12, Width: 100.0, Weight: (double)i)).ToList();
        var places = ChartMath.PlaceLabels(marks, 36, 500);
        var used = places.Where(p => p != null).Select(p => p!.Value).Order().ToArray();
        Check(used.Length > 0 && places[19] != null, "el más largo va sí o sí");
        Check(used.Zip(used.Skip(1)).All(p => p.Second - p.First >= 108), "se pisan");
        Check(used.All(u => u >= 30 && u + 100 <= 501), "se salen");
    }

    static void T_Chart_SevenDaysFast()
    {
        var week = Enumerable.Range(0, 10080).Select(m => ChartSample(m, m % 150, m % 97 == 0 ? 15 : 0)).ToArray();
        ChartMath.Group(week.Take(100).ToArray(), ChartStart, ChartStart.AddDays(1), TimeSpan.FromMinutes(1));   // calienta el JIT
        var clock = Stopwatch.StartNew();
        var points = ChartMath.Group(week, ChartStart, ChartStart.AddDays(7), TimeSpan.FromMinutes(1));
        Check(clock.ElapsedMilliseconds < 100, $"tardó {clock.ElapsedMilliseconds} ms");
        Equal(200, points.Length, "puntos");
    }

    static void T_Chart_ProgramNames()
    {
        Equal("Google Chrome", MonitorPage.Friendly("chrome.exe"), "chrome");
        Equal("Microsoft Teams", MonitorPage.Friendly("ms-teams"), "teams");
        Equal("WindowsStore", MonitorPage.Friendly("Microsoft.WindowsStore"), "tienda");
    }
}
