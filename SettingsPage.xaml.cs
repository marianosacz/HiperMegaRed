using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HiperMegaRed;

partial class SettingsPage : UserControl, ISection
{
    readonly Hub _hub;
    bool _loading;            // se están volcando los datos del Hub a los controles: no es la persona
    double _plan = double.NaN;   // el plan que muestran los controles; si el del Hub cambia, se vuelven a volcar
    double _kept;                // el plan de antes de escribir en "Otro": vuelve si lo escrito no sirve
    bool _editing;            // hay clave guardada y la persona pidió cambiarla
    bool _testing;

    public SettingsPage(MainWindow window, Hub hub)
    {
        _hub = hub;
        InitializeComponent();
        About.Text = $"HiperMegaRed {typeof(SettingsPage).Assembly.GetName().Version?.ToString(3)}. El historial se guarda en {DataFolder.Path}";

        foreach (var option in Plans.Children.OfType<RadioButton>()) option.Checked += OnPlan;
        Custom.TextChanged += (_, _) => { if (!_loading) SaveCustom(); };
        Custom.GotKeyboardFocus += (_, _) => _kept = _plan;
        foreach (var option in Autos.Children.OfType<RadioButton>())
            option.Checked += (_, _) => Change(() => hub.Settings.AutoTests = int.Parse((string)option.Tag));
        Notify.Click += (_, _) => Change(() => hub.Settings.NotifyCuts = Notify.IsChecked == true);
        Startup.Click += (_, _) => { if (!_loading) hub.StartWithWindows = Startup.IsChecked == true; };
        // Vacío no se guarda: mientras la persona borra para escribir otro, queda el anterior.
        Company.TextChanged += (_, _) => { if (Company.Text.Trim() != "") Change(() => hub.Settings.Provider = Company.Text.Trim()); };
        Company.LostKeyboardFocus += (_, _) => Load(() => Company.Text = hub.Settings.Provider);

        Test.Click += (_, _) => TestLogin();
        Password.KeyDown += OnEnter;
        User.KeyDown += OnEnter;
        base.Loaded += (_, _) => Refresh();
        Edit.Click += (_, _) => AskPassword(null);
        Keep.Click += (_, _) =>
        {
            _editing = false;
            Password.Clear();
            WhyRow.Visibility = Visibility.Collapsed;
            Result(Level.Unknown, "", "");
            FocusSoon(Edit, ModemCard);
        };
        Forget.Click += (_, _) =>
        {
            hub.ForgetModem();
            _editing = false;
            Result(Level.Unknown, "Borré la clave guardada.", "");
            FocusSoon(User, ModemCard);
        };
    }

    public void Refresh()
    {
        Load(() =>
        {
            var s = _hub.Settings;
            PlanHelp.Text = $"¿Cuántos megas de bajada pagás? Figura en la factura de {s.Provider}.";
            if (s.PlanDown != _plan)
            {
                var option = Plans.Children.OfType<RadioButton>().FirstOrDefault(o => o.Tag is string megas && double.Parse(megas, CultureInfo.InvariantCulture) == s.PlanDown) ?? Other;
                option.IsChecked = true;
                if (option == Other) Custom.Text = s.PlanDown.ToString("0.##");
                _kept = _plan = s.PlanDown;
                ShowPlan(Level.Good, s.PlanDown > 0 ? $"Guardado: plan de {s.PlanDown:0.##} megas." : "Sin el plan no puedo decirte si te llega lo que pagás.");
            }
            CustomRow.Visibility = Visible(Other.IsChecked == true);
            foreach (var option in Autos.Children.OfType<RadioButton>()) option.IsChecked = (string)option.Tag == s.AutoTests.ToString();
            Notify.IsChecked = s.NotifyCuts;
            Startup.IsChecked = _hub.StartWithWindows;
            if (!Company.IsKeyboardFocused) Company.Text = s.Provider;
        });

        var form = !_hub.HasLogin || _editing;
        Form.Visibility = Visible(form);
        Saved.Visibility = Visible(!form);
        Keep.Visibility = Visible(_hub.HasLogin);
        SavedMark.Content = Level.Good;
        Test.IsEnabled = !_testing && !_hub.Busy;
        Forget.IsEnabled = Edit.IsEnabled = !_testing && !_hub.Busy;
        ResultRow.Visibility = Visible(ResultWord.Text != "");
    }

