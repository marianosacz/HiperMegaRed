using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace HiperMegaRed;

// Un dato crudo (una pasada o un minuto) y un punto ya agrupado. NaN = sin dato.
readonly record struct Sample(DateTime At, double Down, double Up, double PcDown, double PcUp, double Ms, double Loss);
readonly record struct Bucket(DateTime At, double Down, double Up, double PcDown, double PcUp, double Ms, double Loss, double LossPeak);

// Cuentas de los gráficos: funciones puras.
static class ChartMath
{
    // Reparte [from, to) en hasta max tramos de por lo menos minStep. Un tramo sin datos queda en NaN: es un hueco.
    public static Bucket[] Group(IReadOnlyList<Sample> samples, DateTime from, DateTime to, TimeSpan minStep, int max = 200)
    {
        var span = (to - from).Ticks;
        if (span <= 0) return [];
        var n = (int)Math.Clamp((span + minStep.Ticks - 1) / minStep.Ticks, 1, max);
        var groups = new List<Sample>?[n];
        foreach (var s in samples)
        {
            var offset = (s.At - from).Ticks;
            if (offset < 0 || offset > span) continue;
            (groups[Math.Min(n - 1, (int)((double)offset / span * n))] ??= []).Add(s);
        }
        var result = new Bucket[n];
        for (var i = 0; i < n; i++)
        {
            var at = from.AddTicks(span / n * i);
            if (groups[i] is not { } g)
            {
                result[i] = new(at, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
                continue;
            }
            // Todos los minutos valen lo mismo, igual que en el informe: en los malos se mira más seguido. Max deja afuera los NaN.
            result[i] = new(at, Mean(g, s => s.Down), Mean(g, s => s.Up), Mean(g, s => s.PcDown), Mean(g, s => s.PcUp),
                Median(g.Select(s => s.Ms)), Mean(g, s => s.Loss), g.Max(s => s.Loss));
        }
        return result;
    }

    // MS: 2026-12-22: lo que se pierde durante un corte ya lo marca el corte. Sumado acá es un 100 que aplasta la escala y no deja ver
    // la pérdida de todos los días. El informe hace lo mismo. length = cuánto abarca cada dato.
    public static Sample[] OutsideCuts(Sample[] samples, IReadOnlyList<Outage> cuts, TimeSpan length) =>
        [.. samples.Select(s => cuts.Any(c => s.At < c.End && s.At + length >= c.Start) ? s with { Loss = double.NaN } : s)];

    static double Mean(List<Sample> g, Func<Sample, double> pick)
    {
        double sum = 0;
        var count = 0;
        foreach (var s in g)
            if (pick(s) is var v && !double.IsNaN(v)) { sum += v; count++; }
        return count == 0 ? double.NaN : sum / count;
    }

    public static double Median(IEnumerable<double> values)
    {
        var v = values.Where(x => !double.IsNaN(x)).Order().ToArray();
        return v.Length == 0 ? double.NaN : (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
    }

    // Las pasadas del vigía como datos. El uso de toda la casa llega cada tanto y vale desde la muestra anterior.
    public static Sample[] FromTicks(IReadOnlyList<Tick> ticks)
    {
        var home = new Rates?[ticks.Count];
        Rates? next = null;
        var nextAt = DateTime.MinValue;
        for (var i = ticks.Count - 1; i >= 0; i--)
        {
            var t = ticks[i];
            if (!t.Link || (i + 1 < ticks.Count && ticks[i + 1].At - t.At > TimeSpan.FromSeconds(30))) next = null;
            if (t.Home != null) (next, nextAt) = (t.Home, t.At);
            if (next != null && nextAt - t.At <= TimeSpan.FromSeconds(70)) home[i] = next;
        }
        var probes = Judge.NetProbes(ticks);
        return ticks.Select((t, i) =>
        {
            var seen = probes.Select(p => p(t)).Where(v => !double.IsNaN(v)).ToArray();
            var ms = Median(new[] { t.NetA, t.NetB }.Select(x => x >= 0 ? x : double.NaN));
            return new Sample(t.At, home[i]?.Down ?? double.NaN, home[i]?.Up ?? double.NaN,
                t.Link ? t.Pc.Down : double.NaN, t.Link ? t.Pc.Up : double.NaN, ms, seen.Length == 0 ? double.NaN : 100.0 * seen.Count(v => v < 0) / seen.Length);
        }).ToArray();
    }

    // Máximo redondo del eje (su mitad también es redonda).
    public static double Nice(double value)
    {
        if (!(value > 0) || double.IsInfinity(value)) return 1;
        var unit = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var k in new[] { 1.0, 2, 4, 6, 10 })
            if (value <= k * unit * 1.000001) return k * unit;
        return 10 * unit;
    }

    // Sube apenas hace falta y baja recién cuando los datos caen a un tercio: en vivo la escala no salta.
    public static double Scale(double dataMax, double previous, double floor)
    {
        var nice = Nice(Math.Max(double.IsNaN(dataMax) ? 0 : dataMax, floor));
        return previous >= nice && previous < nice * 3 ? previous : nice;
    }

    // Marcas de hora redondas. Grid = dónde va la raya; At = dónde va el texto.
    public static List<(DateTime Grid, DateTime At, string Text)> TimeMarks(DateTime from, DateTime to)
    {
        var list = new List<(DateTime, DateTime, string)>();
        var span = to - from;
        if (span > TimeSpan.FromDays(2))
        {
            for (var day = from.Date; day < to; day = day.AddDays(1))
                if (day.AddHours(12) is var noon && noon > from && noon < to)
                    list.Add((day, noon, day.ToString("ddd d", Format.Ar).Replace(".", "")));
            return list;
        }
        var minutes = span.TotalMinutes <= 3 ? 1 : span.TotalMinutes <= 7 ? 2 : span.TotalMinutes <= 20 ? 5
            : span.TotalMinutes <= 90 ? 15 : span.TotalHours <= 8 ? 120 : 360;
        var step = TimeSpan.FromMinutes(minutes).Ticks;
        for (var t = new DateTime((from.Ticks + step - 1) / step * step, from.Kind); t <= to; t = t.AddTicks(step))
            list.Add((t, t, t.ToString("HH:mm", CultureInfo.InvariantCulture)));
        return list;
    }

    // Dónde escribir cada corte sin encimar textos: primero los más largos; el que no entra queda sin texto (null).
    public static double?[] PlaceLabels(IReadOnlyList<(double X, double Width, double Weight)> marks, double left, double right)
    {
        var placed = new double?[marks.Count];
        var used = new List<(double From, double To)>();
        foreach (var i in Enumerable.Range(0, marks.Count).OrderByDescending(i => marks[i].Weight))
        {
            var (x, width, _) = marks[i];
            foreach (var start in new[] { x - 6, x + 6 - width })
            {
                if (start < left - 6 || start + width > right + 1 || used.Any(u => start < u.To + 8 && start + width > u.From - 8)) continue;
                placed[i] = start;
                used.Add((start, start + width));
                break;
            }
        }
        return placed;
    }
}

enum SeriesKind { Area, Dashed, Line, Bars }

// Peak solo en las barras: el peor momento de cada tramo, para que un pico no se pierda al agrupar.
sealed record ChartSeries(string Name, SeriesKind Kind, double[] Values, double[]? Peak = null);

sealed record ChartCut(DateTime Start, DateTime End, string Text, bool Ours);

sealed record ChartData(DateTime From, DateTime To, DateTime[] At, IReadOnlyList<ChartSeries> Series, double Max, IReadOnlyList<ChartCut> Cuts);

// Gráfico contra el tiempo. NaN = sin datos: la línea se interrumpe.
sealed class Chart : FrameworkElement
{
    const double LeftAxis = 36, HoursHeight = 20, CutBand = 22;

