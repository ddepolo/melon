using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Melon.Vnc;

/// <summary>
/// Puente WebSocket → TCP para noVNC (lo que hace websockify, dentro de Melon).
/// Escucha sólo en 127.0.0.1, en un puerto al azar, acepta una única conexión que traiga la ruta
/// secreta de este puente y venga de la página de Melon, y la une con la conexión TCP al servidor VNC.
/// </summary>
public sealed class VncBridge : IDisposable
{
    public const string AllowedOrigin = "https://melon.example";
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener _listener;
    private readonly TcpClient _server;
    private readonly string _token;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private TcpClient? _client;
    private int _closed;

    /// <summary>Se cerró (el servidor, la página o por error). El texto es el motivo, o null si fue normal.</summary>
    public event Action<string?>? Closed;

    public string Url { get; }

    /// <summary>Bytes que pasaron en cada sentido (para pruebas y diagnóstico).</summary>
    public long BytesToServer, BytesFromServer;

    private VncBridge(TcpClient server, string? origin)
    {
        _server = server;
        _origin = origin ?? AllowedOrigin;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(1);
        Url = $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{_token}";
    }

    private readonly string _origin;

    /// <summary>
    /// Se conecta al servidor VNC (así los errores de red aparecen antes de cargar el visor) y abre el puente.
    /// <paramref name="origin"/> sólo cambia en pruebas.
    /// </summary>
    public static async Task<VncBridge> StartAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default, string? origin = null)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(timeout);
            try { await tcp.ConnectAsync(host, port, t.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{host}:{port} no respondió en {timeout.TotalSeconds:0} s.");
            }
        }
        catch { tcp.Dispose(); throw; }
        var bridge = new VncBridge(tcp, origin);
        _ = bridge.AcceptAsync();
        return bridge;
    }

    private async Task AcceptAsync()
    {
        try
        {
            // La página tiene que conectarse enseguida; si no, el puente se cierra solo.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(wait.Token);
                client.NoDelay = true;
                if (await HandshakeAsync(client.GetStream(), wait.Token))
                {
                    _client = client;
                    break;
                }
                client.Dispose(); // otro programa o una ruta equivocada: se rechaza y se sigue esperando
            }
            _listener.Stop(); // una sola conexión por puente
            var ws = _client.GetStream();
            var srv = _server.GetStream();
            var a = PumpFromBrowserAsync(ws, srv);
            var b = PumpFromServerAsync(srv, ws);
            var first = await Task.WhenAny(a, b);
            var error = first.Exception?.GetBaseException();
            Close(error is null or EndOfStreamException or ObjectDisposedException || _cts.IsCancellationRequested ? null : Describe(error));
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            Close("El visor no se conectó al puente local.");
        }
        catch (Exception ex)
        {
            Close(_cts.IsCancellationRequested ? null : Describe(ex));
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        IOException { InnerException: SocketException se } => se.Message,
        _ => ex.Message,
    };

    // ------------------------------------------------------------------ handshake

    private async Task<bool> HandshakeAsync(NetworkStream s, CancellationToken ct)
    {
        var buf = new byte[8192];
        int len = 0;
        while (true)
        {
            if (len == buf.Length) return false;
            var n = await s.ReadAsync(buf.AsMemory(len), ct);
            if (n == 0) return false;
            len += n;
            if (len >= 4 && Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n")) break;
        }
        var text = Encoding.ASCII.GetString(buf, 0, len);
        var lines = text.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2 || first[0] != "GET" || first[1] != "/" + _token)
        {
            await WriteAsciiAsync(s, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
            return false;
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        // Sólo la página de Melon: un sitio web abierto en un navegador no puede usar el puente.
        if (!headers.TryGetValue("Origin", out var origin) || !string.Equals(origin, _origin, StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key) || key.Length == 0)
        {
            await WriteAsciiAsync(s, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
            return false;
        }
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid)));
        var sb = new StringBuilder("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n");
        sb.Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
        if (headers.TryGetValue("Sec-WebSocket-Protocol", out var protos)
            && protos.Split(',').Select(p => p.Trim()).Contains("binary"))
            sb.Append("Sec-WebSocket-Protocol: binary\r\n");
        sb.Append("\r\n");
        await WriteAsciiAsync(s, sb.ToString(), ct);
        return true;
    }

    private static Task WriteAsciiAsync(Stream s, string text, CancellationToken ct)
        => s.WriteAsync(Encoding.ASCII.GetBytes(text), ct).AsTask();

    // ------------------------------------------------------------------ datos

    private async Task PumpFromServerAsync(Stream server, Stream ws)
    {
        var buf = new byte[64 * 1024];
        while (true)
        {
            var n = await server.ReadAsync(buf, _cts.Token);
            if (n == 0) { await SendFrameAsync(ws, 0x8, ReadOnlyMemory<byte>.Empty); return; }
            Interlocked.Add(ref BytesFromServer, n);
            await SendFrameAsync(ws, 0x2, buf.AsMemory(0, n));
        }
    }

    private async Task PumpFromBrowserAsync(Stream ws, Stream server)
    {
        var header = new byte[14];
        var mask = new byte[4];
        var payload = new byte[64 * 1024];
        while (true)
        {
            await ReadExactAsync(ws, header.AsMemory(0, 2));
            int opcode = header[0] & 0x0F;
            bool masked = (header[1] & 0x80) != 0;
            long len = header[1] & 0x7F;
            if (len == 126) { await ReadExactAsync(ws, header.AsMemory(2, 2)); len = (header[2] << 8) | header[3]; }
            else if (len == 127)
            {
                await ReadExactAsync(ws, header.AsMemory(2, 8));
                len = 0;
                for (int i = 2; i < 10; i++) len = (len << 8) | header[i];
            }
            if (!masked) throw new IOException("El visor mandó un mensaje sin máscara.");
            if (len > 16 * 1024 * 1024) throw new IOException("Mensaje demasiado grande.");
            await ReadExactAsync(ws, mask.AsMemory());
            if (payload.Length < len) payload = new byte[len];
            await ReadExactAsync(ws, payload.AsMemory(0, (int)len));
            for (int i = 0; i < len; i++) payload[i] ^= mask[i & 3];

            switch (opcode)
            {
                case 0x0: // continuación
                case 0x1: // texto (noVNC no lo usa)
                case 0x2: // binario
                    if (len > 0)
                    {
                        await server.WriteAsync(payload.AsMemory(0, (int)len), _cts.Token);
                        Interlocked.Add(ref BytesToServer, len);
                    }
                    break;
                case 0x8: // cierre
                    await SendFrameAsync(ws, 0x8, ReadOnlyMemory<byte>.Empty);
                    return;
                case 0x9: // ping
                    await SendFrameAsync(ws, 0xA, payload.AsMemory(0, (int)len));
                    break;
            }
        }
    }

    private async Task SendFrameAsync(Stream ws, int opcode, ReadOnlyMemory<byte> data)
    {
        var header = new byte[10];
        int h;
        header[0] = (byte)(0x80 | opcode);
        if (data.Length < 126) { header[1] = (byte)data.Length; h = 2; }
        else if (data.Length <= 0xFFFF) { header[1] = 126; header[2] = (byte)(data.Length >> 8); header[3] = (byte)data.Length; h = 4; }
        else
        {
            header[1] = 127;
            long l = data.Length;
            for (int i = 9; i >= 2; i--) { header[i] = (byte)l; l >>= 8; }
            h = 10;
        }
        await _sendLock.WaitAsync(_cts.Token);
        try
        {
            await ws.WriteAsync(header.AsMemory(0, h), _cts.Token);
            if (data.Length > 0) await ws.WriteAsync(data, _cts.Token);
        }
        finally { _sendLock.Release(); }
    }

    private async Task ReadExactAsync(Stream s, Memory<byte> buf)
    {
        int read = 0;
        while (read < buf.Length)
        {
            var n = await s.ReadAsync(buf[read..], _cts.Token);
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
    }

    // ------------------------------------------------------------------ cierre

    private void Close(string? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _client?.Dispose(); } catch { }
        try { _server.Dispose(); } catch { }
        Closed?.Invoke(string.IsNullOrEmpty(reason) ? null : reason);
    }

    public void Dispose() => Close(null);
}
