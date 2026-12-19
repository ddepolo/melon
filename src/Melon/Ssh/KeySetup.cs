using System.Diagnostics;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Melon.Ssh;

/// <summary>Una clave privada de esta PC (con su .pub si existe).</summary>
public sealed record LocalKey(string Path, string Type, bool Encrypted)
{
    public string Display => $"{System.IO.Path.GetFileName(Path)} ({Type}{(Encrypted ? ", con passphrase" : "")})";
}

/// <summary>
/// Acceso con clave: crear la clave de esta PC, instalarla en el servidor (~/.ssh/authorized_keys)
/// y comprobar que se entra con ella. La instalación va por SFTP (no depende de la shell del servidor)
/// y sólo agrega al final del archivo: nunca lo reescribe, así no se pierden otras claves.
/// </summary>
public static class KeySetup
{
    public static string SshDir => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    /// <summary>ssh-keygen que trae Windows 10/11 (Cliente OpenSSH). Null si no está.</summary>
    public static string? KeygenPath
    {
        get
        {
            var p = System.IO.Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            return File.Exists(p) ? p : null;
        }
    }

    /// <summary>Claves privadas en %USERPROFILE%\.ssh con los nombres de siempre.</summary>
    public static List<LocalKey> FindKeys()
    {
        var list = new List<LocalKey>();
        if (!Directory.Exists(SshDir)) return list;
        string[] names = ["id_ed25519", "id_ecdsa", "id_rsa"];
        var files = names.Select(n => System.IO.Path.Combine(SshDir, n))
            .Concat(Directory.EnumerateFiles(SshDir, "id_*").Where(f => !f.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            if (!File.Exists(f)) continue;
            var type = KeyType(f);
            if (type == null) continue; // no es una clave que se pueda usar
            list.Add(new LocalKey(f, type, IsEncrypted(f)));
        }
        return list;
    }

    /// <summary>Tipo leído del .pub (o del nombre). Null si no parece una clave.</summary>
    private static string? KeyType(string privatePath)
    {
        try
        {
            var pub = privatePath + ".pub";
            if (File.Exists(pub))
            {
                var first = File.ReadAllText(pub).Trim().Split(' ')[0];
                return first switch
                {
                    "ssh-ed25519" => "ED25519",
                    "ssh-rsa" => "RSA",
                    var t when t.StartsWith("ecdsa-sha2-") => "ECDSA",
                    var t => t,
                };
            }
            var head = File.ReadLines(privatePath).FirstOrDefault() ?? "";
            return head.Contains("PRIVATE KEY") ? "clave" : null;
        }
        catch { return null; }
    }

    public static bool IsEncrypted(string path)
    {
        try { _ = new PrivateKeyFile(path); return false; }
        catch (SshPassPhraseNullOrEmptyException) { return true; }
        catch { return false; }
    }

    /// <summary>¿La passphrase abre la clave?</summary>
    public static bool CheckPassphrase(string path, string? passphrase)
    {
        try { _ = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(path) : new PrivateKeyFile(path, passphrase); return true; }
        catch { return false; }
    }

    /// <summary>Ruta libre para una clave nueva: id_ed25519, o id_ed25519_2, _3… si ya existe (nunca se pisa una clave).</summary>
    public static string NewKeyPath()
    {
        var p = System.IO.Path.Combine(SshDir, "id_ed25519");
        for (int i = 2; File.Exists(p) || File.Exists(p + ".pub"); i++) p = System.IO.Path.Combine(SshDir, $"id_ed25519_{i}");
        return p;
    }

    /// <summary>Crea una clave ED25519 con ssh-keygen. La passphrase puede ser vacía.</summary>
    public static async Task GenerateAsync(string path, string passphrase, string comment)
    {
        var keygen = KeygenPath ?? throw new InvalidOperationException(
            "No está ssh-keygen (Cliente OpenSSH de Windows). Se agrega en Configuración → Sistema → Características opcionales → «Cliente OpenSSH».");
        if (File.Exists(path) || File.Exists(path + ".pub")) throw new IOException("Ya existe una clave con ese nombre: " + path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var psi = new ProcessStartInfo(keygen)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        foreach (var a in new[] { "-t", "ed25519", "-a", "100", "-f", path, "-N", passphrase, "-C", comment, "-q" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close(); // nunca esperar una pregunta
        var err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0 || !File.Exists(path) || !File.Exists(path + ".pub"))
            throw new IOException("ssh-keygen no pudo crear la clave" + (string.IsNullOrWhiteSpace(err) ? "." : ": " + err.Trim()));
    }

    /// <summary>Línea de authorized_keys de la clave: "tipo base64 comentario" (del .pub o calculada de la privada).</summary>
    public static string PublicKeyLine(string privatePath, string? passphrase)
    {
        var pub = privatePath + ".pub";
        if (File.Exists(pub))
        {
            var line = File.ReadAllText(pub).Trim();
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2) return line;
        }
        var key = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(privatePath) : new PrivateKeyFile(privatePath, passphrase);
        var alg = key.HostKeyAlgorithms.First();
        return $"{alg.Name} {Convert.ToBase64String(alg.Data)} {Environment.UserName}@{Environment.MachineName}";
    }

    /// <summary>Parte que identifica la clave (el base64), para no instalarla dos veces.</summary>
    public static string Blob(string keyLine)
    {
        var parts = keyLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // con opciones adelante (from="…" ssh-ed25519 AAAA…) el blob es el que sigue al tipo
        for (int i = 0; i < parts.Length - 1; i++)
            if (parts[i].StartsWith("ssh-") || parts[i].StartsWith("ecdsa-") || parts[i].StartsWith("sk-"))
                return parts[i + 1];
        return parts.Length >= 2 ? parts[1] : keyLine.Trim();
    }

    /// <summary>
    /// Qué agregar a authorized_keys: null si la clave ya está. Agrega el salto de línea que falte al final
    /// del archivo y, si se pide, la restricción from="IP".
    /// </summary>
    public static string? TextToAppend(string? existing, string keyLine, string? fromIp)
    {
        var blob = Blob(keyLine);
        if (existing != null && existing.Split('\n').Any(l => !l.TrimStart().StartsWith('#') && l.Contains(blob))) return null;
        var line = string.IsNullOrWhiteSpace(fromIp) ? keyLine.Trim() : $"from=\"{fromIp.Trim()}\" {keyLine.Trim()}";
        var prefix = string.IsNullOrEmpty(existing) || existing.EndsWith('\n') ? "" : "\n";
        return prefix + line + "\n";
    }

    /// <summary>Sólo direcciones IP (o rangos con *), para no meter cualquier cosa en authorized_keys.</summary>
    public static bool IsValidFrom(string text) =>
        text.Split(',').All(p => System.Text.RegularExpressions.Regex.IsMatch(p.Trim(), @"^!?[0-9a-fA-F:.*?/]+$"));

    // ------------------------------------------------------------ servidor

    /// <summary>Archivos del servidor que necesita la instalación (SFTP en la app; uno en memoria en las pruebas).</summary>
    public interface IRemoteFiles
    {
        bool Exists(string path);
        string ReadAllText(string path);
        void AppendAllText(string path, string text);
        void CreateDirectory(string path);
        /// <summary>Permisos en octal escrito como decimal (700, 600).</summary>
        void Chmod(string path, short mode);
        /// <summary>Permisos actuales (bits) o null.</summary>
        int? Mode(string path);
    }

    public sealed record InstallResult(bool AlreadyThere, string? Warning);

    /// <summary>Agrega la clave a ~/.ssh/authorized_keys (crea la carpeta si falta) con permisos 700 / 600.</summary>
    public static InstallResult Install(IRemoteFiles fs, string keyLine, string? fromIp)
    {
        if (!fs.Exists(".ssh")) fs.CreateDirectory(".ssh");
        const string file = ".ssh/authorized_keys";
        var existing = fs.Exists(file) ? fs.ReadAllText(file) : null;
        var append = TextToAppend(existing, keyLine, fromIp);
        if (append != null) fs.AppendAllText(file, append);
        string? warning = null;
        try { fs.Chmod(".ssh", 700); fs.Chmod(file, 600); }
        catch (Exception ex) { warning = "No se pudieron ajustar los permisos de ~/.ssh: " + ex.Message; }
        // sshd (StrictModes) rechaza la clave si la carpeta del usuario la puede escribir otro
        if (fs.Mode(".") is int home && (home & 0b000_010_010) != 0)
            warning = (warning == null ? "" : warning + " ") +
                      "Tu carpeta de usuario en el servidor la pueden escribir otros (permisos de grupo u otros); sshd puede rechazar la clave por eso. Se arregla con: chmod go-w ~";
        return new InstallResult(append == null, warning);
    }

    private sealed class SftpFiles(SftpClient c) : IRemoteFiles
    {
        public bool Exists(string path) => c.Exists(path);
        public string ReadAllText(string path) => c.ReadAllText(path);
        public void AppendAllText(string path, string text) => c.AppendAllText(path, text);
        public void CreateDirectory(string path) => c.CreateDirectory(path);
        public void Chmod(string path, short mode) => c.ChangePermissions(path, mode);
        public int? Mode(string path)
        {
            try
            {
                var a = c.GetAttributes(path);
                int m = 0;
                if (a.GroupCanWrite) m |= 0b000_010_000;
                if (a.OthersCanWrite) m |= 0b000_000_010;
                return m;
            }
            catch { return null; }
        }
    }

    /// <summary>Se conecta (con las credenciales de la sesión) e instala la clave por SFTP.</summary>
    public static Task<InstallResult> InstallAsync(SshConnectParams p, Func<HostKeyEventArgs, bool> verifyHostKey, string keyLine, string? fromIp)
        => Task.Run(() =>
        {
            using var c = new SftpClient(SshConnection.CreateConnectionInfo(p));
            c.HostKeyReceived += (_, e) => e.CanTrust = verifyHostKey(e);
            c.Connect();
            return Install(new SftpFiles(c), keyLine, fromIp);
        });

    /// <summary>Entra sólo con la clave (sin contraseña). Null = funciona; si no, el motivo.</summary>
    public static Task<string?> TestLoginAsync(SshConnectParams p, Func<HostKeyEventArgs, bool> verifyHostKey, string keyPath, string? passphrase)
        => Task.Run(() =>
        {
            var only = new SshConnectParams { Host = p.Host, Port = p.Port, Username = p.Username, KeyFile = keyPath, Passphrase = passphrase };
            try
            {
                using var c = new SshClient(SshConnection.CreateConnectionInfo(only));
                c.HostKeyReceived += (_, e) => e.CanTrust = verifyHostKey(e);
                c.Connect();
                c.Disconnect();
                return (string?)null;
            }
            catch (SshAuthenticationException)
            {
                return "El servidor no aceptó la clave. Revisá que en /etc/ssh/sshd_config esté «PubkeyAuthentication yes» y que la carpeta de usuario y ~/.ssh no las pueda escribir otro.";
            }
            catch (Exception ex) { return ex.Message; }
        });

    /// <summary>IP con la que el servidor ve esta PC (variable SSH_CLIENT de la sesión), o null.</summary>
    public static Task<string?> RemoteSeenIpAsync(SshConnectParams p, Func<HostKeyEventArgs, bool> verifyHostKey)
        => Task.Run(() =>
        {
            try
            {
                using var c = new SshClient(SshConnection.CreateConnectionInfo(p));
                c.HostKeyReceived += (_, e) => e.CanTrust = verifyHostKey(e);
                c.Connect();
                var r = c.RunCommand("echo $SSH_CLIENT");
                var ip = r.Result.Trim().Split(' ').FirstOrDefault();
                return string.IsNullOrEmpty(ip) || !IsValidFrom(ip) ? null : ip;
            }
            catch { return null; }
        });
}