    static DependencyProperty Color(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(Chart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    static readonly DependencyProperty AccentProperty = Color("Accent"), TextProperty = Color("Text"), StrongProperty = Color("Strong"),
        GuideProperty = Color("Guide"), CriticalProperty = Color("Critical"), CautionProperty = Color("Caution"), SurfaceProperty = Color("Surface");

    ChartData? _data;
    double? _mouse;          // x del mouse
    DateTime? _key;          // punto elegido con el teclado: se guarda la hora para que no se corra en vivo

    public string Title { get; set; } = "";
    public string Unit { get; set; } = "";   // " megas", " ms", " de cada 100"
    public bool Hours { get; set; }
    public bool NameCuts { get; set; }

    public Chart()
    {
        Focusable = true;
        SetResourceReference(FocusVisualStyleProperty, "DefaultControlFocusVisualStyle");
        SetResourceReference(AccentProperty, "AccentFillColorDefaultBrush");
        SetResourceReference(TextProperty, "TextFillColorSecondaryBrush");
        SetResourceReference(StrongProperty, "TextFillColorPrimaryBrush");
        SetResourceReference(GuideProperty, "DividerStrokeColorDefaultBrush");
        SetResourceReference(CriticalProperty, "SystemFillColorCriticalBrush");
        SetResourceReference(CautionProperty, "SystemFillColorCautionBrush");
        SetResourceReference(SurfaceProperty, "SolidBackgroundFillColorBaseBrush");
    }

    Brush Get(DependencyProperty p) => (Brush)GetValue(p);

    // MS: 2026-12-22: PushOpacity arma una capa aparte por cada barra: sin placa de video, tener abierto Monitoreo gastaba
    // hasta un tercio de un núcleo.
    static Brush Faint(Brush brush, double opacity)
    {
        brush = brush.CloneCurrentValue();
        brush.Opacity *= opacity;
        brush.Freeze();
        return brush;
    }

    public void Show(ChartData data)
    {
        _data = data;
        InvalidateVisual();
    }

    // Para las fotos: deja el punto elegido como si se hubiera usado el teclado.
    internal void Select(DateTime at)
    {
        _key = at;
        InvalidateVisual();
    }

    Rect Plot
    {
        get
        {
            var top = NameCuts ? CutBand : 8;
            return new Rect(LeftAxis, top, Math.Max(1, ActualWidth - LeftAxis - 4), Math.Max(1, ActualHeight - top - (Hours ? HoursHeight : 4)));
        }
    }

    int? CursorIndex
    {
        get
        {
            if (_data is not { At.Length: > 0 } d) return null;
            var n = d.At.Length;
            if (_mouse is { } x) return Math.Clamp((int)((x - Plot.Left) / Plot.Width * n), 0, n - 1);
            if (_key is not { } at) return null;
            var i = Array.FindLastIndex(d.At, t => t <= at);
            return Math.Max(0, i);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));   // para que el mouse valga en todo el gráfico
        if (_data is not { At.Length: > 0 } d) return;
        var plot = Plot;
        var n = d.At.Length;
        var span = (double)(d.To - d.From).Ticks;
        double X(int i) => plot.Left + (i + .5) / n * plot.Width;
        double At(DateTime t) => plot.Left + Math.Clamp((t - d.From).Ticks / span, 0, 1) * plot.Width;
        double Y(double v) => plot.Bottom - Math.Clamp(v / d.Max, 0, 1) * plot.Height;

        var guide = new Pen(Get(GuideProperty), 1);
        foreach (var m in new[] { 0, d.Max / 2, d.Max })
        {
            var y = Math.Round(Y(m)) + .5;
            dc.DrawLine(guide, new(plot.Left, y), new(plot.Right, y));
            var t = Text(Format.Number(m));
            dc.DrawText(t, new(plot.Left - 8 - t.Width, y - t.Height / 2));
        }
        var now = Text("Ahora");
        var lastEnd = double.NegativeInfinity;
        foreach (var (grid, at, text) in ChartMath.TimeMarks(d.From, d.To))
        {
            if (grid >= d.From) dc.DrawLine(guide, new(Math.Round(At(grid)) + .5, plot.Top), new(Math.Round(At(grid)) + .5, plot.Bottom));
            if (!Hours) continue;
            var t = Text(text);
            var x = Math.Clamp(At(at) - t.Width / 2, plot.Left, Math.Max(plot.Left, plot.Right - t.Width));
            if (x < lastEnd + 8 || x + t.Width > plot.Right - now.Width - 8) continue;
            dc.DrawText(t, new(x, plot.Bottom + 4));
            lastEnd = x + t.Width;
        }
        if (Hours) dc.DrawText(now, new(plot.Right - now.Width, plot.Bottom + 4));

        foreach (var s in d.Series)
        {
            if (s.Kind == SeriesKind.Bars)
            {
                var width = Math.Max(2, plot.Width / n - 1);
                var faint = Faint(Get(CautionProperty), .4);
                for (var i = 0; i < n; i++)
                {
                    var peak = s.Peak?[i] ?? s.Values[i];
                    if (!(peak > 0)) continue;
                    var top = Math.Min(Y(peak), plot.Bottom - 2);
                    dc.DrawRectangle(faint, null, new Rect(X(i) - width / 2, top, width, plot.Bottom - top));
                    dc.DrawRectangle(Get(CautionProperty), null, new Rect(X(i) - width / 2, top, width, 2));
                    if (s.Values[i] > 0)
                    {
                        var avg = Math.Min(Y(s.Values[i]), plot.Bottom - 2);
                        dc.DrawRectangle(Get(CautionProperty), null, new Rect(X(i) - width / 2, avg, width, plot.Bottom - avg));
                    }
                }
                continue;
            }
            var brush = Get(s.Kind == SeriesKind.Area ? AccentProperty : s.Kind == SeriesKind.Dashed ? StrongProperty : TextProperty);
            var pen = new Pen(brush, s.Kind == SeriesKind.Dashed ? 1.5 : 2) { LineJoin = PenLineJoin.Round };
            if (s.Kind == SeriesKind.Dashed) pen.DashStyle = new DashStyle([3, 2], 0);
            foreach (var (from, to) in Runs(s.Values))
            {
                if (from == to)
                {
                    dc.DrawEllipse(brush, null, new(X(from), Y(s.Values[from])), 2.5, 2.5);
                    continue;
                }
                var points = Enumerable.Range(from, to - from + 1).Select(i => new Point(X(i), Y(s.Values[i]))).ToArray();
                if (s.Kind == SeriesKind.Area)
                {
                    dc.DrawGeometry(Faint(brush, .28), null, Path(new(points[0].X, plot.Bottom), [.. points, new(points[^1].X, plot.Bottom)], true));
                }
                dc.DrawGeometry(null, pen, Path(points[0], points[1..], false));
            }
        }

        DrawCuts(dc, d, plot, At);
        if (CursorIndex is { } c) DrawCursor(dc, d, plot, c, X(c), Y);
    }

    void DrawCuts(DrawingContext dc, ChartData d, Rect plot, Func<DateTime, double> x)
    {
        var cuts = d.Cuts.Where(c => c.End >= d.From && c.Start <= d.To).ToArray();
        var texts = cuts.Select(c => Text(c.Text, c.Ours ? null : Get(StrongProperty))).ToArray();
        var marks = cuts.Select((c, i) => (X: x(c.Start), Width: texts[i].Width + 16, Weight: c.Ours ? 0 : (c.End - c.Start).TotalSeconds)).ToArray();
        var places = NameCuts ? ChartMath.PlaceLabels(marks, plot.Left, plot.Right) : new double?[cuts.Length];
        for (var i = 0; i < cuts.Length; i++)
        {
            var c = cuts[i];
            var color = Get(c.Ours ? TextProperty : CriticalProperty);
            var left = Math.Round(x(c.Start));
            var width = Math.Max(2, x(c.End) - left);
            dc.DrawRectangle(Faint(color, .25), null, new Rect(left, plot.Top, width, plot.Height));
            var line = new Pen(color, 2);
            if (c.Ours) line.DashStyle = new DashStyle([2, 2], 0);
            dc.DrawLine(line, new(left + 1, plot.Top), new(left + 1, plot.Bottom));
            if (places[i] is not { } start) continue;
            // La marca va siempre sobre su línea y el texto del lado donde entró: si no, parece de otro corte.
            var before = start < marks[i].X - 7;
            var mark = before ? start + marks[i].Width - 12 : start;
            // Cruz = corte; círculo = reinicio pedido.
            var sign = new Pen(color, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (c.Ours) dc.DrawEllipse(null, sign, new(mark + 6, 10), 4, 4);
            else
            {
                dc.DrawLine(sign, new(mark + 2, 6), new(mark + 10, 14));
                dc.DrawLine(sign, new(mark + 2, 14), new(mark + 10, 6));
            }
            dc.DrawText(texts[i], new(before ? start : start + 16, 10 - texts[i].Height / 2));
        }
    }

    void DrawCursor(DrawingContext dc, ChartData d, Rect plot, int i, double x, Func<double, double> y)
    {
        dc.DrawLine(new Pen(Get(StrongProperty), 1), new(x, plot.Top), new(x, plot.Bottom));
        foreach (var s in d.Series)
            if (!double.IsNaN(s.Values[i])) dc.DrawEllipse(Get(StrongProperty), new Pen(Get(SurfaceProperty), 1), new(x, y(s.Values[i])), 3.5, 3.5);
        var lines = Describe(d, i).Select((text, k) => Text(text, k == 0 ? null : Get(StrongProperty))).ToArray();
        var size = new Size(lines.Max(l => l.Width) + 16, lines.Sum(l => l.Height) + 8);
        var left = x + 10 + size.Width <= ActualWidth ? x + 10 : Math.Max(0, x - 10 - size.Width);
        var top = Math.Max(0, Math.Min(plot.Top, ActualHeight - size.Height));
        dc.DrawRoundedRectangle(Get(SurfaceProperty), new Pen(Get(TextProperty), 1), new Rect(new Point(left, top), size), 4, 4);
        var lineTop = top + 4;
        foreach (var l in lines)
        {
            dc.DrawText(l, new(left + 8, lineTop));
            lineTop += l.Height;
        }
    }

    // Lo que dice el cartelito: la hora y los valores de ese punto.
    List<string> Describe(ChartData d, int i)
    {
        var at = d.At[i];
        var list = new List<string> { When(d, at) };
        var empty = true;
        foreach (var s in d.Series)
        {
            var v = s.Values[i];
            if (double.IsNaN(v)) continue;
            empty = false;
            list.Add($"{s.Name}: {Format.Number(v)}{Unit}");
            if (s.Peak is { } p && p[i] > v + .05) list.Add($"Peor momento: {Format.Number(p[i])}{Unit}");
        }
        if (empty) list.Add("Sin datos");
        var end = i + 1 < d.At.Length ? d.At[i + 1] : d.To;
        if (d.Cuts.FirstOrDefault(c => c.Start < end && c.End >= at) is { } cut) list.Add(cut.Text);
        return list;
    }

    static string When(ChartData d, DateTime at) => (d.To - d.From) switch
    {
        { TotalDays: > 2 } => at.ToString("ddd d, HH:mm", Format.Ar).Replace(".", ""),
        { TotalMinutes: <= 20 } => at.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        _ => at.ToString("HH:mm", CultureInfo.InvariantCulture),
    };

    // El resumen en palabras para el lector de pantalla.
    public string Summary
    {
        get
        {
            if (_data is not { } d) return $"{Title}: sin datos.";
            var parts = d.Series.Select((s, k) =>
            {
                var name = k == 0 ? Title + (d.Series.Count > 1 ? " de " + s.Name.ToLower(Format.Ar) : "") : s.Name;
                var values = s.Peak ?? s.Values;
                var best = -1;
                for (var i = 0; i < values.Length; i++)
                    if (!double.IsNaN(values[i]) && (best < 0 || values[i] > values[best])) best = i;
                if (best < 0) return $"{name}: sin datos.";
                var last = s.Values[Array.FindLastIndex(s.Values, v => !double.IsNaN(v))];
                return $"{name}: ahora {Format.Number(last)}{Unit}, máximo {Format.Number(values[best])} a las {When(d, d.At[best])}.";
            }).ToList();
            var cuts = d.Cuts.Count(c => !c.Ours && c.End >= d.From && c.Start <= d.To);
            if (NameCuts) parts.Add(cuts == 0 ? "No vi cortes." : cuts == 1 ? "1 corte." : $"{cuts} cortes.");
            if (_key != null && CursorIndex is { } c) parts.Insert(0, string.Join(", ", Describe(d, c)) + ".");
            return string.Join(" ", parts);
        }
    }

    static IEnumerable<(int From, int To)> Runs(double[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (double.IsNaN(values[i])) continue;
            var from = i;
            while (i + 1 < values.Length && !double.IsNaN(values[i + 1])) i++;
            yield return (from, i);
        }
    }

    static StreamGeometry Path(Point start, Point[] rest, bool filled)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(start, filled, filled);
        c.PolyLineTo(rest, true, true);
        return g;
    }

    FormattedText Text(string text, Brush? brush = null) => new(text, Format.Ar, FlowDirection.LeftToRight,
        new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 12, brush ?? Get(TextProperty), VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.GetPosition(this).X;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _mouse = null;
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        _key = null;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_data is not { At.Length: > 0 } d) return;
        var last = d.At.Length - 1;
        var i = _key == null ? last + 1 : CursorIndex ?? last;
        int? next = e.Key switch
        {
            Key.Left => i - 1, Key.Right => i + 1, Key.PageUp => i - 10, Key.PageDown => i + 10,
            Key.Home => 0, Key.End => last, Key.Escape => -1, _ => null,
        };
        if (next is not { } n) return;
        e.Handled = true;
        var old = Summary;
        _key = n < 0 && e.Key == Key.Escape ? null : d.At[Math.Clamp(n, 0, last)];
        InvalidateVisual();
        UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, old, Summary);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(Chart chart) : FrameworkElementAutomationPeer(chart)
    {
        protected override string GetNameCore() => chart.Summary;
        protected override string GetClassNameCore() => "Chart";
        protected override string GetLocalizedControlTypeCore() => "gráfico";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
    }
}

// No pide alto propio (solo su MinHeight) y después usa el que le toque: así una lista larga no agranda la página.
// MS: 2026-12-22: no se puede volver a medir al acomodar: WPF entra en un ciclo sin fin.
sealed class Fill : Decorator
{
    protected override Size MeasureOverride(Size constraint)
    {
        Child.Measure(new(constraint.Width, MinHeight));
        return new(Child.DesiredSize.Width, 0);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Child.Arrange(new Rect(size));
        return size;
    }
}
