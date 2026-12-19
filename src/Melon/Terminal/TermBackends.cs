using System.ComponentModel;
using System.IO.Ports;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Melon.Models;
using Microsoft.Win32.SafeHandles;

namespace Melon.Terminal;

/// <summary>Lo que hay del otro lado de una terminal que no es SSH: un programa local, un equipo Telnet o un puerto serie.</summary>
public interface ITermBackend : IDisposable
{
    /// <summary>Texto que llega (desde un hilo de fondo).</summary>
    event Action<string>? Output;
    /// <summary>Se cortó o terminó; el texto dice por qué (desde un hilo de fondo).</summary>
    event Action<string?>? Closed;
    Task StartAsync(int cols, int rows);
    void Write(string text);
    /// <summary>Datos binarios de la terminal (secuencias del mouse): cada char es un byte.</summary>
    void WriteBinary(string latin1);
    void Resize(int cols, int rows);
}

// ===================================================================== terminal local

/// <summary>
/// Programa local (PowerShell, CMD, WSL…) en una pseudoconsola de Windows (ConPTY, la de Windows Terminal):
/// la terminal de Melon le manda las teclas y recibe la pantalla con secuencias VT.
/// </summary>
public sealed class ConPtyBackend(string commandLine, string? workingDir) : ITermBackend
{
    public event Action<string>? Output;
    public event Action<string?>? Closed;

    private IntPtr _hpc;
    private FileStream? _input;
    private FileStream? _output;
    private IntPtr _process, _thread;
    private int _closed;

    /// <summary>Línea de comandos para cada tipo de terminal local. Null si el programa no está en esta PC.</summary>
    public static string? CommandFor(TermOptions o)
    {
        var sys = Environment.SystemDirectory;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        switch (o.Shell)
        {
            case "cmd": return Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(sys, "cmd.exe");
            case "powershell": return Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe") + " -NoLogo";
            case "pwsh":
            {
                var p = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
                return File.Exists(p) ? $"\"{p}\" -NoLogo" : FindInPath("pwsh.exe") is { } q ? $"\"{q}\" -NoLogo" : null;
            }
            case "wsl":
            {
                var p = Path.Combine(sys, "wsl.exe");
                return File.Exists(p) ? (string.IsNullOrWhiteSpace(o.Command) ? p : $"{p} {o.Command.Trim()}") : null;
            }
            case "gitbash":
            {
                var p = Path.Combine(pf, "Git", "bin", "bash.exe");
                return File.Exists(p) ? $"\"{p}\" --login -i" : null;
            }
            default: return string.IsNullOrWhiteSpace(o.Command) ? null : o.Command.Trim();
        }
    }

    /// <summary>Terminales locales que se pueden abrir en esta PC (para el diálogo).</summary>
    public static IEnumerable<string> AvailableShells()
    {
        foreach (var s in new[] { "powershell", "pwsh", "cmd", "wsl", "gitbash" })
            if (CommandFor(new TermOptions { Shell = s }) != null) yield return s;
        yield return "custom";
    }

