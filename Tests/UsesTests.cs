namespace HiperMegaRed;

// Las cuentas de Inicio: para qué alcanza, dónde está el problema y cómo se dicen los números.
static partial class SelfTest
{
    static readonly Diagnosis Fine = new(Health.Good, Spot.None, "", "", Advice.None), Lossy = new(Health.Slow, Spot.Isp, Judge.Trouble, "", Advice.RestartModem);

    static SpeedResult Speed(double down = 180, double up = 17, double ms = 12) => new(Dawn, down, up, ms, 30, 60, 2, 0, 90, false);

    // "Bien Bien Mal" = videollamadas, películas, juegos.
    static string Words(SpeedResult? last, double loss, Diagnosis now, double delay = double.NaN) => string.Join(" ", Uses.From(last, loss, delay, now).Select(u => u.Word));

    static void T_Uses_Limits()
    {
        Equal("Regular Bien Mal", Words(Speed(), 9, Lossy), "9 % de pérdida");
        Equal("Bien Bien Bien", Words(Speed(), .9, Lossy), "casi sin pérdida");
        Equal("Bien Bien Regular", Words(Speed(), 1, Lossy), "1 %");
        Equal("Regular Bien Regular", Words(Speed(), 2, Lossy), "2 %");
        Equal("Mal Regular Mal", Words(Speed(), 15, Lossy), "15 %");
        Equal("Mal Mal Mal", Words(Speed(), 40, Lossy), "40 %");
        Equal("Bien Bien Bien", Words(Speed(25, 3, 49), 0, Fine), "justo lo que hace falta");
        Equal("Regular Regular Regular", Words(Speed(24.9, 2.9, 50), 0, Fine), "apenas menos");
        Equal("Bien Mal Bien", Words(Speed(7.9), 0, Fine), "poca bajada");
        Equal("Mal Bien Bien", Words(Speed(100, .9), 0, Fine), "casi sin subida");
        Equal("Regular Bien Regular", Words(Speed(ms: 149), 0, Fine), "demora alta");
        Equal("Mal Bien Mal", Words(Speed(ms: 300), 0, Fine), "demora altísima");
        Equal("Mal Bien Mal", Words(Speed(), 0, Lossy, 400), "demora altísima ahora, aunque al medir era buena");
        Equal("Regular Bien Mal", Words(Speed(ms: 200), 0, Fine, 12), "la peor de las dos");
        Equal("Bien Bien Bien", Words(Speed(45, 9), 0, Lossy with { Spot = Spot.Wifi, Title = Judge.SlowWifi }), "un Wi-Fi que no da para el plan, pero anda bien");
    }

    // El cartel de arriba manda: si dice que anda bien, la pérdida no baja a nadie; cortada, no anda ninguno.
    static void T_Uses_NeverContradictTheStatus()
    {
        Equal("Bien Bien Bien", Words(Speed(), 2.9, Fine), "anda bien, con un poco de pérdida");
        foreach (var last in new[] { Speed(), null })
            Equal("No anda No anda No anda", Words(last, double.NaN, Fine with { Health = Health.Down, Spot = Spot.Isp }), "cortada");
        Equal("En pausa En pausa En pausa", Words(Speed(), 100, Fine with { Health = Health.Unknown, Spot = Spot.Modem }), "reiniciando");
        Equal("Regular Regular Regular", Words(Speed(), 0, Lossy with { Spot = Spot.Home }), "línea ocupada");
        Equal("Regular Bien Regular", Words(Speed(), 0, Lossy with { Spot = Spot.Wifi }), "Wi-Fi flojo");
        Equal("Regular Regular Regular", Words(Speed(), 0, Lossy with { Spot = Spot.Dns }), "páginas que no abren");
    }

    static void T_Uses_MissingData()
    {
        Equal("Falta medir Falta medir Falta medir", Words(null, 0, Fine), "nunca se midió");
        Equal("Falta medir Falta medir Falta medir", Words(Speed(-1, -1), 0, Fine), "medición sin datos");
        Equal("Bien Bien Bien", Words(Speed(ms: -1), double.NaN, Lossy), "sin demora ni pérdida");
        // Un solo número de pérdida en la pantalla: el de la tarjeta.
        foreach (var loss in new[] { 0.0, 1, 3, 20, 50 })
            Check(Uses.From(Speed(), loss, 10, Lossy).All(u => u.Effect.Length is > 0 and < 32 && !u.Effect.Contains('%')), $"consecuencias con {loss} %");
    }

