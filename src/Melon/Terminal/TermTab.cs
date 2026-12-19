using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Melon.Models;
using Melon.Services;

namespace Melon.Terminal;

/// <summary>Pestaña que puede guardar su salida en un archivo (SSH, terminal local, Telnet, serie).</summary>
/// <summary>Pestaña con terminal xterm.js (SSH, local, Telnet, serie).</summary>
public interface ITerminalTab
{
    TerminalView View { get; }
    /// <summary>Resaltado de palabras en esta pestaña sola.</summary>
    bool Highlight { get; set; }
}

public interface ILoggableTab
{
    bool IsLogging { get; }
    string? LogPath { get; }
    void StartLog();
    void StopLog();
}

/// <summary>
/// Pestaña de terminal sin SSH: terminal local (PowerShell, CMD, WSL…), Telnet o puerto serie.
/// Misma terminal (xterm.js) que las SSH: copiar al seleccionar, pegar con clic derecho, guardar la salida,
/// mover a otra ventana y dividir.
/// </summary>
public sealed class TermTab : SessionTab, ILoggableTab, ITerminalTab
{
    private readonly Dispatcher _dispatcher;
    private readonly Border _root = new();
    private TerminalView _view;
    private ITermBackend? _backend;
    private readonly StringBuilder _outBuffer = new();
    private readonly object _outLock = new();
    private bool _flushScheduled, _suspended, _connecting, _disposed;
    private string? _moveSnapshot;
    private int? _moveFont;

    private TermOptions Options => Node.Term ??= new TermOptions();

