using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Melon.Dialogs;
using Melon.Models;
using Melon.Services;
using Melon.Ssh;
using Melon.Terminal;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Melon.Vnc;

/// <summary>
/// Pestaña VNC: noVNC dentro de un WebView2, conectado al servidor por un puente local
/// (<see cref="VncBridge"/>), directo o a través de un bastión SSH.
/// Arriba, una barra chica con Ctrl+Alt+Supr, otras teclas, la escala y "sólo ver".
/// </summary>
public sealed class VncTab : SessionTab
{
    private const string HostName = "melon.example";
    private const string PageUrl = $"https://{HostName}/vnc.html";

    private readonly Dispatcher _dispatcher;
    private readonly Grid _root = new();
    private readonly Grid _content = new();
    private readonly FrameworkElement _statusPanel;
    private readonly TextBlock _statusTitle = new();
    private readonly TextBlock _statusDetail = new();
    private readonly Button _connectButton = new();
    private readonly ComboBox _scaleCombo = new();
    private readonly ToggleButton _viewOnly = new();
    private readonly TextBlock _desktopName = new();
    private WebView2? _web;
    private bool _pageReady;
    private object? _pendingConnect;

    private VncBridge? _bridge;
    private string? _bridgeError;
    private JumpChain? _jump;
    private string? _sessionUser;
    private string? _sessionPassword;
    private bool _connecting, _disposed, _userDisconnect, _authFailed, _forcePrompt, _everConnected;
    private int _authFailures;
    private string? _securityReason;
    private string? _lastClipboard;

    private VncOptions Options => Node.Vnc ??= new VncOptions();

    public VncTab(SessionNode node, string title) : base(node, title)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _root.Background = (Brush)Application.Current.Resources["Bg"];
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var bar = BuildToolbar();
        _root.Children.Add(bar);
        Grid.SetRow(_content, 1);
        _root.Children.Add(_content);
        _statusPanel = BuildStatusPanel();
        _content.Children.Add(_statusPanel);
        NewWeb();

