using System.IO;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Servidor VNC (RFB 3.8) mínimo para las pruebas: saludo, autenticación (ninguna, contraseña VNC con DES
/// como TightVNC/UltraVNC, o VeNCrypt Plain con usuario como TigerVNC), ServerInit y una pantalla de colores
/// en codificación Raw. Registra lo que manda el cliente (teclas, portapapeles, pedidos de pantalla).
/// </summary>
sealed class FakeVncServer : IDisposable
{
    public enum AuthMode { None, VncPassword, Plain, TlsOnly }

    public const int Width = 320, Height = 200;
    private readonly TcpListener _listener;
    private readonly AuthMode _mode;
    private readonly string _password;
    private readonly string _user;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public int Connections, AuthOk, AuthFailures, UpdateRequests, ClientInits;
    public bool? LastShared;
    public readonly List<uint> KeysDown = new();
    public string? CutText;
    public string? ServerCut { get; set; } = null;

    public FakeVncServer(AuthMode mode, string password = "", string user = "")
    {
        _mode = mode;
        _password = password;
        _user = user;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop();
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            Interlocked.Increment(ref Connections);
            _ = Task.Run(async () =>
            {
                using (c)
                {
                    try { await Serve(c.GetStream()); } catch { /* el cliente cortó */ }
                }
            });
        }
    }

    private async Task Serve(NetworkStream s)
    {
        var ct = _cts.Token;
        await s.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), ct);
        var version = await Read(s, 12, ct);
        if (!Encoding.ASCII.GetString(version).StartsWith("RFB 003.")) return;

        byte type = _mode switch { AuthMode.None => 1, AuthMode.VncPassword => 2, AuthMode.TlsOnly => 18, _ => 19 };
        await s.WriteAsync(new byte[] { 1, type }, ct);
        var chosen = (await Read(s, 1, ct))[0];
        if (chosen != type) return;

        bool ok = true;
        if (_mode == AuthMode.VncPassword)
        {
            var challenge = RandomNumberGenerator.GetBytes(16);
            await s.WriteAsync(challenge, ct);
            var response = await Read(s, 16, ct);
            ok = response.AsSpan().SequenceEqual(VncDes(_password, challenge));
        }
        else if (_mode == AuthMode.Plain)
        {
            await s.WriteAsync(new byte[] { 0, 2 }, ct);          // VeNCrypt 0.2
            await Read(s, 2, ct);
            await s.WriteAsync(new byte[] { 0 }, ct);             // versión aceptada
            await s.WriteAsync(new byte[] { 1, 0, 0, 1, 0 }, ct); // 1 subtipo: Plain (256)
            var sub = BinaryPrimitives.ReadUInt32BigEndian(await Read(s, 4, ct));
            if (sub != 256) return;
            var lens = await Read(s, 8, ct);
            int ul = (int)BinaryPrimitives.ReadUInt32BigEndian(lens), pl = (int)BinaryPrimitives.ReadUInt32BigEndian(lens.AsSpan(4));
            var user = Encoding.UTF8.GetString(await Read(s, ul, ct));
            var pass = Encoding.UTF8.GetString(await Read(s, pl, ct));
            ok = user == _user && pass == _password;
        }
        if (!ok)
        {
            Interlocked.Increment(ref AuthFailures);
            var reason = Encoding.UTF8.GetBytes("Authentication failed");
            var fail = new byte[8 + reason.Length];
            BinaryPrimitives.WriteUInt32BigEndian(fail, 1);
            BinaryPrimitives.WriteUInt32BigEndian(fail.AsSpan(4), (uint)reason.Length);
            reason.CopyTo(fail, 8);
            await s.WriteAsync(fail, ct);
            return;
        }
        await s.WriteAsync(new byte[4], ct); // SecurityResult OK
        Interlocked.Increment(ref AuthOk);

        LastShared = (await Read(s, 1, ct))[0] != 0;
        Interlocked.Increment(ref ClientInits);
        var name = Encoding.UTF8.GetBytes("Melon prueba");
        var init = new byte[24 + name.Length];
        BinaryPrimitives.WriteUInt16BigEndian(init, Width);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), Height);
        // formato: 32 bpp, profundidad 24, little endian, color verdadero, rojo<<16 verde<<8 azul
        new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 }.CopyTo(init, 4);
        BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), (uint)name.Length);
        name.CopyTo(init, 24);
        await s.WriteAsync(init, ct);

        int rs = 16, gs = 8, bs = 0;
        bool sentFull = false, sentCut = false;
        while (true)
        {
            var msg = (await Read(s, 1, ct))[0];
            switch (msg)
            {
                case 0: // SetPixelFormat
                    var pf = await Read(s, 19, ct);
                    rs = pf[3 + 10]; gs = pf[3 + 11]; bs = pf[3 + 12];
                    break;
                case 2: // SetEncodings
                    var h = await Read(s, 3, ct);
                    await Read(s, 4 * BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(1)), ct);
                    break;
                case 3: // FramebufferUpdateRequest
                    var req = await Read(s, 9, ct);
                    Interlocked.Increment(ref UpdateRequests);
                    bool incremental = req[0] != 0;
                    if (!incremental || !sentFull)
                    {
                        await s.WriteAsync(FullFrame(rs, gs, bs), ct);
                        sentFull = true;
                    }
                    else
                    {
                        await Task.Delay(150, ct);
                        await s.WriteAsync(new byte[] { 0, 0, 0, 0 }, ct); // actualización sin cambios
                    }
                    if (!sentCut && ServerCut is { } text)
                    {
                        sentCut = true;
                        var t = Encoding.Latin1.GetBytes(text);
                        var cut = new byte[8 + t.Length];
                        cut[0] = 3;
                        BinaryPrimitives.WriteUInt32BigEndian(cut.AsSpan(4), (uint)t.Length);
                        t.CopyTo(cut, 8);
                        await s.WriteAsync(cut, ct);
                    }
                    break;
                case 4: // KeyEvent
                    var k = await Read(s, 7, ct);
                    if (k[0] != 0) lock (KeysDown) KeysDown.Add(BinaryPrimitives.ReadUInt32BigEndian(k.AsSpan(3)));
                    break;
                case 5: // PointerEvent
                    await Read(s, 5, ct);
                    break;
                case 6: // ClientCutText
                    var c = await Read(s, 7, ct);
                    var len = BinaryPrimitives.ReadInt32BigEndian(c.AsSpan(3));
                    if (len < 0) { await Read(s, -len, ct); break; } // portapapeles extendido: se ignora
                    CutText = Encoding.Latin1.GetString(await Read(s, len, ct));
                    break;
                case 150: // EnableContinuousUpdates
                    await Read(s, 9, ct);
                    break;
                case 248: // ClientFence
                    var f = await Read(s, 8, ct);
                    await Read(s, f[7], ct);
                    break;
                case 251: // SetDesktopSize
                    var d = await Read(s, 7, ct);
                    await Read(s, 16 * d[5], ct);
                    break;
                default:
                    return; // mensaje desconocido: se corta (así se nota en la prueba)
            }
        }
    }

    /// <summary>Pantalla: mitad izquierda verde Melon, mitad derecha azul, con una franja clara arriba.</summary>
    private static byte[] FullFrame(int rs, int gs, int bs)
    {
        var buf = new byte[4 + 12 + Width * Height * 4];
        buf[0] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8), Width);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10), Height);
        // encoding 0 = Raw (ya está en cero)
        int o = 16;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++, o += 4)
            {
                (int r, int g, int b) = y < 24 ? (0xE6, 0xE6, 0xE6) : x < Width / 2 ? (0x7C, 0xC3, 0x6E) : (0x56, 0x9C, 0xD6);
                uint px = (uint)(r << rs | g << gs | b << bs);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o), px);
            }
        return buf;
    }

    /// <summary>Respuesta de la autenticación VNC: DES del desafío con la contraseña (8 bytes, bits invertidos).</summary>
    public static byte[] VncDes(string password, byte[] challenge)
    {
        var key = new byte[8];
        var p = Encoding.Latin1.GetBytes(password);
        for (int i = 0; i < 8 && i < p.Length; i++)
        {
            byte b = p[i], r = 0;
            for (int j = 0; j < 8; j++) if ((b & (1 << j)) != 0) r |= (byte)(0x80 >> j);
            key[i] = r;
        }
#pragma warning disable SYSLIB0021 // DES: es lo que usa el protocolo VNC
        using var des = DES.Create();
#pragma warning restore SYSLIB0021
        des.Key = key;
        return des.EncryptEcb(challenge, PaddingMode.None);
    }

    private static async Task<byte[]> Read(Stream s, int n, CancellationToken ct)
    {
        var buf = new byte[n];
        int read = 0;
        while (read < n)
        {
            var r = await s.ReadAsync(buf.AsMemory(read), ct);
            if (r == 0) throw new EndOfStreamException();
            read += r;
        }
        return buf;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }
}
