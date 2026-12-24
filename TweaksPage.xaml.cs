using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HiperMegaRed;

partial class TweaksPage : UserControl, ISection
{
    const string CableId = "cable";

    readonly MainWindow _window;
    readonly Hub _hub;
    readonly Dictionary<string, Row> _rows = [];
    readonly Dictionary<string, string> _notes = [];   // lo que devolvió la última vez Aplicar o Deshacer
    bool _confirming;                                  // se está pidiendo confirmación para reparar

    public TweaksPage(MainWindow window, Hub hub)
    {
        (_window, _hub) = (window, hub);
        InitializeComponent();
    }

    public void Opened()
    {
        _confirming = false;
        _ = _hub.LoadTweaks();
        if (_hub.HasLogin) _ = _hub.ReadModem();
        Refresh();
    }

    public void Refresh()
    {
        var focused = Keyboard.FocusedElement as UIElement;
        var tweaks = _hub.Tweaks;
        var better = tweaks?.Count(t => t.State == TweakState.CanImprove) ?? 0;

        Say(Heading, tweaks == null ? "Mirando esta compu…"
            : better == 1 ? "Hay 1 cosa para mejorar"
            : better > 1 ? $"Hay {better} cosas para mejorar"
            : tweaks.Any(t => t.State == TweakState.Unavailable) ? "Lo que pude ver está bien"
            : "Esta compu ya está bien ajustada");
        Say(Sub, _hub.Measuring != null ? "Se está midiendo la velocidad. Cuando termine vas a poder cambiar cosas."
            : _hub.Restarting != null ? "El módem se está reiniciando. Cuando termine vas a poder cambiar cosas."
            : "Lo que cambies acá lo podés deshacer.");

        List<Row> improve = [], fine = [], tools = [];
        if (tweaks == null)
            // MS: 2026-12-22: filas de relleno con los mismos títulos, para que al llegar los datos nada salte.
            foreach (var tweak in Tweaks.Pending)
            {
                var row = Get(tweak.Id);
                row.Show(tweak.Title, "", Level.Unknown, "Mirando…", "");
                row.Button.Visibility = row.Admin.Visibility = row.Confirm.Visibility = Visibility.Collapsed;
                row.Grid.MinHeight = 52;
                (tweak.Id == "reparar" ? tools : fine).Add(row);
            }
        else
        {
            var accent = true;
            foreach (var tweak in tweaks)
            {
                var row = Get(tweak.Id);
                Fill(row, tweak, tweak.State == TweakState.CanImprove && tweak.Button != null && accent);
                if (tweak.State == TweakState.CanImprove && tweak.Button != null) accent = false;
                (tweak.Id == "reparar" ? tools : tweak.State == TweakState.CanImprove ? improve : fine).Add(row);
            }
        }
        var cable = Get(CableId);
        FillCable(cable);

        FineTitle.Text = tweaks == null || better == 0 ? "Ajustes de esta compu" : "Lo demás";
        var moved = Place(Improve, improve) | Place(Fine, fine) | Place(Cable, [cable]) | Place(Tools, tools);
        ImproveGroup.Visibility = Visible(improve.Count > 0);
        FineGroup.Visibility = Visible(fine.Count > 0);
        ToolsGroup.Visibility = Visible(tools.Count > 0);
        // Cambiar una fila de tarjeta le saca el foco: se lo devuelve.
        if (moved && focused != null && IsAncestorOf(focused)) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => focused.Focus());
    }

    void Fill(Row row, Tweak tweak, bool accent)
    {
        var (level, word) = tweak.State switch
        {
            TweakState.Good => (Level.Good, "Ya está bien"),
            TweakState.CanImprove => (Level.Fair, "Se puede mejorar"),
            TweakState.Applied => (Level.Good, "Aplicada"),
            TweakState.Unavailable => (Level.Unknown, "No se puede ver"),
            _ => (Level.Unknown, tweak.Id == "reparar" ? "" : "Para saber"),
        };
        row.Grid.MinHeight = 0;
        row.Show(tweak.Title, tweak.Why, level, word, tweak.Detail, _notes.GetValueOrDefault(tweak.Id));

        var applying = _hub.Applying == tweak.Id;
        var confirm = _confirming && tweak.Id == "reparar" && tweak.Button != null && !_hub.Busy;
        var text = applying ? "Aplicando…" : tweak.Button;
        row.SetButton(row.Button, text, tweak.Admin && !applying, accent, $"{text}: {tweak.Title}");
        row.Button.Visibility = Visible(text != null && !confirm);
        row.Button.IsEnabled = !_hub.Busy;
        row.Admin.Visibility = Visible(tweak.Admin && text != null && !confirm && !applying);
        row.Confirm.Visibility = Visible(confirm);
        if (!confirm) return;
        row.SetButton(row.Yes, tweak.Button, tweak.Admin, false, $"{tweak.Button}: se corta unos segundos");
        row.Warning.Text = "Se corta unos segundos y vuelve sola." + (tweak.Admin ? " Windows te va a pedir permiso." : "");
    }

    void FillCable(Row row)
    {
        var (level, word, detail, button) = (Level.Unknown, "", "", (string?)null);
        var age = "";
        if (_hub.ReadingModem) word = "Leyendo…";
        else if (!_hub.HasLogin) (word, detail, button) = ("Falta la clave", "Con la clave del módem puedo leer la señal.", "Ir a Ajustes");
        else if (_hub.ModemNote is { } note) (word, detail, button) = ("No se puede ver", note, "Probar de nuevo");
        else if (_hub.Modem is { } modem)
        {
            (level, detail) = Signal.Judge(modem);
            word = level switch { Level.Good => "Está bien", Level.Fair => "Está floja", Level.Bad => "Está mal", _ => "No se puede ver" };
            var past = DateTime.Now - modem.At;
            age = past.TotalMinutes < 1 ? "Leído recién."
                : past.TotalMinutes < 60 ? $"Leído hace {(int)past.TotalMinutes} min."
                : $"Leído hace {(int)past.TotalHours} h.";
        }
        else (word, button) = ("Sin leer", "Leer");

        if (age != "") detail += "\n" + age;
        row.Show("Señal del cable del módem", $"Muestra si la señal de {_hub.Settings.Provider} llega bien a tu casa.", level, word, detail);
        row.SetButton(row.Button, button, false, false, $"{button}: señal del cable");
        row.Button.Visibility = Visible(button != null);
        row.Button.IsEnabled = button == "Ir a Ajustes" || !_hub.Busy;
        row.Admin.Visibility = row.Confirm.Visibility = Visibility.Collapsed;
    }

    async void Press(string id)
    {
        if (id == CableId)
        {
            if (!_hub.HasLogin) _window.AskPassword("Para ver la señal del cable hace falta la clave del módem.");
            else await _hub.ReadModem();
            return;
        }
        if (_hub.Busy || _hub.Tweaks?.FirstOrDefault(t => t.Id == id) is not { } tweak) return;
        if (id == "reparar" && !_confirming)
        {
            _confirming = true;
            Refresh();
            var cancel = _rows[id].No;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => cancel.Focus());
            return;
        }
        _confirming = false;
        _notes.Remove(id);
        var task = tweak.State == TweakState.Applied ? _hub.Undo(id) : _hub.Apply(id);
        Refresh();
        var result = await task;
        if (result != "") _notes[id] = result;
        Refresh();
        // El botón estuvo deshabilitado mientras tanto: el foco vuelve a la fila donde estaba la persona.
        if (IsVisible && _rows[id].Button.IsVisible) _rows[id].Button.Focus();
    }

    void Cancel()
    {
        _confirming = false;
        Refresh();
        var button = _rows["reparar"].Button;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => button.Focus());
    }

    internal void Note(string id, string text)
    {
        _notes[id] = text;
        Refresh();
    }

    Row Get(string id)
    {
        if (_rows.TryGetValue(id, out var row)) return row;
        row = _rows[id] = new Row(id switch
        {
            "dns" => "\uE774", "energia" => "\uE945", "recepcion" => "\uE896",
            "wifi" => "\uE701", "entrega" => "\uE895", CableId => "\uE839", _ => "\uE90F",
        });
        row.Button.Click += (_, _) => Press(id);
        row.Yes.Click += (_, _) => Press(id);
        row.No.Click += (_, _) => Cancel();
        row.Confirm.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Cancel(); } };
        return row;
    }

    static bool Place(Panel panel, List<Row> rows)
    {
        for (var i = 0; i < rows.Count; i++) rows[i].Line.Visibility = Visible(i > 0);
        if (panel.Children.Cast<UIElement>().SequenceEqual(rows.Select(r => r.Root))) return false;
        panel.Children.Clear();
        foreach (var row in rows)
        {
            (row.Root.Parent as Panel)?.Children.Remove(row.Root);
            panel.Children.Add(row.Root);
        }
        return true;
    }

    static Visibility Visible(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    // Cambia el texto y, si el control es una zona viva, lo anuncia al lector de pantalla.
    internal static void Say(TextBlock block, string text)
    {
        block.Visibility = Visible(text != "");
        if (block.Text == text) return;
        block.Text = text;
        if (AutomationProperties.GetLiveSetting(block) != AutomationLiveSetting.Off)
            UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    // Una fila: icono, qué es y por qué, cómo está, y el botón. Se arma una vez y después solo se le cambian los textos.
    sealed class Row
    {
        public readonly StackPanel Root = new();
        public readonly Grid Grid;
        public readonly Rectangle Line = new();
        public readonly Button Button = new(), Yes = new(), No = new() { Content = "Cancelar", MinWidth = 96 };
        public readonly TextBlock Admin, Warning;
        public readonly WrapPanel Confirm = new() { Margin = new(36, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        readonly TextBlock _title, _why, _word, _detail, _note;
        readonly ContentControl _mark = new();
        readonly DockPanel _state = new();

        public Row(string icon)
        {
            Line.SetResourceReference(StyleProperty, "Divider");
            var grid = Grid = new() { Margin = new(16, 14, 16, 14) };
            foreach (var (width, min) in new[] { (GridLength.Auto, 36.0), (new GridLength(1, GridUnitType.Star), 0), (new GridLength(1, GridUnitType.Star), 0), (GridLength.Auto, 168) })
                grid.ColumnDefinitions.Add(new() { Width = width, MinWidth = min });
            grid.RowDefinitions.Add(new());
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });

            var picture = new Glyph { Text = icon };
            picture.SetResourceReference(StyleProperty, "Icon");
            (picture.FontSize, picture.HorizontalAlignment) = (20, HorizontalAlignment.Left);
            Add(grid, picture, 0);

            var what = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 16, 0) };
            what.Children.Add(_title = Text("Strong"));
            what.Children.Add(_why = Text("Caption"));
            Add(grid, what, 1);

            var how = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 16, 0) };
            _mark.SetResourceReference(StyleProperty, "Mark");
            _mark.Margin = new(0, 0, 8, 0);
            _state.Children.Add(_mark);
            _state.Children.Add(_word = Text("Strong"));
            AutomationProperties.SetLiveSetting(_word, AutomationLiveSetting.Polite);
            how.Children.Add(_state);
            how.Children.Add(_detail = Text("Caption"));
            how.Children.Add(_note = Text("Caption"));
            _note.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            _note.Margin = new(0, 4, 0, 0);
            AutomationProperties.SetLiveSetting(_note, AutomationLiveSetting.Polite);
            Add(grid, how, 2);

            var act = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            Button.HorizontalAlignment = HorizontalAlignment.Stretch;
            Admin = Text("Caption", "Windows te va a pedir permiso");
            (Admin.MaxWidth, Admin.TextAlignment, Admin.Margin) = (168, TextAlignment.Center, new(0, 4, 0, 0));
            act.Children.Add(Button);
            act.Children.Add(Admin);
            Add(grid, act, 3);

            Warning = Text("Body");
            (Warning.VerticalAlignment, Warning.Margin) = (VerticalAlignment.Center, new(0, 0, 16, 0));
            Yes.MinWidth = 96;
            No.Margin = new(8, 0, 0, 0);
            Confirm.Children.Add(Warning);
            Confirm.Children.Add(Yes);
            Confirm.Children.Add(No);
            System.Windows.Controls.Grid.SetRow(Confirm, 1);
            System.Windows.Controls.Grid.SetColumnSpan(Confirm, 4);
            grid.Children.Add(Confirm);

            Root.Children.Add(Line);
            Root.Children.Add(grid);
        }

        public void Show(string title, string why, Level level, string word, string detail, string? note = null)
        {
            Say(_title, title);
            Say(_why, why);
            _mark.Content = level;
            _state.Visibility = Visible(word != "");
            Say(_word, word);
            Say(_detail, detail);
            Say(_note, note ?? "");
        }

        public void SetButton(Button button, string? text, bool shield, bool accent, string name)
        {
            // MS: 2026-12-22: solo se toca lo que cambió, así el botón con foco no parpadea cada 2 segundos.
            if (!Equals(button.Content, text)) button.Content = text;
            var template = shield ? (DataTemplate)button.FindResource("WithIcon") : null;
            if (button.ContentTemplate != template) (button.Tag, button.ContentTemplate) = ("\uEA18", template);
            if (accent) button.SetResourceReference(StyleProperty, "AccentButtonStyle");
            else button.ClearValue(StyleProperty);
            AutomationProperties.SetName(button, name);
        }

        static TextBlock Text(string style, string text = "")
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            block.SetResourceReference(StyleProperty, style);
            return block;
        }

        static void Add(Grid grid, FrameworkElement child, int column)
        {
            System.Windows.Controls.Grid.SetColumn(child, column);
            grid.Children.Add(child);
        }
    }
}
