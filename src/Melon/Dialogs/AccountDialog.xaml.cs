using System.Windows;
using System.Windows.Media;
using Melon.Sync;

namespace Melon.Dialogs;

/// <summary>Iniciar sesión / crear cuenta, y ver o administrar la cuenta (sincronización).</summary>
public partial class AccountDialog : Window
{
    private readonly SyncService _sync;
    private bool _working;

    private AccountDialog(SyncService sync)
    {
        InitializeComponent();
        // si cambia el mail (o el servidor) después de pedir el código, hay que pedir otro
        EmailBox.TextChanged += (_, _) => { if (_codeFor != null && _codeFor != (Server, Email)) ResetCode(); };
        _sync = sync;
        ServerBox.Text = sync.Server.Length > 0 ? sync.Server : SyncService.DefaultServer;
        ServerExpander.IsExpanded = ServerBox.Text.Length == 0;
        EmailBox.Text = sync.Email ?? "";
        _sync.StatusChanged += Refresh;
        Closed += (_, _) => _sync.StatusChanged -= Refresh;
        Mode_Changed(this, new RoutedEventArgs());
        Refresh();
        Loaded += (_, _) =>
        {
            if (LoginPanel.IsVisible) { if (EmailBox.Text.Length == 0) EmailBox.Focus(); else PassBox.Focus(); }
        };
    }

    public static void Show(Window owner, SyncService sync)
    {
        new AccountDialog(sync) { Owner = owner }.ShowDialog();
    }

    private void Refresh()
    {
        if (ChangePanel.IsVisible) return;
        bool loggedIn = _sync.IsLoggedIn && _sync.State != SyncState.NeedsLogin;
        LoginPanel.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        AccountPanel.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;

        if (_sync.State == SyncState.NeedsLogin)
        {
            ModeLogin.IsChecked = true;
            ModeRegister.IsEnabled = false;
            EmailBox.Text = _sync.Email ?? EmailBox.Text;
            LoginIntro.Text = (_sync.LastError ?? "La sesión venció.") + " Ingresá la contraseña de la cuenta para seguir sincronizando.";
        }
        if (!loggedIn) return;

        AccountEmail.Text = _sync.Email;
        AccountServer.Text = _sync.Server;
        AccountStatus.Text = _sync.State switch
        {
            SyncState.Syncing => "Sincronizando…",
            SyncState.Error => "No se pudo sincronizar.",
            _ => _sync.LastSync is { } t ? $"✔ Sincronizado ({t.ToLocalTime():dd/MM HH:mm})" : "✔ Sincronizado",
        };
        AccountError.Text = _sync.LastError ?? "";
        AccountError.Visibility = _sync.State == SyncState.Error ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        ResetCode();
        bool register = ModeRegister.IsChecked == true;
        RepeatRow.Visibility = register ? Visibility.Visible : Visibility.Collapsed;
        ForgotButton.Visibility = register ? Visibility.Collapsed : Visibility.Visible;
        SubmitButton.Content = register ? "Crear cuenta" : "Iniciar sesión";
        LoginIntro.Text = register
            ? "Con una cuenta, tus sesiones y contraseñas guardadas se sincronizan entre tus PCs. Se cifran en esta PC con tu contraseña antes de subirlas: el servidor no las puede leer."
            : "Iniciá sesión para sincronizar tus sesiones con las de tus otras PCs.";
        ShowMessage(null);
    }

    private void ShowMessage(string? text, bool error = false)
    {
        Message.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        Message.Text = text ?? "";
        Message.Foreground = error ? Brushes.IndianRed : (Brush)FindResource("FgDim");
    }

    /// <summary>Corre una operación con la ventana bloqueada y muestra el error si falla.</summary>
    private async Task<bool> RunAsync(string progress, Func<Task> op)
    {
        if (_working) return false;
        _working = true;
        IsEnabled = false;
        ShowMessage(progress);
        try
        {
            await op();
            ShowMessage(null);
            return true;
        }
        catch (ApiException ex) { ShowMessage(ex.Message, true); }
        catch (OperationCanceledException) { ShowMessage(null); }
        catch (Exception ex) { ShowMessage("Error: " + ex.Message, true); }
        finally
        {
            IsEnabled = true;
            _working = false;
        }
        return false;
    }

