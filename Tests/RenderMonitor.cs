using System.IO;
using System.Windows.Controls;

namespace HiperMegaRed;

static partial class Render
{
    static readonly DateTime _today = DateTime.Now;   // la misma para los dos temas: los minutos se copian de uno al otro

    static partial void Monitor()
    {
        // MS: 2026-12-23: armar el historial tarda minutos; si se piden fotos de otra sección no hace falta.
        if (_only != "" && !_only.StartsWith("monitor")) return;
        var now = _today;
        var day = TimeSpan.FromDays(1);

        MonitorClear();   // las fotos de Inicio también escriben historia
        // Semana normal: dos cortes, un reinicio y algunas mediciones.
        MonitorMinutes("semana", () => MonitorHistory(TimeSpan.FromDays(7), now, _ => false));
        History.Add(new Outage(now.AddHours(-15), now.AddHours(-15).AddMinutes(3), Spot.Isp, false));
        History.Add(new Outage(now.AddHours(-3.5), now.AddHours(-3.5).AddMinutes(1), Spot.Isp, false));
        History.Add(new Outage(now.AddHours(-8), now.AddHours(-8).AddMinutes(4), Spot.Isp, true));
        History.Add(new Outage(now.AddDays(-3), now.AddDays(-3).AddSeconds(40), Spot.Modem, false));
        History.Add(new Outage(now.AddDays(-5), now.AddDays(-5).AddMinutes(12), Spot.Isp, false, AtLeast: true));
        foreach (var (hours, down, up) in new[] { (100.0, 240.0, 18.0), (27, 195, 17), (9, 262, 19), (0.5, 180, 17) })
            History.Add(new SpeedResult(now.AddHours(-hours), down, up, 13, 31, 60, 3, 1, 100, false, InUse: hours == 27 ? new(40, 2) : default));

        MonitorShot("monitor-24h", Period.Day);
        MonitorShot("monitor-24h-alta", Period.Day, height: 900);
        MonitorShot("monitor-7d", Period.Week);
        MonitorShot("monitor-vivo", Period.Live);
        MonitorShot("monitor-900x600", Period.Day, width: 900, height: 600);
        MonitorShot("monitor-125", Period.Day, scale: 1.25);
        MonitorShot("monitor-cursor", Period.Day, height: 900, after: page =>
        {
            page.DownChart.Select(now.AddHours(-6));
            page.LossChart.Select(now.AddHours(-1));
            File.WriteAllLines(Path.Combine(_folder, "resumenes.txt"), [page.DownChart.Summary, page.UpChart.Summary, page.DelayChart.Summary, page.LossChart.Summary]);
        });

        MonitorClear();
        MonitorShot("monitor-sin-datos", Period.Day, ticks: 100, programs: false);
        MonitorShot("monitor-sin-datos-vivo", Period.Live, ticks: 0, programs: false);

        MonitorHistory(TimeSpan.FromMinutes(4), now, _ => false);
        MonitorShot("monitor-casi-24h", Period.Day, ticks: 8);
        MonitorShot("monitor-casi-vivo", Period.Live, ticks: 3);
        MonitorShot("monitor-un-punto", Period.Live, ticks: 1);

        MonitorClear();
        MonitorMinutes("apagada", () => MonitorHistory(day, now, at => now - at > TimeSpan.FromHours(5) && now - at < TimeSpan.FromHours(13)));
        MonitorShot("monitor-apagada", Period.Day);

        MonitorClear();
        MonitorMinutes("dia", () => MonitorHistory(day, now, _ => false));
        for (var i = 0; i < 14; i++)
            History.Add(new Outage(now.AddMinutes(-200 + i * 11), now.AddMinutes(-200 + i * 11).AddSeconds(30 + i * 20), Spot.Isp, i == 5));
        MonitorShot("monitor-muchos-cortes", Period.Day, cut: true);
        MonitorClear();
    }

    static void MonitorClear()
    {
        foreach (var file in new[] { "minutos.csv", "cortes.csv", History.SpeedsFile }) File.Delete(DataFolder.File(file));
    }

