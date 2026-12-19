using System.Text;

namespace Melon.Terminal;

/// <summary>
/// Guarda la salida de una terminal en un archivo de texto plano (UTF-8), como se ve en pantalla:
/// sin colores ni secuencias de control, con la edición de línea ya aplicada (borrar, mover el cursor, \r).
/// Lo que muestran los programas de pantalla completa (vim, htop, less…) no se guarda: queda una marca.
/// Sólo recibe lo que manda el servidor; las contraseñas tecleadas no llegan acá (el servidor no las repite).
/// Se puede llamar desde cualquier hilo.
/// </summary>
public sealed class SessionLog : IDisposable
{
    private readonly object _lock = new();
    private readonly StreamWriter _writer;
    private readonly AnsiText _text = new();
    private bool _disposed;

    public string Path { get; }

    public SessionLog(string path)
    {
        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            new UTF8Encoding(false));
        _text.Line += l => _writer.WriteLine(l);
    }

    /// <summary>Archivo nuevo para una sesión: {carpeta}\{fecha hora} {nombre}.log.</summary>
    public static string NewPath(string folder, string sessionName)
    {
        var bad = System.IO.Path.GetInvalidFileNameChars();
        var name = new string(sessionName.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        if (name.Length == 0) name = "sesion";
        if (name.Length > 80) name = name[..80];
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
        var path = System.IO.Path.Combine(folder, $"{stamp} {name}.log");
        for (int i = 2; File.Exists(path); i++) path = System.IO.Path.Combine(folder, $"{stamp} {name} ({i}).log");
        return path;
    }

    public static string DefaultFolder =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Melon", "Registros");

    /// <summary>Salida del servidor, tal cual llega (con secuencias ANSI).</summary>
    public void Write(string output)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _text.Feed(output);
            _writer.Flush();
        }
    }

    /// <summary>Línea propia de Melon (conexión, desconexión), con fecha y hora.</summary>
    public void Mark(string text)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _text.FlushPartial();
            _writer.WriteLine($"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text} =====");
            _writer.Flush();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try { _text.FlushPartial(); _writer.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// Convierte la salida de una terminal en líneas de texto: interpreta lo mínimo de edición de línea
/// (\r, \b, avanzar/retroceder el cursor, borrar e insertar caracteres) y descarta el resto de las secuencias.
/// Soporta secuencias partidas entre llamadas.
/// </summary>
public sealed class AnsiText
{
    private enum St { Text, Esc, Csi, Osc, OscEsc, Skip1 }

    private St _st = St.Text;
    private readonly StringBuilder _csi = new();
    private readonly List<char> _line = new();
    private int _col;
    private bool _altScreen;

    /// <summary>Línea terminada (sin espacios al final).</summary>
    public event Action<string>? Line;

    public void Feed(string s)
    {
        foreach (var c in s)
        {
            switch (_st)
            {
                case St.Text: Text(c); break;
                case St.Esc:
                    _st = c switch
                    {
                        '[' => St.Csi,
                        ']' or 'P' or '_' or '^' => St.Osc, // OSC, DCS, APC, PM: hasta BEL o ESC \
                        '(' or ')' or '*' or '+' or '#' or '%' => St.Skip1,
                        _ => St.Text, // ESC 7, ESC 8, ESC =, ESC M…: se ignoran
                    };
                    _csi.Clear();
                    break;
                case St.Skip1: _st = St.Text; break;
                case St.Osc:
                    if (c == '\a') _st = St.Text;
                    else if (c == '\x1b') _st = St.OscEsc;
                    break;
                case St.OscEsc: _st = c == '\\' ? St.Text : St.Osc; break;
                case St.Csi:
                    if (c >= '@' && c <= '~') { _st = St.Text; Csi(_csi.ToString(), c); }
                    else _csi.Append(c);
                    break;
            }
        }
    }

    /// <summary>Emite la línea a medio escribir (al cerrar o antes de una marca).</summary>
    public void FlushPartial()
    {
        if (_line.Count > 0) EmitLine();
    }

    private void Text(char c)
    {
        switch (c)
        {
            case '\x1b': _st = St.Esc; return;
            case '\n': if (!_altScreen) EmitLine(); return;
            case '\r': _col = 0; return;
            case '\b': if (_col > 0) _col--; return;
            case '\t': if (!_altScreen) { var next = (_col / 8 + 1) * 8; while (_col < next) Put(' '); } return;
            case '\a': return;
        }
        if (c < ' ' || c == '\x7f' || _altScreen) return;
        Put(c);
    }

    private void Put(char c)
    {
        while (_line.Count < _col) _line.Add(' ');
        if (_col < _line.Count) _line[_col] = c;
        else _line.Add(c);
        _col++;
    }

    private void EmitLine()
    {
        var text = new string(_line.ToArray()).TrimEnd();
        _line.Clear();
        _col = 0;
        Line?.Invoke(text);
    }

    private void Csi(string p, char final)
    {
        // pantalla alternativa (vim, htop, less, mc…): no se guarda lo que muestran
        if (p is "?1049" or "?47" or "?1047")
        {
            if (final == 'h' && !_altScreen) { FlushPartial(); _altScreen = true; }
            else if (final == 'l' && _altScreen) { _altScreen = false; Line?.Invoke("[… programa de pantalla completa …]"); _line.Clear(); _col = 0; }
            return;
        }
        if (_altScreen || p.StartsWith('?') || p.StartsWith('>')) return;
        int n = int.TryParse(p.Split(';')[0], out var v) && v > 0 ? v : 1;
        switch (final)
        {
            case 'C': _col += n; break;                                   // cursor adelante
            case 'D': _col = Math.Max(0, _col - n); break;                // cursor atrás
            case 'G': _col = n - 1; break;                                // a la columna n
            case 'K':                                                     // borrar en la línea
                var mode = p.Length == 0 ? 0 : int.TryParse(p, out var k) ? k : 0;
                if (mode == 0) { if (_col < _line.Count) _line.RemoveRange(_col, _line.Count - _col); }
                else if (mode == 1) { for (int i = 0; i < Math.Min(_col + 1, _line.Count); i++) _line[i] = ' '; }
                else _line.Clear();
                break;
            case 'P':                                                     // borrar n caracteres
                if (_col < _line.Count) _line.RemoveRange(_col, Math.Min(n, _line.Count - _col));
                break;
            case '@':                                                     // insertar n espacios
                if (_col < _line.Count) _line.InsertRange(_col, Enumerable.Repeat(' ', n));
                break;
            case 'X':                                                     // borrar n caracteres (sin correr)
                for (int i = _col; i < Math.Min(_col + n, _line.Count); i++) _line[i] = ' ';
                break;
            case 'J':                                                     // borrar pantalla: la línea en curso
                if ((p == "2" || p == "3") && _line.Count > 0) { _line.Clear(); _col = 0; }
                break;
        }
    }
}
