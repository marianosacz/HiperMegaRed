namespace HiperMegaRed;

// Effect: lo que la persona va a notar. ToString: lo que dice el lector de pantalla.
sealed record Use(string Icon, string Name, Level Level, string Word, string Effect) { public override string ToString() => $"{Name}: {Word}. {Effect}"; }

// "Para qué te alcanza": sale solo de lo que recibe, sin mirar el reloj ni la red.
static class Uses
{
    // loss: % que se pierde ahora; delay: ms que tarda ahora; NaN = todavía no se sabe.
    public static Use[] From(SpeedResult? last, double loss, double delay, Diagnosis now)
    {
        if (now.Health == Health.Down)
            return All(Level.Bad, "No anda", "No vas a poder llamar", "No van a cargar", "Solo los que no usan internet");
        // Así avisa el vigía que el módem se está reiniciando.
        if (now is { Health: Health.Unknown, Spot: Spot.Modem })
            return All(Level.Unknown, "En pausa", "Vuelven al terminar", "Vuelven al terminar", "Vuelven al terminar");
        if (last is not { Down: > 0, Up: > 0 })
            return All(Level.Unknown, "Falta medir", "Depende de la subida", "Depende de la bajada", "Depende de la demora");

        // MS: 2026-12-22: si arriba dice que internet anda bien, una pérdida chica no puede decir otra cosa acá abajo.
        if (now.Health == Health.Good) loss = 0;
        var busy = now.Spot == Spot.Home ? Level.Fair : Level.Good;
        var shaky = now.Spot is Spot.Home or Spot.Wifi && now.Title != Judge.SlowWifi ? Level.Fair : Level.Good;
        var lost = now.Spot == Spot.Dns ? Level.Fair : Level.Good;

        delay = double.MaxNumber(delay, last.IdleMs);

        var (calls, callsEffect) = Worst("Se ven y se escuchan bien",
            (High(loss, 2, 15), "La imagen se puede trabar", "Se van a cortar a cada rato"),
            (Low(Math.Min(last.Down, last.Up), 3, 1), "La imagen se va a ver borrosa", "Alcanza solo sin cámara"),
            (High(delay, 100, 300), "Se van a pisar al hablar", "La voz va a llegar tarde"),
            (shaky, "La imagen se puede trabar", ""),
            (lost, "Puede costar que conecten", ""));
        var (movies, moviesEffect) = Worst(last.Down >= 50 ? "Te sobra velocidad" : "Se ven bien",
            (Low(last.Down, 25, 8), "Se ven, pero con menos calidad", "Se van a frenar para cargar"),
            (High(loss, 15, 40), "Se pueden frenar para cargar", "Se van a frenar para cargar"),
            (busy, "Se pueden frenar para cargar", ""),
            (lost, "Pueden tardar en empezar", ""));
        var (games, gamesEffect) = Worst("Responden al instante",
            (High(loss, 1, 5), "Vas a notar algún salto", "Vas a notar saltos seguido"),
            (High(delay, 50, 150), "Van a responder con demora", "Van a responder muy tarde"),
            (shaky, "Vas a notar algún salto", ""),
            (lost, "Puede costar que conecten", ""));
        return [Calls(calls, Word(calls), callsEffect), Movies(movies, Word(movies), moviesEffect), Games(games, Word(games), gamesEffect)];
    }

    static Use Calls(Level level, string word, string effect) => new("\uE714", "Videollamadas", level, word, effect);
    static Use Movies(Level level, string word, string effect) => new("\uE7F4", "Películas en 4K", level, word, effect);
    static Use Games(Level level, string word, string effect) => new("\uE7FC", "Juegos", level, word, effect);
    static Use[] All(Level level, string word, string calls, string movies, string games) => [Calls(level, word, calls), Movies(level, word, movies), Games(level, word, games)];

    static string Word(Level level) => level switch { Level.Good => "Bien", Level.Fair => "Regular", _ => "Mal" };

    // Cuanto más, peor. Un dato que falta (-1 o NaN) no baja a nadie.
    static Level High(double value, double fair, double bad) => value >= bad ? Level.Bad : value >= fair ? Level.Fair : Level.Good;
    static Level Low(double value, double good, double fair) => value >= good ? Level.Good : value >= fair ? Level.Fair : Level.Bad;

    // Manda lo peor; entre iguales, lo primero de la lista.
    static (Level, string) Worst(string fine, params (Level Level, string Fair, string Bad)[] reasons)
    {
        var worst = reasons.MaxBy(r => r.Level);
        return (worst.Level, worst.Level switch { Level.Good => fine, Level.Fair => worst.Fair, _ => worst.Bad });
    }
}
