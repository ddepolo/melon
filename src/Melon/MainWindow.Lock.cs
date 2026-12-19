using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Melon.Services;
using Microsoft.Win32;

namespace Melon;

/// <summary>
/// Bloqueo de Melon: tapa todo hasta verificar con Windows Hello o la clave maestra.
/// Se bloquea al abrir, al ocultarse en la bandeja, al bloquear Windows, después de un rato sin usar la PC
/// y a mano (Ctrl+L o el menú de la bandeja). Las conexiones siguen abiertas mientras tanto.
/// Las terminales (WebView2) y los escritorios remotos son ventanas nativas que WPF no puede tapar:
/// por eso se oculta el contenido y las ventanas aparte, no sólo se pone algo encima.
/// </summary>
public partial class MainWindow
{
    private bool _locked;
    private bool _helloTriedThisLock;
    private bool _verifying;
    private DispatcherTimer? _idleTimer;
    private readonly List<Window> _hiddenWhileLocked = new();
    private readonly List<Action> _afterUnlock = new();

    public bool IsLocked => _locked;

    private void InitLock()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        Closed += (_, _) => SystemEvents.SessionSwitch -= OnSessionSwitch;
        _idleTimer = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, (_, _) => CheckIdle(), Dispatcher);
        _idleTimer.Start();
        Activated += (_, _) => { if (_locked) _ = AutoHelloAsync(); };
        if (AppLock.Enabled) Lock(); // al abrir Melon
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) Dispatcher.BeginInvoke(Lock);
    }

    private void CheckIdle()
    {
        var minutes = AppSettings.Current.LockIdleMinutes;
        if (_locked || minutes <= 0 || !AppLock.Enabled) return;
        if (IdleTime() >= TimeSpan.FromMinutes(minutes)) Lock();
    }

    /// <summary>Hace <paramref name="action"/> ahora, o al desbloquear si Melon está bloqueado.</summary>
    private void RunUnlocked(Action action)
    {
        if (_locked) { _afterUnlock.Add(action); ShowFromTray(); }
        else action();
    }

    public void Lock()
    {
        if (_locked || !AppLock.Enabled) return;
        _locked = true;
        _helloTriedThisLock = false;
        MainContent.Visibility = Visibility.Hidden;
        foreach (Window w in Application.Current.Windows)
        {
            // ventanas aparte (terminales, túneles); los cuadros de diálogo modales quedan como están
            if (w == this || !w.IsVisible) continue;
            if (w is TerminalWindow || w is Dialogs.TunnelsWindow)
            {
                w.Hide();
                _hiddenWhileLocked.Add(w);
            }
        }
        var s = AppSettings.Current;
        bool hello = s.LockUseHello;
        bool pass = !string.IsNullOrEmpty(s.LockPasswordHash);
        HelloButton.Visibility = hello ? Visibility.Visible : Visibility.Collapsed;
        LockPassPanel.Visibility = pass ? Visibility.Visible : Visibility.Collapsed;
        LockPassLabel.Text = "Clave maestra";
        LockForgotButton.Visibility = pass ? Visibility.Visible : Visibility.Collapsed;
        LockForgotButton.Content = "¿Te olvidaste la clave maestra?";
        _forgotMode = false;
        LockError.Visibility = Visibility.Collapsed;
        LockPassBox.Clear();
        LockSubtitle.Text = "Las conexiones siguen abiertas.";
        LockOverlay.Visibility = Visibility.Visible;
        if (IsActive) _ = AutoHelloAsync();
        else if (pass) LockPassBox.Focus();
    }

    private void Unlock()
    {
        _locked = false;
        LockOverlay.Visibility = Visibility.Collapsed;
        MainContent.Visibility = Visibility.Visible;
        LockPassBox.Clear();
        foreach (var w in _hiddenWhileLocked) { try { w.Show(); } catch (InvalidOperationException) { } }
        _hiddenWhileLocked.Clear();
        var pending = _afterUnlock.ToList();
        _afterUnlock.Clear();
        foreach (var a in pending) a();
        if (TabStrip.SelectedItem is Terminal.SessionTab t) Dispatcher.BeginInvoke(t.Focus, DispatcherPriority.Input);
    }

    /// <summary>Al mostrarse bloqueado, pide Windows Hello una vez sin que haya que tocar el botón.</summary>
    private async Task AutoHelloAsync()
    {
        if (!_locked || _helloTriedThisLock || !AppSettings.Current.LockUseHello || !IsVisible) return;
        _helloTriedThisLock = true;
        await Dispatcher.Yield(DispatcherPriority.Background); // que se vea la pantalla de bloqueo primero
        await TryHelloAsync();
    }

    private async Task TryHelloAsync()
    {
        if (_verifying || !_locked) return;
        _verifying = true;
        try
        {
            if (!await AppLock.HelloAvailableAsync())
            {
                ShowLockError(string.IsNullOrEmpty(AppSettings.Current.LockPasswordHash)
                    ? "Windows Hello no está disponible ahora. Configuralo en Windows (Configuración → Cuentas → Opciones de inicio de sesión)."
                    : "Windows Hello no está disponible ahora: usá la clave maestra.");
                return;
            }
            var hwnd = new WindowInteropHelper(this).Handle;
            if (await AppLock.VerifyHelloAsync(hwnd, "Desbloquear Melon")) Unlock();
        }
        finally { _verifying = false; }
    }

    private async void HelloUnlock_Click(object sender, RoutedEventArgs e) => await TryHelloAsync();

    private void LockPassBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { PassUnlock_Click(sender, e); e.Handled = true; }
    }

    private bool _forgotMode;

    private async void PassUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (_verifying || LockPassBox.Password.Length == 0) return;
        if (!_forgotMode)
        {
            if (AppLock.VerifyPassword(LockPassBox.Password, AppSettings.Current.LockPasswordHash)) { Unlock(); return; }
            LockPassBox.Clear();
            ShowLockError("La clave maestra no es correcta.");
            return;
        }
        // respaldo: la contraseña de la cuenta de Melon (se comprueba con el servidor)
        _verifying = true;
        LockSubtitle.Text = "Comprobando con el servidor…";
        try
        {
            if (await _sync.VerifyAccountPasswordAsync(LockPassBox.Password))
            {
                Unlock();
                StatusText.Text = "Desbloqueado con la contraseña de la cuenta. Podés definir otra clave maestra en Opciones → General.";
                return;
            }
            ShowLockError("La contraseña de la cuenta no es correcta.");
        }
        catch (Exception ex) { ShowLockError("No se pudo comprobar con el servidor: " + ex.Message); }
        finally
        {
            _verifying = false;
            LockSubtitle.Text = "Las conexiones siguen abiertas.";
            LockPassBox.Clear();
        }
    }

    private void LockForgot_Click(object sender, RoutedEventArgs e)
    {
        LockError.Visibility = Visibility.Collapsed;
        if (_sync.IsLoggedIn)
        {
            _forgotMode = !_forgotMode;
            LockPassLabel.Text = _forgotMode ? $"Contraseña de tu cuenta de Melon ({_sync.Email})" : "Clave maestra";
            LockForgotButton.Content = _forgotMode ? "Usar la clave maestra" : "¿Te olvidaste la clave maestra?";
            LockPassBox.Clear();
            LockPassBox.Focus();
            return;
        }
        ShowLockError(AppSettings.Current.LockUseHello
            ? "Desbloqueá con Windows Hello y cambiá la clave en Opciones → General."
            : "Sin Windows Hello ni cuenta de Melon, se quita el bloqueo cerrando Melon y borrando las líneas «Lock…» de " +
              System.IO.Path.Combine(AppPaths.DataDir, "settings.json") + ".");
    }

    private void ShowLockError(string text)
    {
        LockError.Text = text;
        LockError.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------ inactividad

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>Tiempo sin tocar el teclado ni el mouse en toda la PC.</summary>
    private static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }
}