    private static string? FindInPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim(), exe)).FirstOrDefault(File.Exists);

    public Task StartAsync(int cols, int rows) => Task.Run(() =>
    {
        if (!CreatePipe(out var inRead, out var inWrite, IntPtr.Zero, 0) || !CreatePipe(out var outRead, out var outWrite, IntPtr.Zero, 0))
            throw new Win32Exception();
        var hr = CreatePseudoConsole(new COORD((short)Math.Max(cols, 2), (short)Math.Max(rows, 2)), inRead, outWrite, 0, out _hpc);
        if (hr != 0) throw new Win32Exception(hr, "No se pudo crear la consola (ConPTY). Hace falta Windows 10 1809 o posterior.");
        // la pseudoconsola tiene sus propias copias
        inRead.Dispose();
        outWrite.Dispose();

        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attrs = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attrs, 1, 0, ref size)) throw new Win32Exception();
            if (!UpdateProcThreadAttribute(attrs, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _hpc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            // sin esto, si Melon tiene la entrada/salida redirigida el programa la heredaría en vez de usar la consola
            si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
            si.lpAttributeList = attrs;
            var dir = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir)
                ? workingDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, dir, ref si, out var pi))
            {
                var err = Marshal.GetLastWin32Error();
                ClosePseudoConsole(_hpc);
                _hpc = IntPtr.Zero;
                throw new Win32Exception(err, $"No se pudo abrir «{commandLine}»: {new Win32Exception(err).Message}");
            }
            _process = pi.hProcess;
            _thread = pi.hThread;
        }
        finally
        {
            DeleteProcThreadAttributeList(attrs);
            Marshal.FreeHGlobal(attrs);
        }

        _input = new FileStream(inWrite, FileAccess.Write, 1);
        _output = new FileStream(outRead, FileAccess.Read, 1);
        new Thread(ReadLoop) { IsBackground = true, Name = "conpty-read" }.Start();
        new Thread(WaitExit) { IsBackground = true, Name = "conpty-wait" }.Start();
    });

    private void ReadLoop()
    {
        var decoder = new UTF8Encoding(false).GetDecoder();
        var buf = new byte[16 * 1024];
        var chars = new char[buf.Length + 4];
        try
        {
            int n;
            while ((n = _output!.Read(buf, 0, buf.Length)) > 0)
            {
                var c = decoder.GetChars(buf, 0, n, chars, 0);
                if (c > 0) Output?.Invoke(new string(chars, 0, c));
            }
        }
        catch { /* se cerró */ }
    }

    private void WaitExit()
    {
        WaitForSingleObject(_process, INFINITE);
        GetExitCodeProcess(_process, out var code);
        // cerrar la consola hace que la lectura termine (después de entregar lo último)
        var hpc = Interlocked.Exchange(ref _hpc, IntPtr.Zero);
        if (hpc != IntPtr.Zero) ClosePseudoConsole(hpc);
        Finish(code == 0 ? "El programa terminó." : $"El programa terminó (código {code}).");
    }

    private void Finish(string? why)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        Closed?.Invoke(why);
    }

    public void Write(string text) => WriteBytes(Encoding.UTF8.GetBytes(text));
    public void WriteBinary(string latin1) => WriteBytes(Encoding.Latin1.GetBytes(latin1));

    private void WriteBytes(byte[] data)
    {
        try { _input?.Write(data, 0, data.Length); _input?.Flush(); } catch { }
    }

    public void Resize(int cols, int rows)
    {
        var hpc = _hpc;
        if (hpc != IntPtr.Zero && cols > 1 && rows > 1) ResizePseudoConsole(hpc, new COORD((short)cols, (short)rows));
    }

    public void Dispose()
    {
        _closed = 1; // al cerrar la pestaña no hace falta avisar
        var hpc = Interlocked.Exchange(ref _hpc, IntPtr.Zero);
        if (hpc != IntPtr.Zero) ClosePseudoConsole(hpc); // los programas reciben "cerrar consola" y terminan
        try { _input?.Dispose(); } catch { }
        try { _output?.Dispose(); } catch { }
        if (_process != IntPtr.Zero)
        {
            if (WaitForSingleObject(_process, 1500) != 0) TerminateProcess(_process, 1);
            CloseHandle(_process);
            _process = IntPtr.Zero;
        }
        if (_thread != IntPtr.Zero) { CloseHandle(_thread); _thread = IntPtr.Zero; }
    }

    // ------------------------------------------------------------ Win32

    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const uint INFINITE = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD(short x, short y) { public short X = x; public short Y = y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);
    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);
    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);
    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}

// ===================================================================== Telnet

/// <summary>
/// Telnet (RFC 854) con lo mínimo de negociación: tamaño de ventana (NAWS), tipo de terminal (xterm-256color),
/// eco y "suppress go ahead" del servidor. Lo demás se rechaza. Sin cifrado: sólo para redes de confianza.
/// </summary>
public sealed class TelnetBackend(string host, int port) : ITermBackend
{
    public event Action<string>? Output;
    public event Action<string?>? Closed;

