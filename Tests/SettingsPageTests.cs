namespace HiperMegaRed;

static partial class SelfTest
{
    static void T_SettingsPage_Megas()
    {
        Equal<int?>(200, SettingsPage.Megas(" 200 "), "número con espacios");
        Equal<int?>(10000, SettingsPage.Megas("10000"), "tope");
        foreach (var bad in new[] { "", "0", "-5", "10001", "1.000", "12,5", "300 megas", "abc" })
            Equal<int?>(null, SettingsPage.Megas(bad), bad);
    }
}
