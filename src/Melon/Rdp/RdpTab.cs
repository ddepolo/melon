using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using System.Windows.Threading;
using Melon.Dialogs;
using Melon.Models;
using Melon.Services;
using Melon.Ssh;
using Melon.Terminal;

namespace Melon.Rdp;

/// <summary>
/// Pestaña de Escritorio remoto: el control RDP de Windows embebido, con un panel de estado
/// (conectando / desconectado) que lo reemplaza mientras no hay escritorio para mostrar.
/// </summary>
public sealed class RdpTab : SessionTab
{
    private readonly Dispatcher _dispatcher;
    private readonly Grid _root = new();
    private readonly WindowsFormsHost _host = new();
    private RdpControl? _rdp;
    private readonly FrameworkElement _statusPanel;
    private readonly TextBlock _statusTitle = new();
    private readonly TextBlock _statusDetail = new();
    private readonly Button _connectButton = new();
    private readonly DispatcherTimer _resizeTimer;

    private JumpChain? _jump;
    private string? _sessionUser;
    private string? _sessionPassword;
    private string? _effectiveUser;
    private bool _connecting;
    private bool _disposed;
    private bool _userDisconnect;
    private bool _loggedIn;
    private bool _fullScreen;
    private bool _started;
    private int _authFailures;

    private RdpOptions Options => Node.Rdp ??= new RdpOptions();

