using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace HiperMegaRed;

static partial class SelfTest
{
    // MS: 2026-12-22: PC de mentira. Ninguna prueba lee ni cambia Windows; al terminar se reponen las funciones reales.
    sealed class FakePc : IDisposable
    {
        public const string Id = "{11111111-2222-3333-4444-555555555555}";
        public DnsState Dns = new(12, Ips("10.0.0.1", "10.0.0.2"), [], Ips("10.0.0.1", "10.0.0.2", "fe80::1"), false);
        public PowerState Power = new(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), 1, 2);
        public string Tuning = "Restricted";
        public double MineMs = 60, OtherMs = 10;
        public readonly List<string> Commands = [];
        public Action<string> OnElevate = _ => { };
        public ProcessStartInfo? LastElevated;

        readonly Action restore;

        public FakePc()
        {
            var (link, wifi, query, dns, power, run, elevate) =
                (Tweaks.CurrentLink, Tweaks.WifiOf, Tweaks.Query, Tweaks.ReadDns, Tweaks.ReadPower, Tweaks.Run, Tweaks.Elevate);
            restore = () => (Tweaks.CurrentLink, Tweaks.WifiOf, Tweaks.Query, Tweaks.ReadDns, Tweaks.ReadPower, Tweaks.Run, Tweaks.Elevate, Tweaks.Best) =
                (link, wifi, query, dns, power, run, elevate, null);

            Tweaks.Best = null;
            Tweaks.CurrentLink = () => new Link(Id, 12, true, IPAddress.Parse("10.0.0.1"));
            Tweaks.WifiOf = _ => new WifiInfo(-40, 5745);
            Tweaks.Query = (server, _, _) => Task.FromResult(server.ToString() == "10.0.0.1" ? MineMs : server.ToString() == "1.1.1.1" || OtherMs < 0 ? OtherMs : OtherMs + 5);
            Tweaks.ReadDns = id => id == new Guid(Id) ? Dns : null;
            Tweaks.ReadPower = scheme => scheme == null || scheme == Power.Scheme ? Power : null;
            Tweaks.Run = (exe, args) =>
            {
                if (exe.EndsWith("powershell.exe")) return Task.FromResult((0, $"tcp={Tuning}\r\ndo=CdnOnly\r\n"));
                Commands.Add($"{Path.GetFileName(exe)} {args}");
                var p = args.Split(' ');
                if (p[0] == "/setacvalueindex") Power = Power with { Ac = uint.Parse(p[^1]) };
                if (p[0] == "/setdcvalueindex") Power = Power with { Dc = uint.Parse(p[^1]) };
                return Task.FromResult((0, ""));
            };
            Tweaks.Elevate = info =>
            {
                LastElevated = info;
                Commands.Add($"{Path.GetFileName(info.FileName)} {info.Arguments}");
                OnElevate(info.Arguments);
                return Task.FromResult(0);
            };
        }