    // History.Add abre el archivo en cada línea: lo ya armado para un tema se copia al otro.
    static readonly Dictionary<string, string> _minutes = [];

    static void MonitorMinutes(string key, Action write)
    {
        var file = DataFolder.File("minutos.csv");
        if (_minutes.TryGetValue(key, out var saved)) File.WriteAllText(file, saved);
        else
        {
            write();
            _minutes[key] = File.ReadAllText(file);
        }
    }

    // Una casa que usa entre 1 y 150 megas, con demora de 8 a 60 ms y ratos de pérdida de hasta 15 %.
    static void MonitorHistory(TimeSpan length, DateTime now, Func<DateTime, bool> off)
    {
        var random = new Random(7);
        var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Kind) - length;
        double wave = 0;
        for (var at = start; at < now.AddMinutes(-1); at = at.AddMinutes(1))
        {
            if (off(at)) continue;
            var hour = at.TimeOfDay.TotalHours;
            var load = hour is < 1 or >= 19 ? 1 : hour < 8 ? 0.04 : 0.45;
            wave = wave * 0.95 + (random.NextDouble() - 0.5) * 0.25;
            var down = Math.Clamp(1 + 110 * load * (1 + wave) + random.NextDouble() * 12, 1, 150);
            var bad = now - at < TimeSpan.FromHours(3.6);
            var loss = bad ? 5 + random.NextDouble() * 7 : (now - at).TotalHours is > 18 and < 18.02 ? 15 : random.NextDouble() < 0.02 ? 2.8 : 0;
            if ((now - at).TotalHours is > 7.93 and < 8 or > 14.95 and < 15) loss = 100;   // el reinicio y el corte más largo
            var ms = Math.Clamp(10 + down / 5 + random.NextDouble() * 6 + (bad ? 6 : 0), 8, 60);
            History.Add(new Minute(at, 12, 0, loss, loss, 2, ms, ms + 10, down * 0.45, down * 0.05, down, 1 + down * 0.09));
        }
    }

    static void MonitorShot(string name, Period period, double width = 980, double height = 680, double scale = 1,
        int ticks = 300, bool programs = true, bool cut = false, Action<MonitorPage>? after = null)
    {
        var now = DateTime.Now;
        var random = new Random(3);
        var recent = Enumerable.Range(0, ticks).Select(i =>
        {
            var down = 40 + 30 * Math.Sin(i / 25.0) + random.NextDouble() * 15;
            var lost = i % 23 == 0 && i > 100;
            var down2 = cut && i > ticks - 20;
            return new Tick(now.AddSeconds((i - ticks + 1) * 3), true, 2, 9, down2 || lost ? -1 : 12 + random.NextDouble() * 8, down2 ? -1 : 14 + random.NextDouble() * 6,
                down2 ? -1 : 25 + random.NextDouble() * 5, null, new(down * 0.4, 1.2), down2 ? null : new(down, 3 + random.NextDouble() * 4));
        }).ToArray();
        var hub = new Hub
        {
            Recent = recent,
            Now = cut ? new(Health.Down, Spot.Isp, "Se cortó internet", "", Advice.RestartModem)
                : ticks < 5 ? Judge.Diagnose([], null, new(), false) : new(Health.Good, Spot.None, "Tu internet anda bien", "", Advice.None),
            Cut = cut ? new Outage(now.AddSeconds(-55), now, Spot.Isp, false) : null,
            Programs = programs ? [("chrome", 3820), ("ms-teams", 1140), ("OneDrive", 610), ("svchost", 240), ("Spotify", 85), ("Microsoft.WindowsStore", 12), ("otro", 1)] : null,
        };
        Shot(name, Page.Monitor, hub, width, height, scale, window =>
        {
            var page = (MonitorPage)((TabItem)window.Tabs.Items[(int)Page.Monitor]).Content;
            page.Choose(period);
            for (var i = 0; i < 100 && page.Loading; i++) Pump(TimeSpan.FromMilliseconds(50));
            after?.Invoke(page);
        });
    }
}
