using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Melon.Ssh;

public sealed class SshConnectParams
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string Username { get; init; }
    public string? Password { get; init; }
    public string? KeyFile { get; init; }
    public string? Passphrase { get; init; }
    /// <summary>
    /// Responde preguntas keyboard-interactive que no sean la contraseña (2FA, etc.).
    /// (texto, eco) → respuesta; null = cancelar. Se llama desde un hilo de fondo.
    /// </summary>
    public Func<string, bool, string?>? Prompt { get; init; }

    /// <summary>Los mismos datos pero conectando a otro host:puerto (el reenvío local de un salto).</summary>
    public SshConnectParams At(string host, int port) => host == Host && port == Port ? this : new()
    {
        Host = host, Port = port, Username = Username, Password = Password,
        KeyFile = KeyFile, Passphrase = Passphrase, Prompt = Prompt,
    };
}

/// <summary>
/// Una conexión SSH con una shell interactiva (pty). La salida se entrega ya
/// decodificada como UTF-8 en un hilo de fondo a través de <see cref="Output"/>.
/// </summary>
public sealed class SshConnection : IDisposable
{
    private SshClient? _client;
    private ShellStream? _shell;
    private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
    private readonly object _writeLock = new();
    private int _disconnected;

    /// <summary>Texto recibido del servidor (hilo de fondo).</summary>
    public event Action<string>? Output;

    /// <summary>La sesión terminó; el argumento es el motivo si fue un error (hilo de fondo).</summary>
    public event Action<string?>? Disconnected;

    public bool IsConnected => _client?.IsConnected == true && _shell != null && _disconnected == 0;

    /// <param name="verifyHostKey">Devuelve true si se confía en la clave del host.</param>
    public async Task ConnectAsync(SshConnectParams p, uint cols, uint rows,
        Func<HostKeyEventArgs, bool> verifyHostKey, CancellationToken ct = default)
    {
        var info = CreateConnectionInfo(p);

        _client = new SshClient(info) { KeepAliveInterval = KeepAlive };
        _client.HostKeyReceived += (_, e) => e.CanTrust = verifyHostKey(e);
        _client.ErrorOccurred += (_, e) => RaiseDisconnected(e.Exception.Message);

        await _client.ConnectAsync(ct).ConfigureAwait(false);

        _shell = _client.CreateShellStream("xterm-256color", cols, rows, 0, 0, 64 * 1024);

        var reader = new Thread(ReadLoop) { IsBackground = true, Name = $"ssh-read {p.Host}" };
        reader.Start();
    }

    /// <summary>Keepalive según Opciones (0 = desactivado: -1 ms para SSH.NET).</summary>
    internal static TimeSpan KeepAlive => Services.AppSettings.Current.KeepAliveSeconds > 0
        ? TimeSpan.FromSeconds(Services.AppSettings.Current.KeepAliveSeconds)
        : Timeout.InfiniteTimeSpan;

    /// <summary>Arma la conexión (métodos de autenticación) — la comparten la terminal y SFTP.</summary>
    internal static ConnectionInfo CreateConnectionInfo(SshConnectParams p)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrEmpty(p.KeyFile))
        {
            var key = string.IsNullOrEmpty(p.Passphrase)
                ? new PrivateKeyFile(p.KeyFile)
                : new PrivateKeyFile(p.KeyFile, p.Passphrase);
            methods.Add(new PrivateKeyAuthenticationMethod(p.Username, key));
        }
        if (p.Password != null)
            methods.Add(new PasswordAuthenticationMethod(p.Username, p.Password));

        // keyboard-interactive: muchos servidores piden la contraseña por acá (PAM),
        // y también lo usan para 2FA. La contraseña se usa una sola vez; el resto se pregunta.
        if (p.Password != null || p.Prompt != null)
        {
            bool passwordUsed = false;
            var kbi = new KeyboardInteractiveAuthenticationMethod(p.Username);
            kbi.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    if (!prompt.IsEchoed && p.Password != null && !passwordUsed)
                    {
                        prompt.Response = p.Password;
                        passwordUsed = true;
                    }
                    else
                    {
                        prompt.Response = p.Prompt?.Invoke(prompt.Request, prompt.IsEchoed) ?? "";
                    }
                }
            };
            methods.Add(kbi);
        }
        if (methods.Count == 0)
            methods.Add(new NoneAuthenticationMethod(p.Username));

        return new ConnectionInfo(p.Host, p.Port, p.Username, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(Services.AppSettings.Current.ConnectTimeoutSeconds, 5, 120)),
            Encoding = Encoding.UTF8,
        };
    }

    private void ReadLoop()
    {
        var buffer = new byte[32 * 1024];
        var chars = new char[buffer.Length + 4];
        string? reason = null;
        try
        {
            while (true)
            {
                var shell = _shell;
                if (shell == null) break;
                int n = shell.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                int c = _decoder.GetChars(buffer, 0, n, chars, 0, flush: false);
                if (c > 0) Output?.Invoke(new string(chars, 0, c));
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { reason = ex.Message; }
        RaiseDisconnected(reason);
    }

    private void RaiseDisconnected(string? reason)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) == 0)
            Disconnected?.Invoke(reason);
    }

    public void Write(string text) => WriteBytes(Encoding.UTF8.GetBytes(text));

    /// <summary>Datos "binarios" de xterm.js (p. ej. reportes de mouse): cada char es un byte.</summary>
    public void WriteBinary(string latin1) => WriteBytes(Encoding.Latin1.GetBytes(latin1));

    private void WriteBytes(byte[] data)
    {
        var shell = _shell;
        if (shell == null || _disconnected != 0) return;
        try
        {
            lock (_writeLock)
            {
                shell.Write(data, 0, data.Length);
                shell.Flush();
            }
        }
        catch (Exception ex)
        {
            RaiseDisconnected(ex.Message);
        }
    }

    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0) return;
        try { _shell?.ChangeWindowSize((uint)cols, (uint)rows, 0, 0); }
        catch { /* la conexión pudo haberse cerrado */ }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disconnected, 1);
        try { _shell?.Dispose(); } catch { }
        try { if (_client?.IsConnected == true) _client.Disconnect(); } catch { }
        try { _client?.Dispose(); } catch { }
        _shell = null;
        _client = null;
    }
}