    public TermTab(SessionNode node, string title) : base(node, title)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _view = new TerminalView();
        Attach(_view, null, isFirst: true);
        _root.Child = _view;
        AppSettings.Changed += OnSettingsChanged;
    }

    public TerminalView View => _view;
    public override FrameworkElement Root => _root;
    public override string? EffectiveUser => null;
    public override string? SessionPassword => null;
    public override void Focus() => _view.FocusTerminal();

    public override string StateText => State switch
    {
        TabState.Connected => Node.Kind switch
        {
            NodeKind.Local => "Terminal local: " + Node.Endpoint,
            NodeKind.Telnet => "Telnet a " + Node.Endpoint + " (sin cifrar)",
            _ => "Puerto serie " + Node.Endpoint,
        },
        TabState.Connecting => "Abriendo " + Node.Endpoint + "…",
        _ => "Cerrado",
    };

    // ------------------------------------------------------------------ vista

    private void Attach(TerminalView view, string? snapshot, bool isFirst)
    {
        view.Input += OnInput;
        view.Resized += OnResized;
        view.Focused += RaiseActivated;
        if (snapshot != null) view.Write(snapshot);
        view.Ready += (cols, rows) =>
        {
            if (isFirst) _ = ConnectAsync();
            else _backend?.Resize(cols, rows);
        };
    }

    private void Detach(TerminalView view)
    {
        view.Input -= OnInput;
        view.Resized -= OnResized;
        view.Focused -= RaiseActivated;
    }

    public override async Task PrepareMoveAsync()
    {
        _suspended = true;
        try
        {
            var serialize = _view.SerializeAsync();
            if (await Task.WhenAny(serialize, Task.Delay(2000)) != serialize) throw new TimeoutException();
            _moveSnapshot = await serialize;
            var font = _view.GetFontSizeAsync();
            _moveFont = await Task.WhenAny(font, Task.Delay(1000)) == font ? await font : null;
        }
        catch { _moveSnapshot = ""; _moveFont = null; }
    }

    public override void CompleteMove()
    {
        var old = _view;
        Detach(old);
        _root.Child = null;
        old.Dispose();
        var fresh = new TerminalView(_moveFont);
        fresh.Highlight = old.Highlight;
        Attach(fresh, _moveSnapshot, isFirst: false);
        _root.Child = fresh;
        _view = fresh;
        _moveSnapshot = null;
        _suspended = false;
        ScheduleFlush();
    }

    // ------------------------------------------------------------- conexión

    public override async Task ConnectAsync()
    {
        if (_disposed || _connecting || State == TabState.Connected) return;
        _connecting = true;
        State = TabState.Connecting;
        try
        {
            _backend?.Dispose();
            _backend = null;
            if (AppSettings.Current.LogAllSessions && _log == null) StartLog();
            ITermBackend backend;
            switch (Node.Kind)
            {
                case NodeKind.Local:
                    var cmd = ConPtyBackend.CommandFor(Options)
                              ?? throw new InvalidOperationException($"{TermOptions.ShellName(Options.Shell)} no está instalado en esta PC.");
                    WriteStatus($"Abriendo {TermOptions.ShellName(Options.Shell)}…", "90");
                    backend = new ConPtyBackend(cmd, Options.WorkingDir);
                    break;
                case NodeKind.Telnet:
                    WriteStatus($"Conectando por Telnet a {Node.Host}:{Node.Port}… (sin cifrar)", "90");
                    backend = new TelnetBackend(Node.Host, Node.Port);
                    break;
                default:
                    WriteStatus($"Abriendo {Node.Host} a {Options.BaudRate} baudios…", "90");
                    backend = new SerialBackend(Node.Host, Options);
                    break;
            }
            _log?.Mark("Abriendo " + Node.Endpoint);
            backend.Output += OnOutput;
            backend.Closed += why => _dispatcher.BeginInvoke(() => OnClosed(backend, why));
            _backend = backend;
            await backend.StartAsync(_view.Cols, _view.Rows);
            if (_disposed) { backend.Dispose(); return; }
            State = TabState.Connected;
            RaiseConnected("");
            _view.FocusTerminal();
        }
        catch (Exception ex)
        {
            _backend?.Dispose();
            _backend = null;
            SetClosed(ex.Message);
        }
        finally { _connecting = false; }
    }

    private void OnClosed(ITermBackend backend, string? why)
    {
        if (backend != _backend || _disposed) return;
        FlushOutput();
        _backend = null;
        backend.Dispose();
        SetClosed(why);
    }

    private void SetClosed(string? why)
    {
        State = TabState.Disconnected;
        _log?.Mark("Cerrado" + (string.IsNullOrWhiteSpace(why) ? "" : ": " + why));
        WriteStatus(string.IsNullOrWhiteSpace(why) ? "Cerrado." : why!, "33");
        WriteStatus("Presioná Enter o R para volver a abrir.", "90");
    }

    public override void Disconnect()
    {
        var b = _backend;
        _backend = null;
        b?.Dispose();
        if (!_disposed && b != null) SetClosed("Cerrado por el usuario.");
    }

    // ------------------------------------------------------- entrada/salida

    private void OnInput(string data, bool binary)
    {
        if (State == TabState.Disconnected)
        {
            if (data is "\r" or "r" or "R") _ = ConnectAsync();
            return;
        }
        var b = _backend;
        if (b == null) return;
        if (binary) { b.WriteBinary(data); return; }
        if (Node.Kind != NodeKind.Local)
        {
            var enter = Options.EnterSends ?? (Node.Kind == NodeKind.Telnet ? "\r\n" : "\r");
            if (enter != "\r") data = data.Replace("\r", enter);
            if (Options.LocalEcho) _view.Write(data.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n").Replace("\x7f", "\b \b"));
        }
        b.Write(data);
    }

    /// <summary>Manda texto como si se hubiera escrito en la terminal (Enter = CR).</summary>
    public void SendInput(string text) => OnInput(text, false);

    private void OnResized(int cols, int rows) => _backend?.Resize(cols, rows);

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

    // ------------------------------------------------- guardar la salida

    private volatile SessionLog? _log;
    private string? _lastLogPath;

    public bool Highlight { get => _view.Highlight; set => _view.Highlight = value; }

    public override bool IsLogging => _log != null;
    public string? LogPath => _log?.Path ?? _lastLogPath;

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
        catch (Exception ex) { WriteStatus("No se pudo crear el registro: " + ex.Message, "31"); }
        OnPropertyChanged(nameof(IsLogging));
    }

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

    private void OnSettingsChanged() => _dispatcher.BeginInvoke(() =>
    {
        if (!_disposed && AppSettings.Current.LogAllSessions && _log == null && State == TabState.Connected) StartLog();
    });

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppSettings.Changed -= OnSettingsChanged;
        _log?.Dispose();
        _log = null;
        _backend?.Dispose();
        _backend = null;
        Detach(_view);
        _view.Dispose();
    }
}
