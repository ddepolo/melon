using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Melon.Dialogs;
using Melon.Models;
using Melon.Services;
using Melon.Ssh;
using Renci.SshNet.Common;

namespace Melon.Terminal;

/// <summary>
/// Une una sesión guardada, su conexión SSH y la vista de terminal donde se muestra.
/// La vista se puede reemplazar (mover a otra ventana) sin cortar la conexión.
/// </summary>
public sealed class SshTab : SessionTab, ILoggableTab, ITerminalTab
{
    private readonly Dispatcher _dispatcher;
    private readonly StringBuilder _outBuffer = new();
    private readonly object _outLock = new();
    private bool _flushScheduled;
    private bool _suspended;

    private SshConnection? _conn;
    private TerminalView _view;
    private string? _sessionPassword;   // recordada mientras la pestaña esté abierta
    private string? _sessionPassphrase;
    private string? _sessionUser;       // usuario tecleado en "login as:"
    private bool _connecting;
    private bool _disposed;

    // Lectura de línea local (login as / password) mientras no hay shell remota
    private TaskCompletionSource<string?>? _lineTcs;
    private readonly StringBuilder _line = new();
    private bool _lineEcho;

    public TerminalView View => _view;

    public override string? EffectiveUser => !string.IsNullOrWhiteSpace(Node.Username) ? Node.Username.Trim() : _sessionUser;

    public override string? SessionPassword => _sessionPassword;

    public override void Focus() => _view.FocusTerminal();

    public SshTab(SessionNode node, string title) : base(node, title)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _view = new TerminalView();
        Attach(_view, snapshot: null, isFirst: true);