        _root.IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if (!(bool)e.NewValue) return;
            RaiseActivated();
            SendLocalClipboard();
        };
        _root.PreviewMouseDown += (_, _) => RaiseActivated();
        ShowStatus($"Conectando a {Node.Endpoint}…", null, showButton: false);
        // La primera conexión, cuando la pestaña ya está en una ventana (dueña de los diálogos).
        _root.Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            _dispatcher.BeginInvoke(() => _ = ConnectAsync(), DispatcherPriority.ApplicationIdle);
        };
    }

    private bool _started;

    public override FrameworkElement Root => _root;
    public override string? EffectiveUser => string.IsNullOrWhiteSpace(Node.Username) ? _sessionUser : Node.Username.Trim();
    public override string? SessionPassword => _sessionPassword;

    public override string StateText => State switch
    {
        TabState.Connected => $"VNC: {Node.Endpoint}" + (_jump != null ? $" (por {string.Join(" → ", _jump.Hops)})" : "")
                              + (Options.ViewOnly ? " · sólo ver" : ""),
        TabState.Connecting => $"Conectando por VNC a {Node.Endpoint}…",
        _ => "Desconectado",
    };

    /// <summary>Texto del panel de estado (para pruebas y accesibilidad).</summary>
    public string StatusMessage => string.IsNullOrEmpty(_statusDetail.Text) ? _statusTitle.Text : $"{_statusTitle.Text} {_statusDetail.Text}";

    /// <summary>Puente de la conexión actual (pruebas).</summary>
    public VncBridge? Bridge => _bridge;

    /// <summary>Manda Ctrl+Alt+Supr al equipo remoto.</summary>
    public void SendCtrlAltDel() => Post(new { t = "cad" });

    public override void Focus()
    {
        if (State == TabState.Connected && _web != null) { _web.Focus(); Post(new { t = "focus" }); }
        else if (_connectButton.IsVisible) _connectButton.Focus();
    }

    // ------------------------------------------------------------ armado

    private FrameworkElement BuildToolbar()
    {
        var bar = new DockPanel
        {
            Background = (Brush)Application.Current.Resources["Panel"],
            LastChildFill = true,
        };
        var font = new FontFamily("Segoe UI");
        Button Btn(string text, string tip, Action click)
        {
            var b = new Button
            {
                Content = text, ToolTip = tip, FontFamily = font, FontSize = 12, Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(2, 3, 0, 3),
                Style = (Style)Application.Current.Resources["IconButton"],
            };
            b.FontFamily = font;
            b.Click += (_, _) => click();
            return b;
        }

        var cad = Btn("Ctrl+Alt+Supr", "Manda Ctrl+Alt+Supr al equipo remoto", () => SendCtrlAltDel());
        var keys = Btn("Teclas ▾", "Otras combinaciones que Windows no deja pasar", () => { });
        var menu = new ContextMenu();
        void Key(string header, string code)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => Post(new { t = "key", d = code });
            menu.Items.Add(item);
        }
        Key("Tecla Windows", "win");
        Key("Alt+Tab", "alttab");
        Key("Ctrl+Esc", "ctrlesc");
        Key("Alt+F4", "altf4");
        keys.ContextMenu = menu;
        keys.Click += (_, _) => { menu.PlacementTarget = keys; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true; };

        _scaleCombo.Items.Add(new ComboBoxItem { Content = "Ajustar a la pestaña", Tag = VncScale.Fit });
        _scaleCombo.Items.Add(new ComboBoxItem { Content = "Tamaño real", Tag = VncScale.Real });
        _scaleCombo.Items.Add(new ComboBoxItem { Content = "Cambiar la resolución remota", Tag = VncScale.Remote });
        _scaleCombo.SelectedIndex = (int)Options.Scale;
        _scaleCombo.Width = 200;
        _scaleCombo.Margin = new Thickness(8, 3, 0, 3);
        _scaleCombo.FontSize = 12;
        _scaleCombo.ToolTip = "Cómo se muestra la pantalla remota";
        System.Windows.Automation.AutomationProperties.SetName(_scaleCombo, "Escala");
        _scaleCombo.SelectionChanged += (_, _) =>
        {
            if (_scaleCombo.SelectedItem is not ComboBoxItem { Tag: VncScale s } || s == Options.Scale) return;
            Options.Scale = s;
            RaiseSessionChanged();
            Post(new { t = "scale", v = ScaleName(s) });
        };

        _viewOnly.Content = "Sólo ver";
        _viewOnly.FontFamily = font;
        _viewOnly.FontSize = 12;
        _viewOnly.Style = (Style)Application.Current.Resources["IconToggle"];
        _viewOnly.Margin = new Thickness(8, 3, 0, 3);
        _viewOnly.ToolTip = "No mandar teclado ni mouse";
        _viewOnly.IsChecked = Options.ViewOnly;
        _viewOnly.Click += (_, _) =>
        {
            Options.ViewOnly = _viewOnly.IsChecked == true;
            RaiseSessionChanged();
            Post(new { t = "viewOnly", v = Options.ViewOnly });
            OnPropertyChanged(nameof(StateText));
        };

        _desktopName.Foreground = (Brush)Application.Current.Resources["FgDim"];
        _desktopName.VerticalAlignment = VerticalAlignment.Center;
        _desktopName.TextTrimming = TextTrimming.CharacterEllipsis;
        _desktopName.Margin = new Thickness(12, 0, 8, 0);
        _desktopName.HorizontalAlignment = HorizontalAlignment.Right;

        foreach (var e in new FrameworkElement[] { cad, keys, _scaleCombo, _viewOnly })
        {
            DockPanel.SetDock(e, Dock.Left);
            bar.Children.Add(e);
        }
        bar.Children.Add(_desktopName);
        return bar;
    }

    private FrameworkElement BuildStatusPanel()
    {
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
        _statusDetail.Foreground = (Brush)Application.Current.Resources["FgDim"];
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
        // El WebView2 es una ventana aparte: no se puede dibujar WPF encima, así que se oculta.
        if (_web != null) _web.Visibility = Visibility.Hidden;
    }

    private void ShowDesktop()
    {
        _statusPanel.Visibility = Visibility.Collapsed;
        if (_web != null) _web.Visibility = Visibility.Visible;
    }

    private static string ScaleName(VncScale s) => s switch { VncScale.Real => "real", VncScale.Remote => "remote", _ => "fit" };

    // ------------------------------------------------------------ WebView2

    private void NewWeb()
    {
        var web = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x1E, 0x1E, 0x1E),
            Visibility = _statusPanel.Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible,
        };
        _web = web;
        _pageReady = false;
        _content.Children.Insert(0, web);
        web.Loaded += async (_, _) =>
        {
            if (web.CoreWebView2 != null || _disposed) return;
            try
            {
                var env = await TerminalView.GetEnvironmentAsync();
                await web.EnsureCoreWebView2Async(env);
                if (_disposed || web != _web) return;
                var core = web.CoreWebView2!;
                web.AllowExternalDrop = false;
                var s = core.Settings;
                s.AreDefaultContextMenusEnabled = false;
                s.AreBrowserAcceleratorKeysEnabled = false; // Ctrl+W, F5, etc. van al equipo remoto
                s.IsZoomControlEnabled = false;
                s.IsStatusBarEnabled = false;
                s.IsPasswordAutosaveEnabled = false;
                s.IsGeneralAutofillEnabled = false;
#if DEBUG
                s.AreDevToolsEnabled = true;
#else
                s.AreDevToolsEnabled = false;
#endif
                core.SetVirtualHostNameToFolderMapping(HostName, AppPaths.WebRoot, CoreWebView2HostResourceAccessKind.DenyCors);
                core.WebMessageReceived += (_, e) => { if (web == _web) OnWebMessage(e.WebMessageAsJson); };
                core.NewWindowRequested += (_, a) => a.Handled = true;
                core.NavigationStarting += (_, a) =>
                {
                    if (!a.Uri.StartsWith(PageUrl, StringComparison.OrdinalIgnoreCase)) a.Cancel = true;
                };
                core.Navigate(PageUrl);
            }
            catch (Exception ex)
            {
                SetDisconnected("No se pudo iniciar WebView2.", ex.Message);
            }
        };
    }

    private void Post(object message)
    {
        if (_disposed || _web?.CoreWebView2 == null || !_pageReady) return;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void OnWebMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var m = doc.RootElement;
        switch (m.GetProperty("t").GetString())
        {
            case "ready":
                _pageReady = true;
                if (_pendingConnect != null) { var p = _pendingConnect; _pendingConnect = null; Post(p); }
                break;
            case "connected":
                OnConnected();
                break;
            case "name":
                _desktopName.Text = m.GetProperty("d").GetString() ?? "";
                break;
            case "credentials":
                var types = m.GetProperty("types").EnumerateArray().Select(x => x.GetString()).ToList();
                _dispatcher.BeginInvoke(() => AskCredentials(types.Contains("username")));
                break;
            case "securityfailure":
                _authFailed = true;
                _securityReason = m.TryGetProperty("reason", out var r) ? r.GetString() : null;
                break;
            case "disconnected":
                OnDisconnected(m.GetProperty("clean").GetBoolean(),
                    m.TryGetProperty("error", out var err) ? DescribeViewerError(err.GetString()) : null);
                break;
            case "verify":
                var keyType = "vnc-" + (m.GetProperty("type").GetString() ?? "RSA").ToLowerInvariant();
                var key = Convert.FromBase64String(m.GetProperty("key").GetString() ?? "");
                var fp = "SHA256:" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(key)).TrimEnd('=');
                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || State != TabState.Connecting) return;
                    if (HostKeys.VerifyFingerprint(Node.Host, Node.Port, keyType, fp, _dispatcher, OwnerWindow)) Post(new { t = "approve" });
                    else { _userDisconnect = true; Post(new { t = "disconnect" }); SetDisconnected("No se confió en el servidor.", fp); }
                });
                break;
            case "clipboard":
                if (Options.Clipboard && m.GetProperty("d").GetString() is { Length: > 0 } text)
                {
                    _lastClipboard = text;
                    SetClipboard(text);
                }
                break;
            case "focused":
                RaiseActivated();
                break;
        }
    }

    // ------------------------------------------------------------- conexión

    public override async Task ConnectAsync()
    {
        if (_disposed || _connecting || State == TabState.Connected) return;
        _connecting = true;
        try { await ConnectCoreAsync(); }
        finally { _connecting = false; }
    }

    private async Task ConnectCoreAsync()
    {
        State = TabState.Connecting;
        _userDisconnect = false;
        _authFailed = false;
        _securityReason = null;
        _bridgeError = null;
        ShowStatus($"Conectando a {Node.Endpoint}…", null, showButton: false);
        CloseConnection();

        string host = Node.Host;
        int port = Node.Port;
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

        VncBridge bridge;
        try
        {
            bridge = await VncBridge.StartAsync(host, port,
                TimeSpan.FromSeconds(Math.Clamp(AppSettings.Current.ConnectTimeoutSeconds, 5, 120)));
        }
        catch (Exception ex)
        {
            SetDisconnected("No se pudo conectar.", ex.Message);
            return;
        }
        if (_disposed) { bridge.Dispose(); return; }
        _bridge = bridge;
        bridge.Closed += why => _dispatcher.BeginInvoke(() => { if (bridge == _bridge) _bridgeError = why; });

        // Con la contraseña conocida noVNC entra solo; si el servidor pide otra cosa, avisa con "credentials".
        var password = _forcePrompt ? null : _sessionPassword ?? Secret.Unprotect(Node.ProtectedPassword);
        var user = string.IsNullOrWhiteSpace(Node.Username) ? _sessionUser : Node.Username.Trim();
        var msg = new
        {
            t = "connect",
            url = bridge.Url,
            password,
            username = user,
            shared = Options.Shared,
            viewOnly = Options.ViewOnly,
            scale = ScaleName(Options.Scale),
            quality = Math.Clamp(Options.Quality, 0, 9),
            compression = Math.Clamp(Options.Compression, 0, 9),
        };
        if (_pageReady) Post(msg); else _pendingConnect = msg;
    }

    private void AskCredentials(bool needsUser)
    {
        if (_disposed || State != TabState.Connecting) return;
        var owner = OwnerWindow();
        string? user = null;
        if (needsUser)
        {
            user = string.IsNullOrWhiteSpace(Node.Username) ? _sessionUser : Node.Username.Trim();
            if (string.IsNullOrEmpty(user))
            {
                user = InputDialog.Ask(owner ?? Application.Current.MainWindow!, "VNC", $"Usuario para {Node.Host}:")?.Trim();
                if (string.IsNullOrEmpty(user)) { CancelConnect(); return; }
                _sessionUser = user;
            }
        }
        var password = _forcePrompt ? null : _sessionPassword ?? Secret.Unprotect(Node.ProtectedPassword);
        if (password == null)
        {
            var prompt = needsUser ? $"Contraseña de {user} en {Node.Host}" : $"Contraseña VNC de {Node.Endpoint}";
            password = PasswordDialog.Ask(owner, "Contraseña", prompt, out var save, allowSave: IsSaved());
            if (password == null) { CancelConnect(); return; }
            if (save) { Node.ProtectedPassword = Secret.Protect(password); RaiseSessionChanged(); }
        }
        _forcePrompt = false;
        _sessionPassword = password;
        Post(new { t = "credentials", username = user ?? "", password });
    }

    private void CancelConnect()
    {
        _userDisconnect = true;
        Post(new { t = "disconnect" });
        SetDisconnected("Cancelado.");
    }

    private void OnConnected()
    {
        if (_disposed) return;
        _authFailures = 0;
        _forcePrompt = false;
        _everConnected = true;
        if (_sessionPassword == null && Secret.Unprotect(Node.ProtectedPassword) is { } saved) _sessionPassword = saved;
        State = TabState.Connected;
        ShowDesktop();
        RaiseConnected(EffectiveUser ?? "");
        _lastClipboard = null;
        SendLocalClipboard();
        Focus();
    }

    private void OnDisconnected(bool clean, string? viewerError = null)
    {
        if (_disposed) return;
        var wasConnected = State == TabState.Connected;
        var bridgeError = _bridgeError;
        CloseConnection();
        if (State == TabState.Disconnected) return; // ya se mostró (cancelado)

        if (_authFailed && !_userDisconnect && _authFailures < 3)
        {
            // Contraseña rechazada: se vuelve a pedir (los servidores VNC cortan después de un intento fallido).
            _authFailures++;
            _sessionPassword = null;
            _forcePrompt = true;
            ShowStatus("Contraseña incorrecta.", _securityReason, showButton: false);
            _ = ReconnectSoonAsync();
            return;
        }
        _authFailures = 0;
        if (_userDisconnect) { SetDisconnected("Desconectado."); return; }
        if (_authFailed) { SetDisconnected("El servidor rechazó la autenticación.", _securityReason); return; }
        if (wasConnected)
            SetDisconnected(clean ? "El servidor cerró la conexión." : "Se cortó la conexión.", viewerError ?? bridgeError);
        else
            SetDisconnected("No se pudo conectar.", viewerError ?? bridgeError ?? "El servidor cerró la conexión antes de terminar el saludo VNC. "
                + "Revisá que sea un servidor VNC y que acepte conexiones desde esta PC.");
    }

    /// <summary>Motivo que dio noVNC al cortar, en criollo para los casos comunes.</summary>
    internal static string? DescribeViewerError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return null;
        var e = error.Trim();
        foreach (var prefix in new[] { "Failed when connecting: ", "Failed while connected: ", "Failed when disconnecting: ", "RFB failure: " })
            if (e.StartsWith(prefix, StringComparison.Ordinal)) { e = e[prefix.Length..]; break; }
        // Cortes de red: el mensaje propio de Melon (o el del puente) es más claro.
        if (e.StartsWith("Unexpected server disconnect", StringComparison.Ordinal) || e.StartsWith("Connection closed", StringComparison.Ordinal)
            || e.StartsWith("Security negotiation failed", StringComparison.Ordinal))
            return null;
        if (e.StartsWith("Unsupported security types", StringComparison.Ordinal) || e.StartsWith("Unsupported VeNCrypt", StringComparison.Ordinal)
            || e.StartsWith("No supported sub-auth", StringComparison.Ordinal) || e.StartsWith("Unsupported auth scheme", StringComparison.Ordinal))
            return "El servidor pide un tipo de seguridad que Melon no soporta (" + e + "). En TigerVNC, sumá VncAuth o Plain "
                 + "a SecurityTypes (y entrá por un bastión SSH para que viaje cifrado). En UltraVNC, desactivá el plugin de cifrado.";
        if (e.StartsWith("Unsupported server", StringComparison.Ordinal) || e.StartsWith("Invalid server version", StringComparison.Ordinal))
            return "No parece un servidor VNC (" + e + ").";
        return e;
    }

    private async Task ReconnectSoonAsync()
    {
        await Task.Delay(400);
        if (_disposed || _connecting) return;
        _connecting = true;
        try { await ConnectCoreAsync(); }
        finally { _connecting = false; }
    }

    private void SetDisconnected(string title, string? detail = null)
    {
        State = TabState.Disconnected;
        CloseConnection();
        ShowStatus(title, detail, showButton: true);
        if (_root.IsVisible) _dispatcher.BeginInvoke(Focus, DispatcherPriority.Input);
    }

    private void CloseConnection()
    {
        var b = _bridge;
        _bridge = null;
        b?.Dispose();
        _jump?.Dispose();
        _jump = null;
    }

    public override void Disconnect()
    {
        if (State == TabState.Disconnected) return;
        _userDisconnect = true;
        if (State == TabState.Connected && _pageReady) { Post(new { t = "disconnect" }); return; } // llega "disconnected"
        SetDisconnected("Desconectado.");
    }

    // ------------------------------------------------------------ portapapeles

    private void SendLocalClipboard()
    {
        if (State != TabState.Connected || !Options.Clipboard || Options.ViewOnly) return;
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { /* portapapeles ocupado */ }
        if (string.IsNullOrEmpty(text) || text == _lastClipboard) return;
        _lastClipboard = text;
        Post(new { t = "paste", d = text });
    }

    private static void SetClipboard(string text)
    {
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(text, true); return; }
            catch { Thread.Sleep(30); }
        }
    }

    // ------------------------------------------------------------ mover / cerrar

    public override void CompleteMove()
    {
        // El WebView2 se destruye al sacarlo de la ventana: se arma uno nuevo y se reconecta
        // con la misma contraseña (VNC permite volver a entrar a la misma pantalla).
        var wasActive = State != TabState.Disconnected;
        var old = _web;
        _web = null;
        if (old != null) { _content.Children.Remove(old); old.Dispose(); }
        CloseConnection();
        NewWeb();
        if (wasActive && _everConnected)
        {
            State = TabState.Disconnected;
            _ = ConnectAsync();
        }
        else if (wasActive) SetDisconnected("Se cortó la conexión al mover la pestaña.");
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseConnection();
        _web?.Dispose();
        _web = null;
    }
}
