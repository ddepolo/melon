using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Melon.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Melon.Terminal;

/// <summary>
/// Terminal xterm.js dentro de un WebView2. No sabe nada de SSH: recibe texto
/// con <see cref="Write"/> y emite lo que el usuario teclea con <see cref="Input"/>.
/// Resuelve por su cuenta el copiado al seleccionar y el pegado con click derecho.
/// </summary>
public sealed class TerminalView : Border, IDisposable
{
    // Dominio .example y no .local: WebView2 intenta resolver los .local por la red (mDNS)
    // y eso demoraba ~2 s cada terminal que se abría.
    private const string HostName = "melon.example";
    private const string PageUrl = $"https://{HostName}/terminal.html";

    private static Task<CoreWebView2Environment>? s_environment;

    private readonly WebView2 _web;
    private readonly StringBuilder _pending = new();
    private bool _initStarted;
    private bool _ready;
    private bool _disposed;
    private int? _initialFontSize;

    public int Cols { get; private set; } = 80;
    public int Rows { get; private set; } = 24;
    public bool IsReady => _ready;

    /// <summary>La página cargó y tiene tamaño (cols, rows).</summary>
    public event Action<int, int>? Ready;
    /// <summary>Texto tecleado/pegado por el usuario. El bool indica datos binarios (latin1).</summary>
    public event Action<string, bool>? Input;
    public event Action<int, int>? Resized;
    /// <summary>La terminal recibió el foco (clic o teclado).</summary>
    public event Action? Focused;