        _splitter = new System.Windows.Controls.GridSplitter
        {
            Width = 4,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = (Brush)Application.Current.Resources["Line"],
            Visibility = Visibility.Collapsed,
        };
        _splitter.DragCompleted += (_, _) =>
        {
            var w = _root.ColumnDefinitions[0].ActualWidth;
            if (_files?.IsDual == true) AppSettings.Current.FilesDualWidth = w;
            else AppSettings.Current.FilesPanelWidth = w;
            AppSettings.Current.Save();
        };
        BuildRoot();
        FilesVisible = AppSettings.Current.FilesPanelOpen;
        AppSettings.Changed += OnSettingsChanged;
    }

    // ------------------------------------------------------------------ vista

    private void Attach(TerminalView view, string? snapshot, bool isFirst)
    {
        view.Input += OnInput;
        view.Resized += OnResized;
        view.CwdReported += OnCwdReported;
        view.Focused += RaiseActivated;
        if (snapshot != null) view.Write(snapshot);
        view.Ready += (cols, rows) =>
        {
            if (isFirst) _ = ConnectAsync();
            else _conn?.Resize(cols, rows);
        };
    }

    private void Detach(TerminalView view)
    {
        view.Input -= OnInput;
        view.Resized -= OnResized;
        view.CwdReported -= OnCwdReported;
        view.Focused -= RaiseActivated;
    }

    // Mover la pestaña a otra ventana: WebView2 se destruye al salir del árbol visual,
    // así que se guarda la pantalla, se saca Root de la ventana vieja, se crea una vista
    // nueva y recién ahí se pone Root en la ventana nueva (la vista carga una sola vez).
    private string? _moveSnapshot;
    private int? _moveFont;

    /// <summary>Paso 1 (con la pestaña todavía visible): guardar la pantalla actual.</summary>
    public override async Task PrepareMoveAsync()
    {
        _suspended = true; // la salida que llegue mientras tanto queda en el buffer
        try
        {
            // Si la página no contesta enseguida (WebView2 puede demorar los scripts de una vista oculta),
            // se mueve igual sin la pantalla anterior: la conexión sigue y lo nuevo se ve normalmente.
            var serialize = _view.SerializeAsync();
            if (await Task.WhenAny(serialize, Task.Delay(2000)) != serialize) throw new TimeoutException();
            _moveSnapshot = await serialize;
            var font = _view.GetFontSizeAsync();
            _moveFont = await Task.WhenAny(font, Task.Delay(1000)) == font ? await font : null;
        }
        catch
        {
            _moveSnapshot = "";
            _moveFont = null;
        }
    }

    /// <summary>Paso 2 (Root ya fuera de la ventana vieja): reemplazar la vista.</summary>
    public override void CompleteMove()
    {
        var old = _view;
        Detach(old);
        _slot.Child = null;
        old.Dispose();
        var fresh = new TerminalView(_moveFont);
        fresh.Highlight = old.Highlight;
        Attach(fresh, _moveSnapshot, isFirst: false);
        _slot.Child = fresh;
        _view = fresh;
        _moveSnapshot = null;
        _suspended = false;
        ScheduleFlush();
        OnPropertyChanged(nameof(View));
    }

    // ------------------------------------------------------- panel de archivos

    private readonly System.Windows.Controls.Grid _root = new();
    private readonly System.Windows.Controls.Border _slot = new();
    private readonly System.Windows.Controls.GridSplitter _splitter;
    private Files.FileBrowser? _files;
    private Files.SftpSession? _sftp;
    private Task<Files.SftpSession>? _sftpConnecting;
    private SshConnectParams? _lastParams;
    private JumpChain? _jump;

    /// <summary>Credenciales con las que se conectó (sólo en memoria), para levantar los túneles de la sesión.</summary>
    public SshConnectParams? ConnectParams => State == TabState.Connected ? _lastParams : null;
    private bool _filesVisible;

    /// <summary>Contenido de la pestaña: panel de archivos + terminal. Es lo que se pone en la ventana.</summary>
    public override FrameworkElement Root => _root;

    public override bool SupportsFiles => true;

    public override bool FilesVisible
    {
        get => _filesVisible;
        set
        {
            if (_filesVisible == value) return;
            _filesVisible = value;
            ApplyFilesLayout();
            OnPropertyChanged();
        }
    }

    private void BuildRoot()
    {
        _root.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(0) });
        _root.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(0) });
        _root.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        System.Windows.Controls.Grid.SetColumn(_splitter, 1);
        System.Windows.Controls.Grid.SetColumn(_slot, 2);
        _root.Children.Add(_splitter);
        _root.Children.Add(_slot);
        _slot.Child = _view;
    }

    private void ApplyFilesLayout()
    {
        var cols = _root.ColumnDefinitions;
        if (_filesVisible)
        {
            if (_files == null)
            {
                _files = new Files.FileBrowser(GetSftpAsync);
                _files.LayoutChanged += ApplyFilesLayout;
                _files.GetTerminalCwd = () => TerminalCwd;
                _files.SendCd = SendCd;
                System.Windows.Controls.Grid.SetColumn(_files, 0);
                _root.Children.Add(_files);
            }
            _files.Visibility = Visibility.Visible;
            if (_files.IsExpanded)
            {
                // sólo archivos: la terminal queda oculta (sigue conectada)
                cols[0].MinWidth = 200;
                cols[0].Width = new GridLength(1, GridUnitType.Star);
                cols[1].Width = new GridLength(0);
                cols[2].Width = new GridLength(0);
                _splitter.Visibility = Visibility.Collapsed;
                _slot.Visibility = Visibility.Collapsed;
            }
            else
            {
                var width = _files.IsDual ? Math.Max(480, AppSettings.Current.FilesDualWidth) : Math.Max(220, AppSettings.Current.FilesPanelWidth);
                cols[0].Width = new GridLength(width);
                cols[0].MinWidth = 200;
                cols[1].Width = new GridLength(4);
                cols[2].Width = new GridLength(1, GridUnitType.Star);
                _splitter.Visibility = Visibility.Visible;
                _slot.Visibility = Visibility.Visible;
            }
            if (State == TabState.Connected) _ = _files.ActivateAsync();
            else if (State == TabState.Disconnected) _files.OnDisconnected();
        }
        else
        {
            if (_files != null) _files.Visibility = Visibility.Collapsed;
            cols[0].MinWidth = 0;
            cols[0].Width = new GridLength(0);
            cols[1].Width = new GridLength(0);
            cols[2].Width = new GridLength(1, GridUnitType.Star);
            _splitter.Visibility = Visibility.Collapsed;
            _slot.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Conexión SFTP (se abre aparte de la terminal, con las mismas credenciales).</summary>
    public async Task<Files.SftpSession> GetSftpAsync()
    {
        if (_sftp?.IsConnected == true) return _sftp;
        if (_lastParams == null || State != TabState.Connected)
            throw new InvalidOperationException("La terminal no está conectada. Reconectá la pestaña.");
        _sftpConnecting ??= ConnectSftpAsync(_lastParams);
        try { return await _sftpConnecting; }
        finally { _sftpConnecting = null; }
    }

    private async Task<Files.SftpSession> ConnectSftpAsync(SshConnectParams p)
    {
        var s = _sftp ?? new Files.SftpSession();
        await s.ConnectAsync(p, VerifyHostKey);
        _sftp = s;
        return s;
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
        if (AppSettings.Current.LogAllSessions && _log == null) StartLog();
        _log?.Mark($"Conectando a {Node.Endpoint}");
        _conn?.Dispose();
        _conn = null;

        var user = !string.IsNullOrWhiteSpace(Node.Username) ? Node.Username.Trim() : _sessionUser;
        WriteStatus(user == null
            ? $"Conectando a {Node.Host}:{Node.Port}…"
            : $"Conectando a {Node.Host}:{Node.Port} como {user}…", "90");

        // Sin usuario en la sesión: se pide en la terminal, como MobaXterm / PuTTY.
        if (user == null)
        {
            user = (await ReadLineAsync("login as: ", echo: true))?.Trim();
            if (string.IsNullOrEmpty(user))
            {
                SetDisconnected("Cancelado.");
                return;
            }
            _sessionUser = user;
        }

        // Salto por bastión: la conexión final va al reenvío local que abre la cadena.
        _jump?.Dispose();
        _jump = null;
        if (Node.JumpId != null)
        {
            try
            {
                _jump = await JumpChain.OpenAsync(Node, DialogCredentials.Create(_dispatcher, OwnerWindow),
                    _dispatcher, OwnerWindow, s => WriteStatus(s, "90"));
            }
            catch (Exception ex)
            {
                SetDisconnected(ex is OperationCanceledException ? "Cancelado." : "No se pudo saltar: " + Describe(ex));
                return;
            }
            if (_disposed) { _jump.Dispose(); _jump = null; return; }
        }

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            var parameters = await GetCredentialsAsync(user, forcePrompt: attempt > 1);
            if (parameters == null)
            {
                SetDisconnected("Cancelado.");
                return;
            }
            if (_jump != null) parameters = parameters.At(_jump.Host, _jump.Port);

            var conn = new SshConnection();
            conn.Output += OnOutput;
            conn.Disconnected += reason => _dispatcher.BeginInvoke(() => OnConnectionLost(conn, reason));
            _conn = conn;
            try
            {
                await conn.ConnectAsync(parameters, (uint)_view.Cols, (uint)_view.Rows, VerifyHostKey);
                if (_disposed) { conn.Dispose(); return; }
                _lastParams = parameters;
                State = TabState.Connected;
                RaiseConnected(user);
                if (_filesVisible && _files != null) _ = _files.ActivateAsync();
                conn.Resize(_view.Cols, _view.Rows);
                _view.FocusTerminal();
                return;
            }
            catch (SshAuthenticationException ex)
            {
                conn.Dispose();
                _conn = null;
                WriteStatus(InlineLogin ? "Acceso denegado." : $"Autenticación rechazada: {ex.Message}", "31");
                _sessionPassword = null;
                if (Node.Auth == SshAuth.PrivateKey) break; // reintentar con la misma clave no sirve
            }
            catch (SshPassPhraseNullOrEmptyException)
            {
                conn.Dispose();
                _conn = null;
                _sessionPassphrase = null;
                // se vuelve a pedir en el próximo intento
            }
            catch (Exception ex)
            {
                conn.Dispose();
                _conn = null;
                SetDisconnected(Describe(ex));
                return;
            }
        }
        SetDisconnected("No se pudo autenticar.");
    }

    /// <summary>Sesión sin usuario guardado: el login se hace en la terminal.</summary>
    private bool InlineLogin => string.IsNullOrWhiteSpace(Node.Username);

    private async Task<SshConnectParams?> GetCredentialsAsync(string user, bool forcePrompt)
    {
        string? password = null, keyFile = null, passphrase = null;
        var owner = OwnerWindow();

        // Sesión sincronizada desde otra PC (o clave borrada): la clave de allá no está acá.
        if (Node.Auth == SshAuth.PrivateKey && (string.IsNullOrEmpty(Node.KeyFile) || !File.Exists(Node.KeyFile)))
        {
            WriteStatus($"Esta PC no tiene la clave de la sesión: {Node.KeyFile}", "33");
            if (!MissingKeyDialog.Resolve(owner, Node)) return null;
            RaiseSessionChanged();
            if (Node.Auth == SshAuth.Password)
                WriteStatus("Entrando con contraseña. Para usar una clave de esta PC: clic derecho en la pestaña → Configurar acceso con clave…", "90");
        }

        if (Node.Auth == SshAuth.PrivateKey)
        {
            keyFile = Node.KeyFile;
            if (string.IsNullOrEmpty(keyFile) || !File.Exists(keyFile))
            {
                WriteStatus($"No se encuentra el archivo de clave: {keyFile}", "31");
                return null;
            }
            passphrase = _sessionPassphrase ?? Secret.Unprotect(Node.ProtectedPassphrase);
            if (forcePrompt && KeyNeedsPassphrase(keyFile!))
            {
                var pp = PasswordDialog.Ask(owner, "Passphrase de la clave",
                    $"Passphrase para {Path.GetFileName(keyFile)}", out var save, allowSave: IsSaved());
                if (pp == null) return null;
                passphrase = _sessionPassphrase = pp;
                if (save) { Node.ProtectedPassphrase = Secret.Protect(pp); RaiseSessionChanged(); }
            }
        }
        else
        {
            password = forcePrompt ? null : _sessionPassword ?? Secret.Unprotect(Node.ProtectedPassword);
            if (password == null)
            {
                if (InlineLogin)
                {
                    password = await ReadLineAsync($"{user}@{Node.Host}'s password: ", echo: false);
                }
                else
                {
                    password = PasswordDialog.Ask(owner, "Contraseña", $"Contraseña para {Node.Endpoint}", out var save,
                        allowSave: IsSaved());
                    if (password != null && save) { Node.ProtectedPassword = Secret.Protect(password); RaiseSessionChanged(); }
                }
                if (password == null) return null;
            }
            _sessionPassword = password;
        }

        return new SshConnectParams
        {
            Host = Node.Host,
            Port = Node.Port,
            Username = user,
            Password = password,
            KeyFile = keyFile,
            Passphrase = passphrase,
            Prompt = PromptFromSshThread,
        };
    }

    /// <summary>
    /// Pregunta extra del servidor (keyboard-interactive: 2FA, cambio de clave…).
    /// Llega desde el hilo de SSH.NET; se responde en la terminal y se espera la respuesta.
    /// </summary>
    private string? PromptFromSshThread(string prompt, bool echo)
        => _dispatcher.Invoke(() => ReadLineAsync(prompt, echo)).GetAwaiter().GetResult();

    // ------------------------------------------------- lectura de línea local

    /// <summary>
    /// Lee una línea tecleada en la terminal antes de que exista la shell remota
    /// (login as, contraseña). Devuelve null con Ctrl+C.
    /// </summary>
    private Task<string?> ReadLineAsync(string prompt, bool echo)
    {
        FlushOutput();
        _lineTcs?.TrySetResult(null);
        _line.Clear();
        _lineEcho = echo;
        _lineTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _view.Write(prompt);
        _view.FocusTerminal();
        return _lineTcs.Task;
    }

    private void HandleLineInput(string data)
    {
        var tcs = _lineTcs!;
        foreach (var c in data)
        {
            switch (c)
            {
                case '\r' or '\n':
                    _view.Write("\r\n");
                    _lineTcs = null;
                    tcs.TrySetResult(_line.ToString());
                    return;
                case '\x03': // Ctrl+C
                    _view.Write("^C\r\n");
                    _lineTcs = null;
                    tcs.TrySetResult(null);
                    return;
                case '\x7f' or '\b':
                    if (_line.Length > 0)
                    {
                        _line.Length--;
                        if (_lineEcho) _view.Write("\b \b");
                    }
                    break;
                case '\x15': // Ctrl+U: borrar línea
                    if (_lineEcho) _view.Write(string.Concat(Enumerable.Repeat("\b \b", _line.Length)));
                    _line.Clear();
                    break;
                case '\x1b':
                    return; // flechas y otras secuencias: se ignoran
                default:
                    if (c >= ' ')
                    {
                        _line.Append(c);
                        if (_lineEcho) _view.Write(c.ToString());
                    }
                    break;
            }
        }
    }

    private static bool KeyNeedsPassphrase(string keyFile)
    {
        try { _ = new Renci.SshNet.PrivateKeyFile(keyFile); return false; }
        catch (SshPassPhraseNullOrEmptyException) { return true; }
        catch { return true; }
    }

    private bool VerifyHostKey(HostKeyEventArgs e) => HostKeys.Verify(Node.Host, Node.Port, e, _dispatcher, OwnerWindow);

    /// <summary>Verificación de la clave del host de esta sesión (para conexiones aparte, como el asistente de claves).</summary>
    public bool TrustHostKey(HostKeyEventArgs e) => VerifyHostKey(e);

    private void OnConnectionLost(SshConnection conn, string? reason)
    {
        if (conn != _conn || _disposed) return;
        FlushOutput();
        _conn = null;
        conn.Dispose();
        SetDisconnected(reason);
    }

    private void SetDisconnected(string? reason)
    {
        State = TabState.Disconnected;
        _jump?.Dispose();
        _jump = null;
        TerminalCwd = null;
        _sftp?.Dispose();
        _sftp = null;
        _files?.OnDisconnected();
        var why = string.IsNullOrWhiteSpace(reason) ? "" : $": {reason}";
        _log?.Mark("Conexión cerrada" + why);
        WriteStatus($"Conexión cerrada{why}", "33");
        WriteStatus("Presioná Enter o R para reconectar.", "90");
    }

    private static string Describe(Exception ex) => ex switch
    {
        SshOperationTimeoutException => "Tiempo de espera agotado.",
        System.Net.Sockets.SocketException se => se.Message,
        SshConnectionException ce when ce.Message.Contains("host key", StringComparison.OrdinalIgnoreCase)
            => "Clave de host rechazada.",
        _ => ex.Message,
    };

    // ------------------------------------------------------- entrada/salida

    private void OnInput(string data, bool binary)
    {
        if (_lineTcs != null)
        {
            if (!binary) HandleLineInput(data);
            return;
        }
        if (State == TabState.Disconnected)
        {
            if (data is "\r" or "r" or "R") _ = ConnectAsync();
            return;
        }
        if (_conn == null) return;
        if (binary) _conn.WriteBinary(data); else _conn.Write(data);
    }

    private void OnResized(int cols, int rows) => _conn?.Resize(cols, rows);

    /// <summary>Última carpeta informada por la shell (OSC 7 o título), o null.</summary>
    public string? TerminalCwd { get; private set; }

    private void OnCwdReported(string path)
    {
        if (path == TerminalCwd) return;
        TerminalCwd = path;
        _files?.OnTerminalCwd(path);
    }

    /// <summary>Escribe "cd -- 'ruta'" en la terminal (borra antes lo que hubiera a medio escribir).</summary>
    public void SendCd(string path)
    {
        if (_conn == null || State != TabState.Connected) return;
        // Comillas simples de shell: una comilla se escribe '\''. Las rutas del panel son absolutas.
        var quoted = "'" + path.Replace("'", @"'\''") + "'";
        _conn.Write("\u0015cd -- " + quoted + "\r"); // Ctrl+U borra lo que hubiera a medio escribir
        _view.FocusTerminal();
    }

    /// <summary>Hilo de fondo: acumula y agenda un único volcado a la UI.</summary>
    private void OnOutput(string text)
    {
        _log?.Write(text);
        lock (_outLock)
        {
            _outBuffer.Append(text);
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        _dispatcher.BeginInvoke(FlushOutput, DispatcherPriority.Normal);
    }

    private void ScheduleFlush()
    {
        lock (_outLock)
        {
            if (_flushScheduled || _outBuffer.Length == 0) return;
            _flushScheduled = true;
        }
        _dispatcher.BeginInvoke(FlushOutput, DispatcherPriority.Normal);
    }

    private void FlushOutput()
    {
        string text;
        lock (_outLock)
        {
            _flushScheduled = false;
            if (_suspended || _outBuffer.Length == 0) return;
            text = _outBuffer.ToString();
            _outBuffer.Clear();
        }
        _view.Write(text);
    }

    private void WriteStatus(string text, string color)
    {
        FlushOutput();
        _view.Write($"\r\n\x1b[{color}m● {text}\x1b[0m\r\n");
    }

    // ------------------------------------------------- registro de la salida

    private volatile SessionLog? _log;
    private string? _lastLogPath;

    /// <summary>¿Se está guardando la salida en un archivo?</summary>
    public bool Highlight { get => _view.Highlight; set => _view.Highlight = value; }

    public override bool IsLogging => _log != null;

    /// <summary>Archivo del registro actual (o del último, si se detuvo).</summary>
    public string? LogPath => _log?.Path ?? _lastLogPath;

    /// <summary>Empieza a guardar la salida en un archivo nuevo de la carpeta de registros.</summary>
    public void StartLog()
    {
        if (_log != null || _disposed) return;
        try
        {
            var log = new SessionLog(SessionLog.NewPath(AppSettings.Current.ResolveLogFolder(), Node.Name));
            log.Mark($"Registro de {Node.Name} ({Node.Endpoint})");
            _log = log;
            _lastLogPath = log.Path;
            WriteStatus($"Guardando la salida en {log.Path}", "90");
        }
        catch (Exception ex)
        {
            WriteStatus("No se pudo crear el registro: " + ex.Message, "31");
        }
        OnPropertyChanged(nameof(IsLogging));
    }

    /// <summary>Si se activó "guardar todas" en Opciones, empieza a guardar en las pestañas ya conectadas.</summary>
    private void OnSettingsChanged() => _dispatcher.BeginInvoke(() =>
    {
        if (!_disposed && AppSettings.Current.LogAllSessions && _log == null && State == TabState.Connected) StartLog();
    });

    public void StopLog()
    {
        var log = _log;
        if (log == null) return;
        _log = null;
        log.Mark("Registro detenido");
        log.Dispose();
        WriteStatus("Se dejó de guardar la salida.", "90");
        OnPropertyChanged(nameof(IsLogging));
    }

    public override void Disconnect()
    {
        var c = _conn;
        _conn = null;
        c?.Dispose();
        if (!_disposed && c != null) SetDisconnected("desconectado por el usuario");
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lineTcs?.TrySetResult(null);
        AppSettings.Changed -= OnSettingsChanged;
        _log?.Dispose();
        _log = null;
        _files?.Dispose();
        _sftp?.Dispose();
        _sftp = null;
        _conn?.Dispose();
        _conn = null;
        _jump?.Dispose();
        _jump = null;
        Detach(_view);
        _view.Dispose();
    }
}
