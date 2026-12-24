using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HiperMegaRed;

enum Page { Home, Monitor, Tweaks, Settings }

// Una sección vuelve a dibujarse desde el Hub cuando la ventana se lo pide; nunca escucha al Hub por su cuenta.
interface ISection
{
    void Refresh();
    void Opened() { }   // la persona acaba de entrar: acá se pide lo que tarda
}

// Un dibujo: el texto de al lado ya dice lo mismo, así que el lector de pantalla lo saltea.
sealed class Glyph : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

// Una opción entre pocas: un solo Tab entra a la elegida, las flechas se mueven y eligen, y el lector de pantalla dice de qué grupo es.
sealed class Choices : StackPanel
{
    public Choices()
    {
        Orientation = Orientation.Horizontal;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.Cycle);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is RadioButton option) option.IsChecked = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    // Un StackPanel solo no existe para el lector de pantalla, y con él se pierde el nombre del grupo.
    sealed class Peer(Choices owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }
}

partial class MainWindow : Window
{
    readonly Hub _hub;
    readonly DispatcherTimer _clock;   // el reloj del reinicio avanza cada segundo aunque el Hub no avise
    IInputElement? _focus;             // quién tenía el foco antes de la confirmación
    bool _copying;

    // Las pruebas lo cambian para no tocar el portapapeles de la persona.
    internal static Action<string> ToClipboard = Clipboard.SetText;

    public MainWindow(Hub hub)
    {
        _hub = hub;
        InitializeComponent();
        // En una notebook con la escala alta no entra, y centrada dejaría afuera la barra de título.
        var area = SystemParameters.WorkArea;
        (MinWidth, MinHeight) = (Math.Min(MinWidth, area.Width), Math.Min(MinHeight, area.Height));
        (Width, Height) = (Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => Refresh(), Dispatcher);
        _clock.Stop();
        ISection[] sections = [new HomePage(this, hub), new MonitorPage(this, hub), new TweaksPage(this, hub), new SettingsPage(this, hub)];
        for (var i = 0; i < sections.Length; i++) ((TabItem)Tabs.Items[i]).Content = sections[i];
        // MS: 2026-12-22: si el foco está adentro de una sección, WPF se lo da al primer botón de la que se toca, y la página baja hasta él.
        // Con el foco ya en las pestañas, lo deja ahí.
        Tabs.PreviewMouseLeftButtonDown += (_, e) => { if (e.Source is TabItem) ((TabItem)Tabs.SelectedItem).Focus(); };
        hub.Changed += Refresh;
        IsVisibleChanged += (_, _) => { Seen(); if (IsVisible) Section.Opened(); };   // volver de la bandeja también es entrar
        StateChanged += (_, _) => Seen();
        Closed += (_, _) => { hub.Changed -= Refresh; _clock.Stop(); };
    }

    ISection Section => (ISection)((TabItem)Tabs.SelectedItem).Content;
    bool InView => IsVisible && WindowState != WindowState.Minimized;

    void Seen()
    {
        _hub.SetVisible(InView);
        if (!IsVisible) Confirm.Visibility = Visibility.Collapsed;   // cerrada a la bandeja: la pregunta no queda esperando
        Refresh();
    }

    void Refresh()
    {
        _clock.IsEnabled = InView && _hub.Restarting != null;
        if (InView) Draw();
    }

    void Draw()
    {
        Section.Refresh();
        BarRestart.Visibility = Tabs.SelectedIndex == (int)Page.Home ? Visibility.Collapsed : Visibility.Visible;
        // Sin llegar al módem no hay nada que mandarle, y el de otra casa no se toca.
        BarRestart.IsEnabled = !_hub.Busy && !_hub.NotHome && _hub.Now is not { Health: Health.Down, Spot: Spot.Pc or Spot.Modem };
        RestartButton.IsEnabled = !_hub.Busy;   // una medición automática puede arrancar con la pregunta en pantalla
    }

    void OnSection(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs || Tabs.SelectedItem is not TabItem { Content: ISection section }) return;
        Draw();
        section.Opened();
    }

    public void Go(Page page)
    {
        Confirm.Visibility = Visibility.Collapsed;   // pedir otra cosa es contestar que no
        Tabs.SelectedIndex = (int)page;
        Draw();
        ((TabItem)Tabs.SelectedItem).Focus();   // el botón que trajo hasta acá quedó en la otra sección
    }

    public void AskPassword(string? why = null)
    {
        Go(Page.Settings);
        ((SettingsPage)Section).AskPassword(why);
    }

    public void AskPlan()
    {
        Go(Page.Settings);
        ((SettingsPage)Section).AskPlan();
    }

    // ---- Reinicio del módem: siempre se pregunta antes. ----

    public void AskRestart()
    {
        if (_hub.Busy || Confirm.Visibility == Visibility.Visible) return;
        if (!_hub.HasLogin)
        {
            AskPassword("Para reiniciarlo desde acá hace falta la clave del módem.");
            return;
        }
        ConfirmText.Text = $"Se corta internet en toda la casa {HomePage.RestartTime(_hub.Settings)}. No se borra ninguna configuración.";
        AutomationProperties.SetName(Confirm, "¿Reiniciar el módem? " + ConfirmText.Text);
        _focus = Keyboard.FocusedElement;
        Confirm.Visibility = Visibility.Visible;
        Confirm.UpdateLayout();   // la primera vez los botones se arman recién acá, y antes no toman el foco
        CancelButton.Focus();
    }

    void OnBarRestart(object sender, RoutedEventArgs e) => AskRestart();

    void OnCancel(object sender, RoutedEventArgs e)
    {
        Confirm.Visibility = Visibility.Collapsed;
        _focus?.Focus();
    }

    void OnRestart(object sender, RoutedEventArgs e)
    {
        Go(Page.Home);   // ahí se ve el avance
        _ = _hub.RestartModem();
    }

    // ---- Informe para el proveedor. ----

    public async void CopyReport(Button button)
    {
        if (_copying) return;
        _copying = true;
        // Se cambia la plantilla y no el texto: la sección puede volver a escribir el texto en cualquier momento.
        var (template, width, height) = (button.ContentTemplate, button.Width, button.Height);
        (button.Width, button.Height) = (button.ActualWidth, button.ActualHeight);
        void Show(string name, string said)
        {
            button.ContentTemplate = (DataTemplate)((FrameworkElement)Tabs.Parent).FindResource(name);
            UIElementAutomationPeer.FromElement(button)?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.ImportantMostRecent, said, "informe");
        }

        // MS: 2026-12-23: la señal del módem solo se leía al abrir Optimizar, y el informe salía sin ella. Puede tardar varios segundos.
        var read = _hub.ReadModem();
        if (!read.IsCompleted) Show("ReadingModem", "Leyendo el módem");
        await read;

        var (settings, modem, cut, ok) = (_hub.Settings, _hub.Modem, _hub.NotHome ? null : _hub.Cut, false);
        try
        {
            var text = await Task.Run(() => Report.Build(DateTime.Now.AddDays(-7), settings, modem, cut));
            // MS: 2026-12-22: si otro programa tiene tomado el portapapeles, WPF ya reintenta solo: 10 veces en un segundo.
            ToClipboard(text);
            ok = true;
        }
        catch (Exception) { }   // lo cuenta el botón

        if (ok) Show("Copied", "Copiado"); else Show("NotCopied", "No se pudo copiar");
        await Task.Delay(2000);
        (button.ContentTemplate, button.Width, button.Height) = (template, width, height);
        _copying = false;
    }
}