    public TerminalView(int? fontSize = null)
    {
        _initialFontSize = fontSize;
        var bg = ThemeBackground(AppSettings.Current.TermTheme);
        Background = new SolidColorBrush(bg);
        _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(bg.R, bg.G, bg.B) };
        Child = _web;
        Loaded += OnLoaded;
        AppSettings.Changed += OnSettingsChanged;
    }

    /// <summary>Fondo de cada tema (el mismo que en terminal.js), para que no haya un destello al cargar.</summary>
    public static Color ThemeBackground(string theme) => theme switch
    {
        "clasico" => Color.FromRgb(0x00, 0x00, 0x00),
        "solarized" => Color.FromRgb(0x00, 0x2B, 0x36),
        "monokai" => Color.FromRgb(0x27, 0x28, 0x22),
        "claro" => Color.FromRgb(0xFA, 0xFA, 0xFA),
        _ => Color.FromRgb(0x1E, 0x1E, 0x1E),
    };

    private object OptionsMessage()
    {
        var s = AppSettings.Current;
        return new
        {
            t = "options",
            d = new
            {
                font = s.TermFont, fontSize = s.TermFontSize, theme = s.TermTheme, cursorStyle = s.TermCursorStyle,
                cursorBlink = s.TermCursorBlink, scrollback = s.TermScrollback,
                copyOnSelect = s.TermCopyOnSelect, rightClickPaste = s.TermRightClickPaste,
            },
        };
    }

    /// <summary>Resaltado de palabras en esta terminal (además del interruptor general de Opciones).</summary>
    public bool Highlight
    {
        get => _highlight;
        set { if (_highlight == value) return; _highlight = value; if (_ready) Post(HighlightMessage()); }
    }
    private bool _highlight = true;

    private object HighlightMessage()
    {
        var s = AppSettings.Current;
        var on = _highlight && s.TermHighlight;
        var rules = on
            ? s.TermHighlightRules
                .Where(r => r.Enabled && Models.HighlightRule.IsColor(r.Color) && r.Problem() == null)
                .Select(r => new { src = r.JsSource(), flags = (r.MatchCase ? "" : "i") + (r.IsRegex ? "" : "u"), color = r.Color, bg = r.Background })
                .Where(r => r.src != null)
                .ToArray()
            : [];
        return new { t = "highlight", d = new { on, rules } };
    }

    private void OnSettingsChanged()
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            var bg = ThemeBackground(AppSettings.Current.TermTheme);
            Background = new SolidColorBrush(bg);
            if (_web.CoreWebView2 != null) _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(bg.R, bg.G, bg.B);
            if (_ready) { Post(OptionsMessage()); Post(HighlightMessage()); }
        });
    }

    internal static Task<CoreWebView2Environment> GetEnvironmentAsync()
        => s_environment ??= CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDataDir);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initStarted) return;
        _initStarted = true;
        try
        {
            var env = await GetEnvironmentAsync();
            await _web.EnsureCoreWebView2Async(env);
            if (_disposed) return;

            var core = _web.CoreWebView2;
            _web.AllowExternalDrop = false; // soltar archivos sobre la terminal no hace nada
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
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
            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            // La terminal nunca navega a otro lado (los links se abren afuera con Ctrl+click).
            core.NavigationStarting += (_, a) =>
            {
                if (!a.Uri.StartsWith(PageUrl, StringComparison.OrdinalIgnoreCase)) a.Cancel = true;
            };
            core.Navigate(PageUrl);
        }
        catch (Exception ex)
        {
            Child = new TextBlock
            {
                Text = "No se pudo iniciar WebView2:\n" + ex.Message,
                Foreground = Brushes.OrangeRed,
                Margin = new Thickness(12),
                TextWrapping = TextWrapping.Wrap,
            };
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        switch (m.GetProperty("t").GetString())
        {
            case "ready":
                Cols = m.GetProperty("cols").GetInt32();
                Rows = m.GetProperty("rows").GetInt32();
                _ready = true;
                Post(OptionsMessage()); // primero las opciones; después el tamaño que traía al moverse de ventana
                Post(HighlightMessage());
                if (_initialFontSize is int fs) Post(new { t = "fontSize", d = fs });
                if (_pending.Length > 0)
                {
                    Post(new { t = "data", d = _pending.ToString() });
                    _pending.Clear();
                }
                Ready?.Invoke(Cols, Rows);
                break;

            case "input":
                var bin = m.TryGetProperty("bin", out var b) && b.GetBoolean();
                Input?.Invoke(m.GetProperty("d").GetString() ?? "", bin);
                break;

            case "resize":
                Cols = m.GetProperty("cols").GetInt32();
                Rows = m.GetProperty("rows").GetInt32();
                Resized?.Invoke(Cols, Rows);
                break;

            case "copy":
                SetClipboard(m.GetProperty("d").GetString());
                break;

            case "paste":
                PasteFromClipboard();
                break;

            case "link":
                OpenLink(m.GetProperty("d").GetString());
                break;

            case "cwd":
                if (ParseOsc7(m.GetProperty("d").GetString()) is { } dir) CwdReported?.Invoke(dir);
                break;

            case "focused":
                Focused?.Invoke();
                break;

            case "commands":
                CommandsRequested?.Invoke(this);
                break;

            case "title":
                if (ParseTitle(m.GetProperty("d").GetString()) is { } fromTitle) CwdReported?.Invoke(fromTitle);
                break;
        }
    }

    /// <summary>La shell informó su carpeta actual (puede empezar con ~).</summary>
    public event Action<string>? CwdReported;

    /// <summary>OSC 7: "file://host/ruta%20con%20espacios".</summary>
    internal static string? ParseOsc7(string? data)
    {
        if (string.IsNullOrEmpty(data) || !data.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = data[7..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return null;
        try { return Uri.UnescapeDataString(rest[slash..]); } catch { return null; }
    }

    private static readonly System.Text.RegularExpressions.Regex TitleCwd =
        new(@"^[^@\s]+@[^:\s]+:\s*(?<p>[~/].*?)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Título que pone el bash de Debian/Ubuntu: "usuario@host: ~/ruta".</summary>
    internal static string? ParseTitle(string? title)
    {
        if (string.IsNullOrEmpty(title)) return null;
        var m = TitleCwd.Match(title);
        return m.Success ? m.Groups["p"].Value : null;
    }

    /// <summary>Escribe en la terminal (secuencias ANSI incluidas).</summary>
    public void Write(string text)
    {
        if (_disposed || text.Length == 0) return;
        if (!_ready) { _pending.Append(text); return; }
        Post(new { t = "data", d = text });
    }

    public void PasteFromClipboard()
    {
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { /* portapapeles ocupado */ }
        if (!string.IsNullOrEmpty(text)) Post(new { t = "paste", d = text });
    }

    public void FocusTerminal()
    {
        if (_disposed) return;
        _web.Focus();
        if (_ready) Post(new { t = "focus" });
    }

    /// <summary>Contenido actual de la pantalla + scrollback, como secuencias ANSI.</summary>
    public async Task<string> SerializeAsync()
    {
        if (!_ready || _web.CoreWebView2 == null) return "";
        var json = await _web.CoreWebView2.ExecuteScriptAsync("window.melonSerialize()");
        return JsonSerializer.Deserialize<string>(json) ?? "";
    }

    /// <summary>Manda texto a la conexión como si se hubiera tecleado (comandos guardados).</summary>
    public void Type(string text)
    {
        if (_disposed || text.Length == 0) return;
        Input?.Invoke(text, false);
    }

    /// <summary>Se apretó Ctrl+Shift+Espacio en una terminal: mostrar los comandos guardados.</summary>
    public static event Action<TerminalView>? CommandsRequested;

    /// <summary>Textos resaltados en pantalla ahora (para pruebas).</summary>
    public async Task<string[]> GetHighlightsAsync()
    {
        if (!_ready || _web.CoreWebView2 == null) return [];
        var json = await _web.CoreWebView2.ExecuteScriptAsync("window.melonHighlights ? window.melonHighlights() : []");
        return JsonSerializer.Deserialize<string[]>(json) ?? [];
    }

    public async Task<int?> GetFontSizeAsync()
    {
        if (!_ready || _web.CoreWebView2 == null) return null;
        var json = await _web.CoreWebView2.ExecuteScriptAsync("window.melonFontSize()");
        return int.TryParse(json, out var v) ? v : null;
    }

    private void Post(object message)
    {
        if (_disposed || _web.CoreWebView2 == null) return;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    /// <summary>Para pruebas: recibe lo copiado en vez del portapapeles de Windows.</summary>
    public static Action<string>? ClipboardHook;

    /// <summary>Para pruebas: arrastra el mouse (botón izquierdo) de un punto a otro de la página, como una persona.</summary>
    public async Task SimulateDragAsync(double x1, double y1, double x2, double y2, int steps = 8)
    {
        if (_web.CoreWebView2 == null) return;
        Task Send(string type, double x, double y, int buttons) => _web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type, x, y, button = "left", buttons, clickCount = 1 }));
        await Send("mousePressed", x1, y1, 1);
        for (int i = 1; i <= steps; i++)
        {
            await Send("mouseMoved", x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps, 1);
            await Task.Delay(15);
        }
        await Send("mouseReleased", x2, y2, 0);
    }

    /// <summary>Para pruebas: aprieta una tecla con modificadores en la terminal (2 = Ctrl, 8 = Shift).</summary>
    public async Task SimulateKeyAsync(string code, string key, int keyCode, int modifiers)
    {
        if (_web.CoreWebView2 == null) return;
        foreach (var type in new[] { "rawKeyDown", "keyUp" })
            await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                JsonSerializer.Serialize(new { type, code, key, windowsVirtualKeyCode = keyCode, modifiers }));
    }

    private static void SetClipboard(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (ClipboardHook != null) { ClipboardHook(text); return; }
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(text, true); return; }
            catch { Thread.Sleep(30); } // otro programa tiene abierto el portapapeles
        }
    }

    private static void OpenLink(string? uri)
    {
        if (uri == null || !Uri.TryCreate(uri, UriKind.Absolute, out var u)) return;
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return;
        Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppSettings.Changed -= OnSettingsChanged;
        _ready = false;
        _web.Dispose();
    }
}
