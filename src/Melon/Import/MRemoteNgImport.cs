using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Melon.Models;
using Melon.Services;
using Microsoft.Win32;

namespace Melon.Import;

/// <summary>El archivo de mRemoteNG está protegido con una contraseña maestra propia (o la que se pasó es incorrecta).</summary>
public sealed class MasterPasswordException(bool wrong) : Exception(wrong ? "La contraseña maestra no es correcta." : "Hace falta la contraseña maestra.")
{
    /// <summary>true = se probó una contraseña y no era; false = todavía no se pasó ninguna.</summary>
    public bool Wrong { get; } = wrong;
}

/// <summary>
/// Conexiones de mRemoteNG: confCons.xml (instalado: %APPDATA%\mRemoteNG; portable: junto al .exe).
/// <code>
/// &lt;mrng:Connections EncryptionEngine="AES" BlockCipherMode="GCM" KdfIterations="10000" FullFileEncryption="false" Protected="…"&gt;
///   &lt;Node Type="Container" Name="Clientes"&gt;                 ← carpeta
///     &lt;Node Type="Connection" Protocol="SSH2" Hostname=… Port=… Username=… Password="(cifrada)" InheritUsername="true" …/&gt;
/// </code>
/// SSH1/SSH2, RDP (con sus opciones) y VNC se importan; Telnet, HTTP, etc. se omiten. Los campos con Inherit…="true"
/// se toman de la carpeta de arriba. Las contraseñas se descifran (AES-GCM con PBKDF2, o el AES-CBC de versiones viejas)
/// con la contraseña maestra; si no se cambió, mRemoteNG usa una fija ("mR3m") y no hace falta pedirla.
/// </summary>
public static class MRemoteNgImport
{
    /// <summary>Contraseña maestra que mRemoteNG usa cuando el usuario no puso una.</summary>
    public const string DefaultMasterPassword = "mR3m";

