using System.Windows;
using System.Windows.Threading;
using Melon.Update;

namespace Melon;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        base.OnStartup(e);
        // Directorio de trabajo neutro: los procesos hijos (WebView2, scripts) lo heredan, y si fuera la
        // carpeta de Melon, la bloquearían y no se podría reemplazar al actualizar ni borrar al desinstalar.
        try { Environment.CurrentDirectory = Services.AppPaths.LocalDir; } catch { }

        // "Desinstalar" desde Configuración → Aplicaciones ejecuta: Melon.exe --uninstall
        if (e.Args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
        {
            if (MessageBox.Show("¿Desinstalar Melon de esta PC?\n\nTus sesiones y la configuración quedan guardadas en %APPDATA%\\Melon " +
                                "(si volvés a instalar, siguen ahí).", "Desinstalar Melon",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                Updater.Uninstall();
                MessageBox.Show("Melon se desinstaló.", "Melon", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        // Una sola instancia: si ya hay un Melon abierto (por ejemplo, en la bandeja), se muestra ése.
        _single = new Services.SingleInstance();
        if (!_single.IsFirst)
        {
            if (_single.SendToFirst(e.Args)) { Shutdown(); return; }
            // La otra no respondió (colgada o cerrándose): seguir y abrir ésta.
        }

        Updater.AfterStart();
        var main = new MainWindow();
        _single.Activated += args => Dispatcher.BeginInvoke(() => main.ActivateFromOtherInstance(args));
        _single.StartListening();

        // Iniciado con Windows: arrancar oculto en la bandeja (o minimizado), según Opciones.
        var s = Services.AppSettings.Current;
        if (e.Args.Contains("--startup", StringComparer.OrdinalIgnoreCase) && s.StartMinimized)
        {
            main.ShowActivated = false;
            main.WindowState = WindowState.Minimized;
            main.Show();
            if (s.CloseToTray || s.MinimizeToTray) main.HideToTray();
        }
        else main.Show();
    }

    private Services.SingleInstance? _single;

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.ToString(), "Melon — error inesperado", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