        public void Dispose() => restore();
    }

    static IPAddress[] Ips(params string[] texts) => [.. texts.Select(IPAddress.Parse)];
    static string Saved() => File.ReadAllText(DataFolder.File("cambios.json"));
    static async Task<Tweak> One(string id) => (await Tweaks.Read(default)).Single(t => t.Id == id);

    const string Ps = "powershell.exe -NoProfile -NonInteractive -Command \"$env:PSModulePath=$PSHOME+'\\Modules'; ";
    const string Set = "Set-DnsClientServerAddress -InterfaceIndex 12 ";

    static async Task T_Tweaks_Dns_GuardaAplicaYDeshace()
    {
        using var pc = new FakePc();
        var original = pc.Dns;
        Equal(TweakState.CanImprove, (await One("dns")).State, "estado antes");

        var savedFirst = "";
        pc.OnElevate = _ =>
        {
            savedFirst = Saved();
            pc.Dns = pc.Dns with { Static4 = Ips("1.1.1.1", "1.0.0.1"), Static6 = Ips("2606:4700:4700::1111", "2606:4700:4700::1001") };
        };
        Equal("Aplicada.", await Tweaks.Apply("dns", default), "mensaje");
        Check(savedFirst.Contains("10.0.0.2") && savedFirst.Contains("\"Auto6\":true"), "el original no estaba guardado antes de aplicar");
        Equal(Ps + Set + "-ServerAddresses '1.1.1.1','1.0.0.1','2606:4700:4700::1111','2606:4700:4700::1001'\"", pc.Commands[^1], "comando");
        Check(pc.LastElevated is { Verb: "runas", UseShellExecute: true, WindowStyle: ProcessWindowStyle.Hidden }, "no se eleva como corresponde");
        Check(Path.IsPathFullyQualified(pc.LastElevated!.FileName), "falta la ruta completa");
        Equal(TweakState.Applied, (await One("dns")).State, "estado aplicado");

        // Un segundo "Aplicar" no puede pisar el original con lo que puso el programa.
        Tweaks.Best = (new Guid(FakePc.Id), IPAddress.Parse("8.8.8.8"));
        pc.OnElevate = _ => pc.Dns = pc.Dns with { Static4 = Ips("8.8.8.8", "8.8.4.4"), Static6 = Ips("2001:4860:4860::8888", "2001:4860:4860::8844") };
        await Tweaks.Apply("dns", default);
        Equal(savedFirst, Saved(), "original pisado");

        pc.OnElevate = _ => pc.Dns = original;
        Equal("Listo, quedó como estaba antes.", await Tweaks.Undo("dns", default), "deshacer");
        // IPv6 era automático: se resetea y se reponen solo las IPv4.
        Equal(Ps + Set + "-ResetServerAddresses; " + Set + "-ServerAddresses '10.0.0.1','10.0.0.2'\"", pc.Commands[^1], "comando de vuelta");
        Check(!Saved().Contains("10.0.0.2"), "el original tenía que borrarse");
    }

    static async Task T_Tweaks_Dns_AutomaticoVuelveAAutomatico()
    {
        using var pc = new FakePc();
        var auto = pc.Dns = pc.Dns with { Static4 = [], Effective = Ips("10.0.0.1") };
        pc.OnElevate = _ => pc.Dns = pc.Dns with { Static4 = Ips("1.1.1.1", "1.0.0.1") };
        Equal("Aplicada.", await Tweaks.Apply("dns", default), "mensaje");
        pc.OnElevate = _ => pc.Dns = auto;
        await Tweaks.Undo("dns", default);
        Equal(Ps + Set + "-ResetServerAddresses\"", pc.Commands[^1], "comando de vuelta");
    }

    static async Task T_Tweaks_CancelarONoQuedar()
    {
        using var pc = new FakePc();
        pc.OnElevate = _ => throw new Win32Exception(1223);
        Equal("No se aplicó ningún cambio.", await Tweaks.Apply("dns", default), "UAC cancelado");
        Check(!Saved().Contains("10.0.0"), "quedó guardado un cambio que no se hizo");

        pc.OnElevate = _ => { };
        Check((await Tweaks.Apply("dns", default)).StartsWith("No quedó aplicada"), "dijo aplicada sin releer");
        Check(!Saved().Contains("10.0.0"), "quedó guardado un cambio que no quedó");

        // Si el deshacer no funciona, el original no se puede perder.
        pc.OnElevate = _ => pc.Dns = pc.Dns with { Static4 = Ips("1.1.1.1", "1.0.0.1"), Static6 = Ips("2606:4700:4700::1111", "2606:4700:4700::1001") };
        await Tweaks.Apply("dns", default);
        pc.OnElevate = _ => throw new Win32Exception(1223);
        Equal("No se aplicó ningún cambio.", await Tweaks.Undo("dns", default), "deshacer cancelado");
        Check(Saved().Contains("10.0.0.2"), "se perdió el original");
    }

    // Pasado el límite se deja de esperar, pero el comando sigue y termina: tiene que poder deshacerse.
    static async Task T_Tweaks_Dns_TerminaTarde()
    {
        using var pc = new FakePc();
        pc.OnElevate = _ => throw new TimeoutException();
        Check((await Tweaks.Apply("dns", default)).StartsWith("Windows está tardando"), "no avisó que tarda");
        Equal("Cambiar", (await One("dns")).Button, "mientras tanto");
        pc.Dns = pc.Dns with { Static4 = Ips("1.1.1.1", "1.0.0.1"), Static6 = Ips("2606:4700:4700::1111", "2606:4700:4700::1001") };
        Equal("Deshacer", (await One("dns")).Button, "cuando terminó");
        Check(Saved().Contains("10.0.0.2"), "se perdió el original");
    }

    static async Task T_Tweaks_Dns_SoloSeOfreceSiValeLaPena()
    {
        using var pc = new FakePc();
        foreach (var (mine, other, offered) in new[] { (35.0, 16.0, false), (100.0, 79.0, false), (50.0, 25.0, true), (-1.0, 25.0, true) })
        {
            (pc.MineMs, pc.OtherMs) = (mine, other);
            Equal(offered ? TweakState.CanImprove : TweakState.Good, (await One("dns")).State, $"{mine} contra {other} ms");
        }
        // Con DNS IPv6 primero en la lista, ese es el que usa Windows y el que hay que comparar.
        (pc.MineMs, pc.OtherMs) = (200, 10);
        pc.Dns = pc.Dns with { Effective = Ips("fe80::1", "10.0.0.1") };
        Equal(TweakState.Good, (await One("dns")).State, "midió un servidor que Windows no usa primero");
        (pc.MineMs, pc.OtherMs) = (-1, -1);
        pc.Dns = pc.Dns with { Effective = Ips("10.0.0.1") };
        Equal(TweakState.Unavailable, (await One("dns")).State, "sin respuesta de nadie");
    }

    static async Task T_Tweaks_ArchivoTocadoNoLlegaAlComando()
    {
        using var pc = new FakePc();
        DataFolder.Write("cambios.json", "{\"Tuning\":\"normal & calc\"}");
        Check((await Tweaks.Undo("recepcion", default)).Contains("No se aplicó"), "aceptó un valor inventado");
        DataFolder.Write("cambios.json", $"{{\"Dns\":{{\"Adapter\":\"{FakePc.Id}\",\"Auto4\":false,\"V4\":[\"'; calc; '\"],\"Auto6\":true,\"V6\":[]}}}}");
        Check((await Tweaks.Undo("dns", default)).Contains("No se aplicó"), "aceptó una dirección inventada");
        Equal(0, pc.Commands.Count, "corrió un comando");
        Check(Saved().Contains("calc"), "pisó un archivo que no entendía");
    }

    static async Task T_Tweaks_Energia()
    {
        using var pc = new FakePc();
        var s = pc.Power.Scheme;
        var setting = $"{s} 19cbb8fa-5279-450e-9fac-8a3d5fedd0c1 12bbebe6-58d6-4636-95bb-3217ef867c1a";
        Equal("Aplicada.", await Tweaks.Apply("energia", default), "mensaje");
        Equal($"powercfg.exe /setacvalueindex {setting} 0|powercfg.exe /setdcvalueindex {setting} 0|powercfg.exe /setactive {s}", string.Join('|', pc.Commands), "comandos");
        var t = await One("energia");
        Check(t is { State: TweakState.Applied, CanUndo: true, Admin: false }, "estado aplicado");
        pc.Commands.Clear();
        await Tweaks.Undo("energia", default);
        Equal($"powercfg.exe /setacvalueindex {setting} 1|powercfg.exe /setdcvalueindex {setting} 2|powercfg.exe /setactive {s}", string.Join('|', pc.Commands), "vuelta");
        Check(!(await One("energia")).CanUndo, "quedó para deshacer");
    }

    static async Task T_Tweaks_RecepcionYReparar()
    {
        using var pc = new FakePc();
        pc.OnElevate = a => pc.Tuning = a.EndsWith("=normal") ? "Normal" : "Restricted";
        Equal("Aplicada.", await Tweaks.Apply("recepcion", default), "mensaje");
        Equal("netsh.exe int tcp set global autotuninglevel=normal", pc.Commands[^1], "comando");
        await Tweaks.Undo("recepcion", default);
        Equal("netsh.exe int tcp set global autotuninglevel=restricted", pc.Commands[^1], "vuelta");

        pc.OnElevate = _ => { };
        await Tweaks.Apply("reparar", default);
        var command = pc.Commands[^1];
        Check(command.Contains("ipconfig.exe' /flushdns") && command.Contains("/renew $n") && command.Contains("-InterfaceIndex 12)"), command);
    }

    static async Task T_Tweaks_LeerNuncaLanza()
    {
        using var pc = new FakePc();
        Tweaks.CurrentLink = () => throw new InvalidOperationException();
        Tweaks.ReadPower = _ => throw new InvalidOperationException();
        Tweaks.Run = (_, _) => Task.FromResult((-1, ""));
        var all = await Tweaks.Read(default);
        Equal("dns energia recepcion wifi entrega reparar", string.Join(' ', all.Select(t => t.Id)), "lista");
        Check(all.All(t => t.State == TweakState.Unavailable && t.Button == null && t.Detail.Length > 0), "algo no quedó como no disponible");
    }
}