    private const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240;
    private const byte ECHO = 1, SGA = 3, TTYPE = 24, NAWS = 31;

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private readonly object _writeLock = new();
    private int _cols = 80, _rows = 24;
    private bool _naws;
    private int _closed;

    public async Task StartAsync(int cols, int rows)
    {
        _cols = cols; _rows = rows;
        _tcp = new TcpClient { NoDelay = true };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(Services.AppSettings.Current.ConnectTimeoutSeconds, 5, 120)));
        try { await _tcp.ConnectAsync(host, port, cts.Token); }
        catch (OperationCanceledException) { throw new TimeoutException($"{host}:{port} no respondió a tiempo."); }
        _stream = _tcp.GetStream();
        new Thread(ReadLoop) { IsBackground = true, Name = $"telnet {host}" }.Start();
    }

    private void ReadLoop()
    {
        var decoder = new UTF8Encoding(false).GetDecoder();
        var buf = new byte[8192];
        var data = new List<byte>(8192);
        // estado del intérprete de comandos Telnet (puede quedar partido entre lecturas)
        int state = 0; byte verb = 0;
        var sub = new List<byte>();
        string? reason = "El equipo cerró la conexión.";
        try
        {
            int n;
            while ((n = _stream!.Read(buf, 0, buf.Length)) > 0)
            {
                data.Clear();
                for (int i = 0; i < n; i++)
                {
                    byte b = buf[i];
                    switch (state)
                    {
                        case 0: if (b == IAC) state = 1; else data.Add(b); break;
                        case 1: // después de IAC
                            if (b == IAC) { data.Add(IAC); state = 0; }
                            else if (b is DO or DONT or WILL or WONT) { verb = b; state = 2; }
                            else if (b == SB) { sub.Clear(); state = 3; }
                            else state = 0; // NOP, GA, etc.
                            break;
                        case 2: Negotiate(verb, b); state = 0; break;
                        case 3: if (b == IAC) state = 4; else sub.Add(b); break;
                        case 4: if (b == SE) { Subnegotiation(sub); state = 0; } else { sub.Add(b); state = 3; } break;
                    }
                }
                if (data.Count > 0)
                {
                    var arr = data.ToArray();
                    var chars = new char[decoder.GetCharCount(arr, 0, arr.Length)];
                    var c = decoder.GetChars(arr, 0, arr.Length, chars, 0);
                    if (c > 0) Output?.Invoke(new string(chars, 0, c));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { reason = "Se cortó la conexión."; }
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke(reason);
    }

    private void Negotiate(byte verb, byte opt)
    {
        switch (verb)
        {
            case DO when opt == NAWS: Send(IAC, WILL, NAWS); _naws = true; SendSize(); break;
            case DO when opt == TTYPE: Send(IAC, WILL, TTYPE); break;
            case DO: Send(IAC, WONT, opt); break;
            case WILL when opt is ECHO or SGA: Send(IAC, DO, opt); break;
            case WILL: Send(IAC, DONT, opt); break;
            // DONT / WONT: no hay nada que confirmar
        }
    }

    private void Subnegotiation(List<byte> sub)
    {
        if (sub.Count >= 2 && sub[0] == TTYPE && sub[1] == 1) // SEND
        {
            var name = Encoding.ASCII.GetBytes("XTERM-256COLOR");
            Send([IAC, SB, TTYPE, 0, .. name, IAC, SE]);
        }
    }

    private void SendSize()
    {
        if (!_naws) return;
        var b = new List<byte> { IAC, SB, NAWS };
        foreach (var v in new[] { (byte)(_cols >> 8), (byte)_cols, (byte)(_rows >> 8), (byte)_rows })
        {
            b.Add(v);
            if (v == IAC) b.Add(IAC); // un 255 en los datos se duplica
        }
        b.Add(IAC); b.Add(SE);
        Send(b.ToArray());
    }

    private void Send(params byte[] bytes)
    {
        lock (_writeLock)
        {
            try { _stream?.Write(bytes, 0, bytes.Length); } catch { }
        }
    }

    private void SendData(byte[] data)
    {
        // en los datos, IAC (255) se manda dos veces
        if (Array.IndexOf(data, IAC) >= 0) data = data.SelectMany(b => b == IAC ? new[] { IAC, IAC } : new[] { b }).ToArray();
        Send(data);
    }

    public void Write(string text) => SendData(Encoding.UTF8.GetBytes(text));
    public void WriteBinary(string latin1) => SendData(Encoding.Latin1.GetBytes(latin1));

    public void Resize(int cols, int rows)
    {
        _cols = cols; _rows = rows;
        SendSize();
    }

    public void Dispose()
    {
        _closed = 1;
        try { _tcp?.Dispose(); } catch { }
    }
}

// ===================================================================== puerto serie

/// <summary>Puerto serie (COM): consolas de switches, routers, placas, etc.</summary>
public sealed class SerialBackend(string portName, TermOptions o) : ITermBackend
{
    public event Action<string>? Output;
    public event Action<string?>? Closed;

    private SerialPort? _port;
    private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
    private int _closed;

    public Task StartAsync(int cols, int rows) => Task.Run(() =>
    {
        if (!SerialPort.GetPortNames().Contains(portName, StringComparer.OrdinalIgnoreCase))
            throw new IOException($"No existe el puerto {portName} en esta PC. Puertos disponibles: " +
                                  (SerialPort.GetPortNames() is { Length: > 0 } p ? string.Join(", ", p.Order()) : "ninguno") + ".");
        var port = new SerialPort(portName, o.BaudRate, (Parity)o.Parity, o.DataBits, o.StopBits switch
        {
            SerialStopBits.Two => StopBits.Two, SerialStopBits.OnePointFive => StopBits.OnePointFive, _ => StopBits.One,
        })
        {
            Handshake = o.Flow switch { SerialFlow.XOnXOff => Handshake.XOnXOff, SerialFlow.RtsCts => Handshake.RequestToSend, _ => Handshake.None },
            Encoding = Encoding.UTF8,
            DtrEnable = true,
            RtsEnable = o.Flow != SerialFlow.RtsCts,
            ReadTimeout = SerialPort.InfiniteTimeout,
        };
        try { port.Open(); }
        catch (UnauthorizedAccessException) { port.Dispose(); throw new IOException($"El puerto {portName} está en uso por otro programa."); }
        port.DataReceived += (_, _) => ReadAvailable();
        port.ErrorReceived += (_, e) => { if (e.EventType == SerialError.Frame) { /* ruido de línea: se ignora */ } };
        _port = port;
    });

    private void ReadAvailable()
    {
        try
        {
            var port = _port;
            if (port == null || !port.IsOpen) return;
            int n = port.BytesToRead;
            if (n <= 0) return;
            var buf = new byte[n];
            n = port.Read(buf, 0, n);
            var chars = new char[_decoder.GetCharCount(buf, 0, n)];
            var c = _decoder.GetChars(buf, 0, n, chars, 0);
            if (c > 0) Output?.Invoke(new string(chars, 0, c));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { Fail("Se desconectó el puerto."); }
    }

    private void Fail(string why)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke(why);
    }

    public void Write(string text) => WriteBytes(Encoding.UTF8.GetBytes(text));
    public void WriteBinary(string latin1) => WriteBytes(Encoding.Latin1.GetBytes(latin1));

    private void WriteBytes(byte[] data)
    {
        try { _port?.Write(data, 0, data.Length); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Fail("Se desconectó el puerto."); }
    }

    public void Resize(int cols, int rows) { } // el puerto serie no tiene tamaño de pantalla

    public void Dispose()
    {
        _closed = 1;
        try { _port?.Close(); _port?.Dispose(); } catch { }
    }
}