    public RdpTab(SessionNode node, string title) : base(node, title)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _root.Background = (Brush)Application.Current.Resources["Bg"];
        _statusPanel = BuildStatusPanel();
        _root.Children.Add(_host);
        _root.Children.Add(_statusPanel);
        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); UpdateDisplay(); };
        _root.SizeChanged += (_, _) => { if (_loggedIn && !_fullScreen) { _resizeTimer.Stop(); _resizeTimer.Start(); } };
        // Panel activo al dividir: foco en el escritorio (el control avisa al entrar) o clic en el panel de estado.
        _root.IsKeyboardFocusWithinChanged += (_, e) => { if ((bool)e.NewValue) RaiseActivated(); };
        _root.PreviewMouseDown += (_, _) => RaiseActivated();

        // La primera conexión espera a que la pestaña esté en una ventana (el control necesita su ventana).
        _root.Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            _dispatcher.BeginInvoke(() => _ = ConnectAsync(), DispatcherPriority.ApplicationIdle);
        };
        ShowStatus($"Conectando a {Node.Endpoint}…", null, showButton: false);
    }

    public override FrameworkElement Root => _root;
    public override string? EffectiveUser => _effectiveUser ?? (string.IsNullOrWhiteSpace(Node.Username) ? _sessionUser : Node.Username.Trim());
    public override string? SessionPassword => _sessionPassword;

    public override string StateText => State switch
    {
        TabState.Connected => $"Escritorio remoto de {Node.Endpoint}" + (_jump != null ? $" (por {string.Join(" → ", _jump.Hops)})" : ""),
        TabState.Connecting => $"Conectando a {Node.Endpoint}…",
        _ => "Desconectado",
    };

    /// <summary>Texto del panel de estado (conectando / por qué se desconectó).</summary>
    public string StatusMessage => string.IsNullOrEmpty(_statusDetail.Text) ? _statusTitle.Text : $"{_statusTitle.Text} {_statusDetail.Text}";

    /// <summary>El control RDP de la conexión actual (o la última).</summary>
    public RdpControl? Control => _rdp;

    /// <summary>¿Hay un escritorio a la vista (para Pantalla completa, etc.)?</summary>
    public bool IsLive => State == TabState.Connected && _rdp != null;

    public override void Focus()
    {
        if (IsLive) { _host.Focus(); _rdp!.Focus(); }
        else if (_connectButton.IsVisible) _connectButton.Focus();
    }

    // ------------------------------------------------------------ panel de estado

    private FrameworkElement BuildStatusPanel()
    {
        var dim = (Brush)Application.Current.Resources["FgDim"];
        var icon = new TextBlock
        {
            Text = "", FontFamily = (FontFamily)Application.Current.Resources["Icons"], FontSize = 44,
            Foreground = (Brush)Application.Current.Resources["Accent"], HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusTitle.FontSize = 15;
        _statusTitle.Foreground = (Brush)Application.Current.Resources["Fg"];
        _statusTitle.HorizontalAlignment = HorizontalAlignment.Center;
        _statusTitle.TextAlignment = TextAlignment.Center;
        _statusTitle.TextWrapping = TextWrapping.Wrap;
        _statusTitle.Margin = new Thickness(0, 12, 0, 6);
        _statusDetail.Foreground = dim;
        _statusDetail.TextWrapping = TextWrapping.Wrap;
        _statusDetail.TextAlignment = TextAlignment.Center;
        _statusDetail.MaxWidth = 520;
        _statusDetail.HorizontalAlignment = HorizontalAlignment.Center;
        _connectButton.Content = "Conectar";
        _connectButton.Style = (Style)Application.Current.Resources["PrimaryButton"];
        _connectButton.HorizontalAlignment = HorizontalAlignment.Center;
        _connectButton.Margin = new Thickness(0, 16, 0, 0);
        _connectButton.Click += (_, _) => _ = ConnectAsync();
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };
        panel.Children.Add(icon);
        panel.Children.Add(_statusTitle);
        panel.Children.Add(_statusDetail);
        panel.Children.Add(_connectButton);
        return panel;
    }

    private void ShowStatus(string title, string? detail, bool showButton)
    {
        _statusTitle.Text = title;
        _statusDetail.Text = detail ?? "";
        _statusDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        _connectButton.Visibility = showButton ? Visibility.Visible : Visibility.Collapsed;
        _statusPanel.Visibility = Visibility.Visible;
        // El control es una ventana Win32: no se puede dibujar WPF encima, así que se oculta.
        _host.Visibility = Visibility.Hidden;
    }

    private void ShowDesktop()
    {
        _statusPanel.Visibility = Visibility.Collapsed;
        _host.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------- conexión

    public override async Task ConnectAsync()
    {
        if (_disposed || _connecting || State == TabState.Connected) return;
        _connecting = true;
        try { await ConnectCoreAsync(forcePrompt: false); }
        finally { _connecting = false; }
    }

    private async Task ConnectCoreAsync(bool forcePrompt)
    {
        State = TabState.Connecting;
        _loggedIn = false;
        _userDisconnect = false;
        ShowStatus($"Conectando a {Node.Endpoint}…", null, showButton: false);

        // usuario (DOMINIO\usuario, usuario@dominio o usuario)
        var user = !string.IsNullOrWhiteSpace(Node.Username) ? Node.Username.Trim() : _sessionUser;
        if (string.IsNullOrWhiteSpace(user))
        {
            user = InputDialog.Ask(OwnerWindow() ?? Application.Current.MainWindow!, "Escritorio remoto",
                $"Usuario para {Node.Host} (usuario o DOMINIO\\usuario):")?.Trim();
            if (string.IsNullOrEmpty(user)) { SetDisconnected("Cancelado."); return; }
            _sessionUser = user;
        }

        // contraseña: la de esta pestaña, la guardada o se pide
        var password = forcePrompt ? null : _sessionPassword ?? Secret.Unprotect(Node.ProtectedPassword);
        if (password == null)
        {
            password = PasswordDialog.Ask(OwnerWindow(), "Contraseña", $"Contraseña de {user} en {Node.Host}", out var save,
                allowSave: IsSaved());
            if (password == null) { SetDisconnected("Cancelado."); return; }
            if (save) { Node.ProtectedPassword = Secret.Protect(password); RaiseSessionChanged(); }
        }
        _sessionPassword = password;
        if (_disposed) return;

        // salto por bastión SSH: el escritorio va por un reenvío local
        string host = Node.Host;
        int port = Node.Port;
        _jump?.Dispose();
        _jump = null;
        if (Node.JumpId != null)
        {
            try
            {
                _jump = await JumpChain.OpenAsync(Node, DialogCredentials.Create(_dispatcher, OwnerWindow), _dispatcher,
                    OwnerWindow, s => _dispatcher.BeginInvoke(() => { if (State == TabState.Connecting) ShowStatus(s, null, false); }));
            }
            catch (Exception ex)
            {
                SetDisconnected(ex is OperationCanceledException ? "Cancelado." : "No se pudo saltar: " + ex.Message);
                return;
            }
            if (_disposed) { _jump.Dispose(); _jump = null; return; }
            host = _jump.Host;
            port = _jump.Port;
            ShowStatus($"Conectando a {Node.Endpoint} por {string.Join(" → ", _jump.Hops)}…", null, false);
        }

        try
        {
            var rdp = NewControl();
            Configure(rdp, host, port, user, password);
            _effectiveUser = user;
            rdp.Ocx!.Connect();
        }
        catch (Exception ex)
        {
            SetDisconnected("No se pudo iniciar el Escritorio remoto de Windows: " + ex.Message);
        }
    }

    /// <summary>Un control nuevo por conexión: algunas opciones sólo se pueden poner antes de conectar.</summary>
    private RdpControl NewControl()
    {
        DisposeControl();
        var rdp = new RdpControl();
        rdp.ConnectedEvt += () => OnConnected(rdp);
        rdp.LoginComplete += () => OnLoginComplete(rdp);
        rdp.Disconnected += reason => OnDisconnected(rdp, reason);
        rdp.FatalError += code => { if (rdp == _rdp) SetDisconnected($"Error del control de Escritorio remoto (código {code})."); };
        rdp.LeaveFullScreen += () => { if (rdp != _rdp) return; _fullScreen = false; _resizeTimer.Stop(); _resizeTimer.Start(); };
        rdp.Enter += (_, _) => { if (rdp == _rdp) RaiseActivated(); };
        _rdp = rdp;
        // Para crear el ActiveX el host tiene que tener su ventana: se muestra un instante (sin contenido todavía).
        var was = _host.Visibility;
        _host.Visibility = Visibility.Visible;
        _host.Child = rdp;
        rdp.CreateControl();
        _host.Visibility = was;
        if (rdp.Ocx == null)
            throw new InvalidOperationException("el control no está disponible en este Windows (mstscax.dll).");
        return rdp;
    }

    private void Configure(RdpControl rdp, string host, int port, string user, string password)
    {
        var o = Options;
        var ocx = rdp.Ocx!;
        ocx.Server = host;
        var slash = user.IndexOf('\\');
        if (slash > 0) { ocx.Domain = user[..slash]; ocx.UserName = user[(slash + 1)..]; }
        else ocx.UserName = user;
        rdp.SetPassword(password);

        var (w, h) = o.Display switch
        {
            RdpDisplay.Fixed => (Math.Clamp(o.Width, 200, 8192), Math.Clamp(o.Height, 200, 8192)),
            RdpDisplay.FullScreen => ScreenSize(),
            _ => TabSize(),
        };
        ocx.DesktopWidth = w;
        ocx.DesktopHeight = h;
        ocx.ColorDepth = 32;
        Try(() => ocx.FullScreenTitle = $"{Node.Name} — Melon");

        var a = ocx.AdvancedSettings9;
        a.RDPPort = port;
        Try(() => a.EnableCredSspSupport = true);
        Try(() => a.AuthenticationLevel = 2u);          // avisar si no se puede verificar la identidad del servidor
        Try(() => a.RedirectClipboard = o.Clipboard);
        Try(() => a.RedirectDrives = o.Drives);
        Try(() => a.RedirectPrinters = o.Printers);
        Try(() => a.SmartSizing = true);                // si el servidor no acepta cambiar la resolución, se escala
        Try(() => a.EnableAutoReconnect = true);
        Try(() => a.MaxReconnectAttempts = 20);
        Try(() => a.ConnectToAdministerServer = o.Admin);
        Try(() => a.ContainerHandledFullScreen = 0);
        Try(() => a.allowBackgroundInput = 1);
        Try(() => a.GrabFocusOnConnect = true);
        Try(() => ocx.SecuredSettings2.AudioRedirectionMode = (int)o.Audio);
    }

    private static void Try(Action a) { try { a(); } catch { /* opción no disponible en esta versión del control */ } }

    private void OnConnected(RdpControl rdp)
    {
        if (rdp != _rdp || _disposed) return;
        _authFailures = 0;
        State = TabState.Connected;
        ShowDesktop();
        if (Options.Display == RdpDisplay.FullScreen) EnterFullScreen();
        Focus();
    }

    private void OnLoginComplete(RdpControl rdp)
    {
        if (rdp != _rdp || _disposed) return;
        _loggedIn = true;
        RaiseConnected(_effectiveUser ?? "");
        UpdateDisplay();
    }

    // Códigos de desconexión: 1 = local, 2 = el usuario cerró sesión, 3 = el servidor cortó;
    // 2055 / 2567 = usuario o contraseña incorrectos (con NLA).
    private void OnDisconnected(RdpControl rdp, int reason)
    {
        if (rdp != _rdp || _disposed) return;
        var described = rdp.DescribeDisconnect(reason);
        var wasConnected = State == TabState.Connected;
        _jump?.Dispose();
        _jump = null;

        if (!_userDisconnect && reason is 2055 or 2567 && _authFailures < 2)
        {
            _authFailures++;
            _sessionPassword = null;
            _ = ReconnectAfterAuthFailureAsync(described);
            return;
        }
        _authFailures = 0;
        var text = _userDisconnect || reason == 1 ? "Desconectado."
            : reason == 2 ? "Se cerró la sesión en el equipo remoto."
            : reason == 3 ? "El equipo remoto cerró la conexión (por ejemplo, otro usuario entró con la misma cuenta)."
            : described ?? $"Se cortó la conexión (código {reason}).";
        SetDisconnected(wasConnected || _userDisconnect ? text : "No se pudo conectar.", wasConnected ? null : text);
    }

    private async Task ReconnectAfterAuthFailureAsync(string? described)
    {
        ShowStatus("Usuario o contraseña incorrectos.", described, showButton: false);
        if (_connecting) return;
        _connecting = true;
        try { await ConnectCoreAsync(forcePrompt: true); }
        finally { _connecting = false; }
    }

    private void SetDisconnected(string title, string? detail = null)
    {
        _loggedIn = false;
        _fullScreen = false;
        _resizeTimer.Stop();
        State = TabState.Disconnected;
        _jump?.Dispose();
        _jump = null;
        ShowStatus(title, detail, showButton: true);
        if (_root.IsVisible) _dispatcher.BeginInvoke(Focus, DispatcherPriority.Input);
    }

    public override void Disconnect()
    {
        if (_rdp?.Ocx is not { } ocx || State == TabState.Disconnected) return;
        _userDisconnect = true;
        try
        {
            if ((int)ocx.Connected != 0) { ocx.Disconnect(); return; } // OnDisconnected llega después
        }
        catch { }
        SetDisconnected("Desconectado.");
    }

    // ------------------------------------------------------------ pantalla

    /// <summary>Tamaño de la pestaña en píxeles reales (con el escalado de Windows).</summary>
    private (int w, int h) TabSize()
    {
        var dpi = VisualTreeHelper.GetDpi(_root);
        double w = _root.ActualWidth * dpi.DpiScaleX, h = _root.ActualHeight * dpi.DpiScaleY;
        if (w < 200 || h < 200) return (1280, 800);
        return (Math.Clamp((int)w & ~1, 200, 8192), Math.Clamp((int)h & ~1, 200, 8192));
    }

    private (int w, int h) ScreenSize()
    {
        var hwnd = _rdp?.IsHandleCreated == true ? _rdp.Handle : IntPtr.Zero;
        var b = hwnd != IntPtr.Zero ? System.Windows.Forms.Screen.FromHandle(hwnd).Bounds : System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        return (Math.Clamp(b.Width & ~1, 200, 8192), Math.Clamp(b.Height, 200, 8192));
    }

    private int ScalePercent => (int)Math.Round(VisualTreeHelper.GetDpi(_root).DpiScaleX * 100);

    /// <summary>Ajusta la resolución remota al tamaño de la pestaña (o de la pantalla) sin reconectar.</summary>
    private void UpdateDisplay()
    {
        if (!_loggedIn || _rdp?.Ocx is not { } ocx) return;
        (int w, int h) size;
        if (_fullScreen) size = ScreenSize();
        else if (Options.Display == RdpDisplay.Fit) size = TabSize();
        else if (Options.Display == RdpDisplay.FullScreen) size = ScreenSize();
        else return; // tamaño fijo: se escala
        var scale = Math.Clamp(ScalePercent, 100, 500);
        uint device = scale < 125 ? 100u : scale < 175 ? 140u : 180u;
        try
        {
            ocx.UpdateSessionDisplaySettings((uint)size.w, (uint)size.h, (uint)size.w, (uint)size.h, 0u, (uint)scale, device);
        }
        catch { /* servidores viejos (antes de 2012 R2): queda escalado */ }
    }

    public bool CanFullScreen => IsLive;

    /// <summary>Pasa el escritorio a pantalla completa (se sale con la barra de conexión de arriba).</summary>
    public void EnterFullScreen()
    {
        if (_rdp?.Ocx is not { } ocx) return;
        try
        {
            _fullScreen = true;
            ocx.FullScreen = true;
            if (_loggedIn) UpdateDisplay();
        }
        catch { _fullScreen = false; }
    }

    // ---------------------------------------------------------------- cierre

    private void DisposeControl()
    {
        var old = _rdp;
        _rdp = null;
        if (old == null) return;
        try { if (old.Ocx is { } ocx && (int)ocx.Connected != 0) ocx.Disconnect(); } catch { }
        _host.Child = null;
        try { old.Dispose(); } catch { }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _resizeTimer.Stop();
        DisposeControl();
        _jump?.Dispose();
        _jump = null;
        _host.Dispose();
    }
}