    public static IEnumerable<string> DefaultFiles()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(appData, "mRemoteNG", "confCons.xml"),
            Path.Combine(local, "mRemoteNG", "confCons.xml"),
        ];
        return candidates.Where(File.Exists);
    }

    /// <summary>Cuántas contraseñas se descifraron en la última lectura (para el resumen).</summary>
    public sealed class Result(ImportResult sessions, int passwords, bool customMaster)
    {
        public ImportResult Sessions { get; } = sessions;
        public int Passwords { get; } = passwords;
        /// <summary>El archivo usa una contraseña maestra propia (no la de fábrica).</summary>
        public bool CustomMaster { get; } = customMaster;
    }

    /// <param name="masterPassword">Null = probar con la de fábrica.</param>
    /// <exception cref="MasterPasswordException">Hace falta la contraseña maestra, o la pasada no es correcta.</exception>
    public static Result Read(string file, string? masterPassword = null)
    {
        var doc = XDocument.Load(file);
        var root = doc.Root ?? throw new InvalidDataException("El archivo está vacío.");
        if (root.Name.LocalName != "Connections") throw new InvalidDataException("No es un archivo de conexiones de mRemoteNG (confCons.xml).");

        var cipher = new Cipher(
            gcm: string.Equals((string?)root.Attribute("BlockCipherMode"), "GCM", StringComparison.OrdinalIgnoreCase),
            iterations: int.TryParse((string?)root.Attribute("KdfIterations"), out var it) && it > 0 ? it : 1000,
            password: masterPassword ?? DefaultMasterPassword);

        // "Protected" = "ThisIsNotProtected" o "ThisIsProtected" cifrado con la contraseña maestra: sirve para comprobarla.
        var check = (string?)root.Attribute("Protected");
        if (!string.IsNullOrEmpty(check) && cipher.TryDecrypt(check) == null)
            throw new MasterPasswordException(wrong: masterPassword != null);

        // Cifrado de archivo completo: el contenido del elemento raíz son los nodos, cifrados.
        IEnumerable<XElement> top = root.Elements();
        if (string.Equals((string?)root.Attribute("FullFileEncryption"), "true", StringComparison.OrdinalIgnoreCase))
        {
            var inner = cipher.TryDecrypt(root.Value.Trim()) ?? throw new MasterPasswordException(wrong: masterPassword != null);
            top = XElement.Parse("<r>" + inner + "</r>").Elements();
        }

        var result = new ImportResult();
        int passwords = 0;
        void Walk(IEnumerable<XElement> nodes, SessionNode folder)
        {
            foreach (var el in nodes.Where(e => e.Name.LocalName == "Node"))
            {
                var type = (string?)el.Attribute("Type") ?? "";
                var name = ((string?)el.Attribute("Name") ?? "").Trim();
                if (type.Equals("Container", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = SessionNode.NewFolder(name.Length > 0 ? name : "Carpeta");
                    sub.IsExpanded = false;
                    SessionStore.InsertSorted(folder, sub);
                    Walk(el.Elements(), sub);
                    if (sub.Children.Count == 0) folder.Children.Remove(sub);
                    continue;
                }
                if (!type.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                var node = ReadConnection(el, name, cipher, result, ref passwords);
                if (node != null) SessionStore.InsertSorted(folder, node);
            }
        }
        Walk(top, result.Root);
        return new Result(result, passwords, customMaster: masterPassword != null);
    }

    private static SessionNode? ReadConnection(XElement el, string name, Cipher cipher, ImportResult result, ref int passwords)
    {
        var protocol = (Get(el, "Protocol") ?? "").ToUpperInvariant();
        bool rdp = protocol == "RDP", vnc = protocol == "VNC";
        if (!rdp && !vnc && protocol is not ("SSH2" or "SSH1"))
        {
            result.Skip(protocol switch
            {
                "TELNET" => "Telnet", "RLOGIN" => "Rlogin", "RAW" => "Raw", "HTTP" or "HTTPS" => "Web",
                "ICA" => "Citrix", "POWERSHELL" => "PowerShell", "INTAPP" => "aplicación externa", _ => protocol.Length > 0 ? protocol : "otro tipo",
            });
            return null;
        }
        var host = (Get(el, "Hostname") ?? "").Trim();
        if (host.Length == 0) { result.Skip("sin host"); return null; }

        var node = rdp ? SessionNode.NewRdp() : vnc ? SessionNode.NewVnc() : SessionNode.NewSsh();
        node.Name = name.Length > 0 ? name : host;
        node.Host = host;
        node.Port = int.TryParse(Get(el, "Port"), out var port) && port is > 0 and < 65536 ? port : node.DefaultPort;

        var user = (Get(el, "Username") ?? "").Trim();
        var domain = (Get(el, "Domain") ?? "").Trim();
        if (rdp && domain.Length > 0 && user.Length > 0 && !user.Contains('\\') && !user.Contains('@')) user = domain + "\\" + user;
        node.Username = user;

        var notes = (Get(el, "Descr") ?? "").Trim();
        if (notes.Length > 0) node.Notes = notes;

        var encrypted = Get(el, "Password");
        if (!string.IsNullOrEmpty(encrypted) && cipher.TryDecrypt(encrypted) is { Length: > 0 } plain)
        {
            node.ProtectedPassword = Secret.Protect(plain);
            passwords++;
        }

        if (rdp) ReadRdpOptions(el, node.Rdp!);
        else if (vnc)
        {
            node.Vnc!.ViewOnly = string.Equals(Get(el, "VNCViewOnly"), "true", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(Get(el, "VNCSmartSizeMode"), "SmartSNo", StringComparison.OrdinalIgnoreCase)) node.Vnc.Scale = VncScale.Real;
        }
        else if (Get(el, "PuttySession") is { Length: > 0 } putty && putty != "Default Settings" && PuttyKeyFile(putty) is { } keyFile)
        {
            // mRemoteNG abre las SSH con PuTTY: si usa una sesión guardada con clave privada, se toma esa clave.
            node.Auth = SshAuth.PrivateKey;
            node.KeyFile = keyFile;
        }
        return node;
    }

    private static void ReadRdpOptions(XElement el, RdpOptions o)
    {
        var res = Get(el, "Resolution") ?? "FitToWindow";
        if (res.Equals("Fullscreen", StringComparison.OrdinalIgnoreCase)) o.Display = RdpDisplay.FullScreen;
        else if (res.StartsWith("Res", StringComparison.OrdinalIgnoreCase) && res[3..].Split('x') is [var w, var h]
                 && int.TryParse(w, out var wi) && int.TryParse(h, out var hi) && wi is >= 200 and <= 8192 && hi is >= 200 and <= 8192)
        {
            o.Display = RdpDisplay.Fixed;
            o.Width = wi;
            o.Height = hi;
        }
        else o.Display = RdpDisplay.Fit; // FitToWindow, SmartSize

        o.Clipboard = Bool(Get(el, "RedirectClipboard"), o.Clipboard);
        o.Printers = Bool(Get(el, "RedirectPrinters"), o.Printers);
        // Versiones nuevas: RedirectDiskDrives = None | Local | All | Custom; viejas: true/false.
        o.Drives = Get(el, "RedirectDiskDrives") is { } drives && !drives.Equals("false", StringComparison.OrdinalIgnoreCase)
                   && !drives.Equals("None", StringComparison.OrdinalIgnoreCase);
        o.Audio = (Get(el, "RedirectSound") ?? "") switch
        {
            "LeaveAtRemoteComputer" => RdpAudio.Remote,
            "DoNotPlay" => RdpAudio.None,
            _ => RdpAudio.Local, // BringToThisComputer
        };
        o.Admin = Bool(Get(el, "ConnectToConsole") ?? Get(el, "UseConsoleSession"), false);
    }

    /// <summary>Atributo del nodo; si tiene Inherit{nombre}="true", el de la carpeta de arriba (y así hasta la raíz).</summary>
    private static string? Get(XElement el, string attr)
    {
        for (var e = el; e != null && e.Name.LocalName == "Node"; e = e.Parent)
        {
            if (!string.Equals((string?)e.Attribute("Inherit" + attr), "true", StringComparison.OrdinalIgnoreCase))
                return (string?)e.Attribute(attr);
        }
        return null; // heredado de la configuración por defecto de mRemoteNG: no está en el archivo
    }

    private static bool Bool(string? v, bool fallback) =>
        v == null ? fallback : v.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static string? PuttyKeyFile(string session)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\SimonTatham\PuTTY\Sessions\" + Uri.EscapeDataString(session).Replace("%2F", "/"));
            var file = (k?.GetValue("PublicKeyFile") as string ?? "").Trim();
            return file.Length > 0 ? Environment.ExpandEnvironmentVariables(file) : null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------ cifrado de mRemoteNG

    /// <summary>
    /// Cifrado de mRemoteNG.
    /// GCM (1.76 en adelante): base64( sal[16] ‖ nonce[16] ‖ cifrado ‖ tag[16] ), clave = PBKDF2-HMAC-SHA1(contraseña, sal, iteraciones, 32 bytes),
    /// la sal va además como dato asociado. El nonce de 16 bytes no lo admite AesGcm de .NET (sólo 12), así que GCM se arma acá
    /// con AES por bloques + GHASH, como lo define la norma (NIST SP 800-38D).
    /// CBC (versiones viejas): base64( iv[16] ‖ cifrado ), clave = MD5(contraseña), relleno PKCS7.
    /// </summary>
    public sealed class Cipher(bool gcm, int iterations, string password)
    {
        public string? TryDecrypt(string base64)
        {
            try
            {
                var data = Convert.FromBase64String(base64);
                var plain = gcm ? DecryptGcm(data) : DecryptCbc(data);
                return plain == null ? null : Encoding.UTF8.GetString(plain);
            }
            catch (FormatException) { return null; }
            catch (CryptographicException) { return null; }
        }

        /// <summary>Lo inverso (para las pruebas: armar archivos como los de mRemoteNG).</summary>
        public string Encrypt(string text)
        {
            var plain = Encoding.UTF8.GetBytes(text);
            if (!gcm)
            {
                using var aes = Aes.Create();
                aes.Key = MD5.HashData(Encoding.UTF8.GetBytes(password));
                aes.GenerateIV();
                return Convert.ToBase64String([.. aes.IV, .. aes.EncryptCbc(plain, aes.IV, PaddingMode.PKCS7)]);
            }
            var salt = RandomNumberGenerator.GetBytes(16);
            var nonce = RandomNumberGenerator.GetBytes(16);
            using var g = new Gcm(Key(salt));
            var cipherText = g.Ctr(nonce, plain);
            var tag = g.Tag(nonce, salt, cipherText);
            return Convert.ToBase64String([.. salt, .. nonce, .. cipherText, .. tag]);
        }

        private byte[] Key(byte[] salt) =>
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA1, 32);

        private byte[]? DecryptGcm(byte[] data)
        {
            if (data.Length < 48) return null;
            var salt = data[..16];
            var nonce = data[16..32];
            var cipherText = data[32..^16];
            var tag = data[^16..];
            using var g = new Gcm(Key(salt));
            if (!CryptographicOperations.FixedTimeEquals(g.Tag(nonce, salt, cipherText), tag)) return null;
            return g.Ctr(nonce, cipherText);
        }

        private byte[]? DecryptCbc(byte[] data)
        {
            if (data.Length < 32 || data.Length % 16 != 0) return null;
            using var aes = Aes.Create();
            aes.Key = MD5.HashData(Encoding.UTF8.GetBytes(password));
            return aes.DecryptCbc(data[16..], data[..16], PaddingMode.PKCS7);
        }
    }

    /// <summary>AES-GCM con nonce de cualquier largo (NIST SP 800-38D), sobre AES por bloques.</summary>
    private sealed class Gcm : IDisposable
    {
        private readonly Aes _aes = Aes.Create();
        private readonly ulong _hHi, _hLo;

        public Gcm(byte[] key)
        {
            _aes.Key = key;
            var h = Block(new byte[16]);
            _hHi = BinaryPrimitives.ReadUInt64BigEndian(h);
            _hLo = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8));
        }

        public void Dispose() => _aes.Dispose();

        private byte[] Block(byte[] b) => _aes.EncryptEcb(b, PaddingMode.None);

        /// <summary>J0: con nonce de 12 bytes es nonce ‖ 0001; con otro largo, GHASH(nonce).</summary>
        private byte[] J0(byte[] nonce)
        {
            if (nonce.Length == 12) return [.. nonce, 0, 0, 0, 1];
            return GHash([], nonce);
        }

        /// <summary>Cifra o descifra (es lo mismo): contador desde inc32(J0).</summary>
        public byte[] Ctr(byte[] nonce, byte[] input)
        {
            var counter = J0(nonce);
            var output = new byte[input.Length];
            for (int off = 0; off < input.Length; off += 16)
            {
                Inc32(counter);
                var ks = Block(counter);
                for (int i = 0; i < 16 && off + i < input.Length; i++) output[off + i] = (byte)(input[off + i] ^ ks[i]);
            }
            return output;
        }

        public byte[] Tag(byte[] nonce, byte[] aad, byte[] cipherText)
        {
            var s = GHash(aad, cipherText);
            var e = Block(J0(nonce));
            for (int i = 0; i < 16; i++) s[i] ^= e[i];
            return s;
        }

        private static void Inc32(byte[] c)
        {
            var n = BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(12)) + 1;
            BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(12), n);
        }

        /// <summary>GHASH(A, C) con los largos en bits al final.</summary>
        private byte[] GHash(byte[] a, byte[] c)
        {
            ulong yHi = 0, yLo = 0;
            void Absorb(ReadOnlySpan<byte> data)
            {
                Span<byte> block = stackalloc byte[16];
                for (int off = 0; off < data.Length; off += 16)
                {
                    block.Clear();
                    data.Slice(off, Math.Min(16, data.Length - off)).CopyTo(block);
                    yHi ^= BinaryPrimitives.ReadUInt64BigEndian(block);
                    yLo ^= BinaryPrimitives.ReadUInt64BigEndian(block[8..]);
                    (yHi, yLo) = Mul(yHi, yLo);
                }
            }
            Absorb(a);
            Absorb(c);
            yHi ^= (ulong)a.Length * 8;
            yLo ^= (ulong)c.Length * 8;
            (yHi, yLo) = Mul(yHi, yLo);
            var r = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(r, yHi);
            BinaryPrimitives.WriteUInt64BigEndian(r.AsSpan(8), yLo);
            return r;
        }

        /// <summary>Producto en GF(2^128) por H (convención de bits invertida de GCM).</summary>
        private (ulong, ulong) Mul(ulong xHi, ulong xLo)
        {
            ulong zHi = 0, zLo = 0, vHi = _hHi, vLo = _hLo;
            for (int i = 0; i < 128; i++)
            {
                var bit = i < 64 ? (xHi >> (63 - i)) & 1 : (xLo >> (127 - i)) & 1;
                if (bit != 0) { zHi ^= vHi; zLo ^= vLo; }
                var lsb = vLo & 1;
                vLo = (vLo >> 1) | (vHi << 63);
                vHi >>= 1;
                if (lsb != 0) vHi ^= 0xE100000000000000UL;
            }
            return (zHi, zLo);
        }
    }
}
