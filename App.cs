using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HiperMegaRed;

// --render también crea una App, para tener los estilos, pero nunca la abre.
public partial class App : Application
{
    [DllImport("user32.dll", EntryPoint = "ShowWindow")] static extern bool Restore(nint window, int how);

    // El ícono de la bandeja y la ventana sobre un mismo Hub. alone = lo que impide abrir el programa dos veces.
    internal void Open(bool hidden, IDisposable alone, WaitHandle show, WaitHandle exit)
    {
        var hub = new Hub();
        MainWindow? window = null;
        var quitting = false;
        Tray tray = null!;
        tray = new Tray(hub, ShowWindow, Quit);

        SessionEnding += (_, _) => Quit();
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Dispatcher.BeginInvoke(() => { if (!quitting) ShowWindow(); }), null, Timeout.Infinite, false);
        ThreadPool.RegisterWaitForSingleObject(exit, (_, _) =>
        {
            Dispatcher.BeginInvoke(Quit);
            // MS: 2026-12-22: pase lo que pase, antes de 5 segundos no queda nada: install.ps1 necesita reemplazar el programa.
            Thread.Sleep(4000);
            Environment.Exit(0);
        }, null, Timeout.Infinite, true);
        hub.Start();
        if (!hidden) ShowWindow();

        MainWindow ShowWindow()
        {
            if (window == null)
            {
                // MS: 2026-12-22: recién acá porque con el tema y la ventana el programa pasa de 19 a 63 MB, y en la bandeja no hacen falta.
                InitializeComponent();
                window = new MainWindow(hub);
                window.Closing += (_, e) =>
                {
                    if (quitting) return;
                    e.Cancel = true;
                    window.Hide();
                    if (hub.Settings.TrayNoticeShown) return;
                    hub.Settings.TrayNoticeShown = true;
                    hub.SaveSettings();
                    tray.Say("HiperMegaRed sigue abierto", "Queda al lado del reloj, mirando tu internet. Para cerrarlo del todo: clic derecho en el ícono y Salir.");
                };
            }
            window.Show();
            // MS: 2026-12-22: SystemCommands.RestoreWindow solo deja un pedido pendiente: la sección se elegía con la ventana todavía
            // minimizada y, al volver, el foco traía de nuevo la de antes.
            if (window.WindowState == WindowState.Minimized) Restore(new WindowInteropHelper(window).Handle, 9);   // SW_RESTORE: si estaba maximizada, vuelve así
            window.Activate();
            return window;
        }

        void Quit()
        {
            if (quitting) return;
            quitting = true;
            alone.Dispose();   // desde acá ya se puede abrir de nuevo
            tray.Dispose();
            window?.Hide();
            hub.Stop();
            Shutdown();
        }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int process);

    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--selftest", ..])
        {
            var lines = new List<string>();
            var failures = SelfTest.Run(lines.Add, args.ElementAtOrDefault(2)).GetAwaiter().GetResult();
            if (args.Length > 1) File.WriteAllLines(args[1], lines);
            return failures;
        }
        if (args is ["--render", var folder, ..]) return Render.Run(folder, args.ElementAtOrDefault(2));

        // install.ps1 conoce estos nombres. Con --data llevan también la carpeta, así una prueba no se cruza con el programa instalado.
        var name = @"Local\HiperMegaRed-4c1d7e";
        if (args.Contains("--data"))
        {
            DataFolder.Path = Path.GetFullPath(args[Array.IndexOf(args, "--data") + 1]);
            name += "-" + DataFolder.Path.Replace('\\', '_');
        }
        var hidden = args.Contains("--tray");
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show");
        using var exit = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-exit");
        using var alone = new Mutex(false, name, out var first);
        if (!first)
        {
            if (hidden) return 0;
            AllowSetForegroundWindow(-1);   // Windows solo deja ponerse adelante al programa que abrió la persona, que es este
            show.Set();
            return 0;
        }

        ExceptionHandling.SetUnhandledExceptionHandler(e => { Errors.Log(e); return true; });
        ApplicationConfiguration.Initialize();
        return Run(hidden, alone, show, exit);
    }

    // MS: 2026-12-22: aparte de Main porque, apenas se usa algo de WPF, ya no se puede elegir cómo se escala el programa.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(bool hidden, IDisposable alone, WaitHandle show, WaitHandle exit)
    {
        // MS: 2026-12-22: sin la placa de video lleva la mitad de memoria, y acá no hay nada pesado para dibujar.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new App();
        app.DispatcherUnhandledException += (_, e) => { Errors.Log(e.Exception); e.Handled = true; };
        System.Windows.Forms.Application.ThreadException += (_, e) => Errors.Log(e.Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Errors.Log(e.Exception);
        app.Startup += (_, _) => app.Open(hidden, alone, show, exit);
        return app.Run();
    }
}

// Lo que nadie esperaba: qué falló y en qué método. Nunca el mensaje ni una ruta, que pueden traer datos de la persona.
static class Errors
{
    const string FileName = "errores.txt";
    const int Max = 50_000;   // letras: lo más viejo se pierde
    static readonly Lock Gate = new();
    static string _last = "";

    // Para lo que no puede frenar a lo demás.
    public static void Safe(Action action)
    {
        try { action(); } catch (Exception e) { Log(e); }
    }

    public static void Log(Exception error)
    {
        var text = new StringBuilder();
        for (var e = error; e != null; e = e.InnerException) text.Append($"{e.GetType()} 0x{e.HResult:X8}\n{new StackTrace(e)}");
        lock (Gate)
        {
            if (text.ToString() == _last) return;   // uno que se repite en cada pasada taparía a los demás
            _last = text.ToString();
            try
            {
                var file = DataFolder.File(FileName);
                var all = $"{(File.Exists(file) ? File.ReadAllText(file) : "")}{DateTime.Now:yyyy-MM-dd HH:mm:ss} {_last}\n";
                DataFolder.Write(FileName, all[Math.Max(0, all.Length - Max)..]);
            }
            catch (Exception) { }   // no poder anotarlo no puede ser un error más
        }
    }
}
