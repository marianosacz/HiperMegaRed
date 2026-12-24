namespace HiperMegaRed;

static partial class Render
{
    static SettingsPage SettingsOf(MainWindow window) => PageOf<SettingsPage>(window);

    static partial void Settings()
    {
        Hub Saved() => new() { Settings = new() { PlanDown = 300 }, HasLogin = true, StartWithWindows = true };

        Shot("ajustes-nuevo", Page.Settings, new());
        Shot("ajustes-nuevo-entero", Page.Settings, new(), height: 1000);
        Shot("ajustes-guardado", Page.Settings, Saved(), height: 1000);
        Shot("ajustes-otro", Page.Settings, new() { Settings = new() { PlanDown = 200 } });
        Shot("ajustes-otro-invalido", Page.Settings, new() { Settings = new() { PlanDown = 200 } }, after: w => SettingsOf(w).Custom.Text = "20a");
        Shot("ajustes-probando", Page.Settings, new(), after: w =>
        {
            var page = SettingsOf(w);
            page.User.Text = "usuario";
            page.Password.Password = "xxxxxxxx";
            page.ShowTesting();
        });
        Shot("ajustes-rechazada", Page.Settings, new(), after: w =>
        {
            var page = SettingsOf(w);
            page.User.Text = "usuario";
            page.Password.Password = "xxxxxxxx";
            page.ShowResult(false, "El módem no aceptó el usuario o la clave.");
        });
        Shot("ajustes-aceptada", Page.Settings, Saved(), after: w => SettingsOf(w).ShowResult(true, "Entré al módem. Guardé la clave."));
        Shot("ajustes-motivo", Page.Settings, new(), after: w => SettingsOf(w).AskPassword("Para reiniciarlo desde acá hace falta la clave del módem."));
        Shot("ajustes-cambiar", Page.Settings, Saved(), after: w => SettingsOf(w).AskPassword(null));

        Shot("ajustes-chica", Page.Settings, Saved(), 900, 600);
        Shot("ajustes-grande", Page.Settings, Saved(), scale: 1.25);
        Shot("ajustes-grande-motivo", Page.Settings, new() { Settings = new() { PlanDown = 200 } }, scale: 1.25,
            after: w => SettingsOf(w).AskPassword("Para reiniciarlo desde acá hace falta la clave del módem."));
        Shot("ajustes-grande-abajo", Page.Settings, Saved(), scale: 1.25, after: w => SettingsOf(w).Scroll.ScrollToEnd());
    }
}