    // ---------- Plan ----------

    // Megas enteros entre 1 y 10000; null = no se entiende. Sin puntos ni comas: "1.000" no puede terminar siendo 1.
    internal static int? Megas(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var megas) && megas is >= 1 and <= 10000 ? megas : null;

    void OnPlan(object sender, RoutedEventArgs e)
    {
        CustomRow.Visibility = Visible(sender == Other);
        if (_loading) return;
        if (sender != Other)
        {
            SavePlan(double.Parse((string)((RadioButton)sender).Tag, CultureInfo.InvariantCulture));
            return;
        }
        _kept = _plan;
        SaveCustom();
    }

    void SaveCustom()
    {
        if (Other.IsChecked != true) return;
        if (Megas(Custom.Text) is { } megas)
        {
            SavePlan(megas);
            return;
        }
        // MS: 2026-12-22: se guarda con cada tecla, así que de "1.000" ya había quedado guardado un plan de 1.
        SetPlan(_kept);
        if (Custom.Text.Trim() == "") ShowPlan(Level.Unknown, "Escribí cuántos megas pagás.");
        else ShowPlan(Level.Bad, "No lo guardé. Poné solo el número de megas, entre 1 y 10000. Por ejemplo: 200.");
    }

    void SavePlan(double megas)
    {
        SetPlan(megas);
        ShowPlan(Level.Good, megas > 0 ? $"Guardado: plan de {megas:0.##} megas." : "Guardado. Sin el plan no puedo decirte si te llega lo que pagás.");
    }

    void SetPlan(double megas)
    {
        _plan = _hub.Settings.PlanDown = megas;
        _hub.SaveSettings();
    }

    void ShowPlan(Level level, string text)
    {
        // Sin plan cargado no hay nada "bien": el signo queda neutro.
        PlanMark.Content = level == Level.Good && _plan == 0 ? Level.Unknown : level;
        TweaksPage.Say(PlanState, text);
    }

    // ---------- Módem ----------

    async void TestLogin()
    {
        if (_testing || _hub.Busy) return;
        ShowTesting();
        var (ok, message) = await _hub.TestModem(User.Text.Trim(), Password.Password);
        ShowResult(ok, message);
    }

    internal void ShowTesting()
    {
        _testing = true;
        Result(Level.Unknown, "Probando…", "Puede tardar unos segundos.");
    }

    internal void ShowResult(bool worked, string message)
    {
        _testing = false;
        if (worked)
        {
            _editing = false;
            Password.Clear();
            User.Clear();
            WhyRow.Visibility = Visibility.Collapsed;
        }
        Result(worked ? Level.Good : Level.Bad, worked ? "Anduvo" : "No anduvo", message);
    }

    void Result(Level level, string word, string text)
    {
        ResultMark.Content = level;
        TweaksPage.Say(ResultWord, word);
        TweaksPage.Say(ResultText, text);
        Refresh();
    }

    void OnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!e.IsRepeat) TestLogin();   // con la tecla apretada mandaría la misma clave una y otra vez
    }

    // ---------- Pedidos de otras secciones ----------

    // Foco en el usuario del módem (o en la clave, si el usuario ya está escrito) y el motivo a la vista.
    public void AskPassword(string? why)
    {
        _editing = _hub.HasLogin;
        WhyRow.Visibility = Visible(!string.IsNullOrEmpty(why));
        TweaksPage.Say(Why, why ?? "");
        Refresh();
        FocusSoon(User.Text == "" ? User : Password, ModemCard);
    }

    public void AskPlan() => FocusSoon(Plans.Children.OfType<RadioButton>().FirstOrDefault(o => o.IsChecked == true) ?? Unsure, Plans);

    // La sección puede no estar dibujada todavía: el foco se pone cuando ya lo está.
    void FocusSoon(Control target, FrameworkElement show) => Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
    {
        show.BringIntoView();
        target.Focus();
    });

    // ---------- Comunes ----------

    void Change(Action set)
    {
        if (_loading) return;
        set();
        _hub.SaveSettings();
    }

    void Load(Action fill)
    {
        var before = _loading;
        _loading = true;
        try { fill(); }
        finally { _loading = before; }
    }

    static Visibility Visible(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
}