    static void T_Home_WhereItFails()
    {
        // 60 pasadas en 5 minutos; de las primeras, tantas sin respuesta del primer salto.
        static Tick[] Passes(int lost, double isp = 8) => [.. Enumerable.Range(0, 60).Select(i => new Tick(Dawn.AddSeconds(5 * i), true, 2, i < lost ? -1 : isp, 9, 9, 10, null, default, null))];
        Equal(3, HomePage.Broken(Lossy, Passes(2)), "el primer salto pierde 3 %");
        Equal(5, HomePage.Broken(Lossy, Passes(1)), "el primer salto pierde 1,7 %");
        Equal(3, HomePage.Broken(Lossy, Passes(0, double.NaN)), "primer salto desconocido");
        Equal(3, HomePage.Broken(Lossy, []), "sin pasadas");
        Equal(3, HomePage.Broken(Lossy with { Title = Judge.BelowPlan }, Passes(0)), "menos que el plan");

        var cut = Lossy with { Health = Health.Down };
        Equal(5, HomePage.Broken(cut, Passes(50)), "cortada, y el proveedor contesta ahora");
        Equal(3, HomePage.Broken(cut, Passes(60)), "cortada, y el proveedor no contesta");
        Equal(1, HomePage.Broken(cut with { Spot = Spot.Modem }, []), "el módem no contesta");
        Equal(0, HomePage.Broken(cut with { Spot = Spot.Pc }, []), "sin red");
        Equal(1, HomePage.Broken(Lossy with { Spot = Spot.Wifi }, []), "Wi-Fi flojo");
        Equal(6, HomePage.Broken(Lossy with { Spot = Spot.Dns }, []), "páginas que no abren");
        Equal(0, HomePage.Broken(Lossy with { Spot = Spot.Home, Detail = "Esta compu está usando…" }, []), "ocupada por esta compu");
        Equal(2, HomePage.Broken(Lossy with { Spot = Spot.Home, Detail = "Otro equipo de la casa está usando…" }, []), "ocupada por otro equipo");
        Equal(-1, HomePage.Broken(Fine, Passes(10)), "anda bien");
    }

    static void T_Home_Words()
    {
        var now = new DateTime(2026, 12, 22, 18, 0, 0);
        Equal("hoy a las 17:48", HomePage.When(now.AddMinutes(-12), now), "hoy");
        Equal("ayer a las 9:10", HomePage.When(now.Date.AddHours(-14.8333333), now), "ayer");
        Equal("el 14/12 a la 1:05", HomePage.When(new(2026, 12, 14, 1, 5, 0), now), "otro día, a la una");

        foreach (var (value, text) in new[] { (180.4, "180"), (17.3, "17"), (3.42, "3,4"), (3, "3"), (9.96, "10"), (0, "0"), (-1, "–"), (double.NaN, "–") })
            Equal(text, Format.Number(value), $"{value}");

        Equal("unos 3 minutos", HomePage.RestartTime(new()), "sin saber cuánto tarda");
        Equal("unos 2 minutos", HomePage.RestartTime(new() { RestartSeconds = 95 }), "95 segundos");
        Equal("un minuto", HomePage.RestartTime(new() { RestartSeconds = 50 }), "50 segundos");
    }

    // El tiempo que falta arranca en 15, nunca sube y termina en 0.
    static void T_Home_SecondsLeft()
    {
        var left = new[] { SpeedStage.Idle, SpeedStage.Down, SpeedStage.Up }
            .SelectMany(stage => Enumerable.Range(0, 11).Select(i => HomePage.SecondsLeft(new(stage, i / 10.0, 0, 0)))).ToArray();
        Equal(15, left[0], "al empezar");
        Equal(0, left[^1], "al terminar");
        Check(left.Zip(left.Skip(1)).All(p => p.Second <= p.First), "subió: " + string.Join(" ", left));
        Equal(0, HomePage.SecondsLeft(new(SpeedStage.Done, 1, 0, 0)), "lista");
    }
}