    private string Server => string.IsNullOrWhiteSpace(ServerBox.Text) ? SyncService.DefaultServer : ServerBox.Text.Trim().TrimEnd('/');

    /// <summary>
    /// Hay servidor y es https (http sólo en esta misma PC, para pruebas: la clave de acceso y el token
    /// viajarían sin cifrar). Si no, lo pide.
    /// </summary>
    private bool CheckServer()
    {
        if (Uri.TryCreate(Server, UriKind.Absolute, out var u)
            && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)))
            return true;
        ServerExpander.IsExpanded = true;
        ShowMessage(Server.Length == 0
            ? "Escribí la dirección de tu servidor de sincronización (en «Servidor», abajo)."
            : "La dirección del servidor tiene que empezar con https://", true);
        ServerBox.Focus();
        return false;
    }
    private string Email => EmailBox.Text.Trim().ToLowerInvariant();

    // ------------------------------------------------------------ sin sesión

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (!Email.Contains('@')) { ShowMessage("Escribí tu mail.", true); EmailBox.Focus(); return; }
        if (PassBox.Password.Length == 0) { ShowMessage("Escribí la contraseña.", true); PassBox.Focus(); return; }
        if (!CheckServer()) return;

        if (ModeRegister.IsChecked == true)
        {
            if (PassBox.Password.Length < VaultCrypto.MinPasswordLength)
            { ShowMessage($"La contraseña tiene que tener al menos {VaultCrypto.MinPasswordLength} caracteres.", true); return; }
            if (PassBox.Password != Pass2Box.Password) { ShowMessage("Las contraseñas no coinciden.", true); return; }

            // Paso 1: confirmar el mail con un código (si el mail o el servidor cambiaron, se pide de nuevo)
            if (_codeFor != (Server, Email))
            {
                await SendCodeAsync();
                return;
            }
            // Paso 2: crear la cuenta con el código
            string? code = null;
            if (_codeSupported)
            {
                code = new string(CodeBox.Text.Where(char.IsDigit).ToArray());
                if (code.Length != 6) { ShowMessage("Escribí el código de 6 números que te llegó al mail.", true); CodeBox.Focus(); return; }
            }
            if (await RunAsync("Creando la cuenta y subiendo tus sesiones…", () => _sync.RegisterAsync(Server, Email, PassBox.Password, code)))
            {
                ResetCode();
                Done("Cuenta creada. Tus sesiones ya están sincronizadas.");
            }
            return;
        }

        if (await RunAsync("Iniciando sesión…", async () =>
            {
                var ok = await _sync.LoginAsync(Server, Email, PassBox.Password, AskFirstSync, AskStartOver);
                if (!ok) throw new OperationCanceledException();
            }))
            Done("Sesión iniciada. Tus sesiones están sincronizadas.");
    }

    // ------------------------------------------------------- código del mail

    /// <summary>Servidor y mail a los que se mandó el código (null = todavía no se pidió).</summary>
    private (string server, string email)? _codeFor;
    private bool _codeSupported = true;

    private async Task SendCodeAsync()
    {
        var server = Server;
        var email = Email;
        bool supported = true;
        if (!await RunAsync($"Mandando un código a {email}…", async () => supported = await SyncService.RequestRegisterCodeAsync(server, email)))
            return;
        _codeFor = (server, email);
        _codeSupported = supported;
        if (!supported)
        {
            // servidor sin confirmación por mail: se crea la cuenta como antes
            ShowMessage("Este servidor todavía no confirma el mail: tocá «Crear cuenta» para crearla igual.");
            SubmitButton.Content = "Crear cuenta";
            return;
        }
        CodeRow.Visibility = Visibility.Visible;
        CodeBox.Clear();
        CodeHint.Text = $"Te lo mandamos a {email}. Vence en 15 minutos; si no llega, revisá el correo no deseado. " +
                        "Si el mail ya tenía cuenta, en vez del código te llega un aviso: iniciá sesión.";
        SubmitButton.Content = "Confirmar y crear cuenta";
        ShowMessage(null);
        CodeBox.Focus();
    }

    private async void ResendCode_Click(object sender, RoutedEventArgs e)
    {
        if (!Email.Contains('@')) { ShowMessage("Escribí tu mail.", true); EmailBox.Focus(); return; }
        if (!CheckServer()) return;
        await SendCodeAsync();
    }

    private void ResetCode()
    {
        _codeFor = null;
        _codeSupported = true;
        CodeRow.Visibility = Visibility.Collapsed;
        CodeBox.Clear();
        if (ModeRegister.IsChecked == true) SubmitButton.Content = "Crear cuenta";
    }

    private bool? AskFirstSync(int remoteCount)
    {
        var r = MessageBox.Show(this,
            $"La cuenta ya tiene datos ({remoteCount} elementos) y esta PC también tiene sesiones.\n\n" +
            "Sí = combinar: quedan las de las dos.\n" +
            "No = usar sólo las de la cuenta (las de esta PC se guardan en una copia de respaldo).",
            "Primera sincronización en esta PC", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
    }

    private bool AskStartOver() =>
        MessageBox.Show(this,
            "La contraseña se cambió desde el link del mail, y esta PC no tiene la llave para leer los datos guardados en la cuenta " +
            "(la tiene cualquier PC donde la cuenta estuviera abierta: iniciá sesión primero en esa).\n\n" +
            "¿Empezar de cero? Se borran los datos de la cuenta y se suben las sesiones de esta PC.",
            "Datos de la cuenta", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Done(string text)
    {
        PassBox.Clear();
        Pass2Box.Clear();
        ModeRegister.IsEnabled = true;
        Refresh();
        ShowMessage(text);
    }

    private async void Forgot_Click(object sender, RoutedEventArgs e)
    {
        if (!Email.Contains('@')) { ShowMessage("Escribí tu mail arriba y volvé a tocar \"Olvidé mi contraseña\".", true); EmailBox.Focus(); return; }
        if (!CheckServer()) return;
        if (await RunAsync("Enviando el mail…", () => SyncService.ForgotAsync(Server, Email)))
            ShowMessage($"Si {Email} tiene cuenta, te llegó un mail con un link para elegir una contraseña nueva (vence en 1 hora). " +
                        "Después iniciá sesión acá con la nueva.");
    }

    // ------------------------------------------------------------ con sesión

    private async void SyncNow_Click(object sender, RoutedEventArgs e) => await _sync.SyncNowAsync();

    private void Log_Click(object sender, RoutedEventArgs e) => SyncLogDialog.Show(this, _sync.Log);

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "¿Cerrar la sesión en esta PC?\n\nLas sesiones quedan como están en esta PC, pero dejan de sincronizarse.",
                "Cerrar sesión", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunAsync("Cerrando sesión…", _sync.LogoutAsync);
        Refresh();
    }

    private async void DeleteAccount_Click(object sender, RoutedEventArgs e)
    {
        var pass = PasswordDialog.Ask(this, "Eliminar la cuenta",
            "Se borran del servidor todas las sesiones sincronizadas (en tus PCs quedan las copias locales). Esto no se puede deshacer.\n\nContraseña de la cuenta:",
            out _, allowSave: false);
        if (pass == null) return;
        if (await RunAsync("Eliminando la cuenta…", () => _sync.DeleteAccountAsync(pass)))
        {
            Refresh();
            ShowMessage("La cuenta se eliminó.");
        }
    }

    private void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        AccountPanel.Visibility = Visibility.Collapsed;
        ChangePanel.Visibility = Visibility.Visible;
        ShowMessage(null);
        OldPassBox.Focus();
    }

    private void BackToAccount_Click(object sender, RoutedEventArgs e)
    {
        ChangePanel.Visibility = Visibility.Collapsed;
        OldPassBox.Clear(); NewPassBox.Clear(); NewPass2Box.Clear();
        ShowMessage(null);
        Refresh();
    }

    private async void DoChange_Click(object sender, RoutedEventArgs e)
    {
        if (NewPassBox.Password.Length < VaultCrypto.MinPasswordLength)
        { ShowMessage($"La contraseña nueva tiene que tener al menos {VaultCrypto.MinPasswordLength} caracteres.", true); return; }
        if (NewPassBox.Password != NewPass2Box.Password) { ShowMessage("Las contraseñas nuevas no coinciden.", true); return; }
        if (await RunAsync("Cambiando la contraseña…", () => _sync.ChangePasswordAsync(OldPassBox.Password, NewPassBox.Password)))
        {
            BackToAccount_Click(sender, e);
            ShowMessage("Contraseña cambiada.");
        }
    }
}
