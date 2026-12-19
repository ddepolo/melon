using System.Windows;
using System.Windows.Threading;
using Melon.Dialogs;
using Melon.Models;
using Melon.Services;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Melon.Ssh;

/// <summary>
/// Pide las credenciales de una sesión guardada <paramref name="node"/>; true = volver a preguntar
/// aunque haya una guardada (la anterior fue rechazada). Null = canceló.
/// </summary>
public delegate Task<SshConnectParams?> CredentialSource(SessionNode node, bool forcePrompt);

/// <summary>Verificación de claves de host contra known_hosts, preguntando en el hilo de UI.</summary>
public static class HostKeys
{
    /// <summary>Se llama desde el hilo de SSH.NET. host/port son los reales (no el 127.0.0.1 de un salto).</summary>
    public static bool Verify(string host, int port, HostKeyEventArgs e, Dispatcher dispatcher, Func<Window?> owner)
        => VerifyFingerprint(host, port, e.HostKeyName, "SHA256:" + e.FingerPrintSHA256, dispatcher, owner);

    /// <summary>Igual, con el tipo y la huella ya calculados (también para VNC con cifrado RSA-AES).</summary>
    public static bool VerifyFingerprint(string host, int port, string type, string fp, Dispatcher dispatcher, Func<Window?> owner)
    {
        var status = KnownHosts.Instance.Check(host, port, type, fp, out var known);
        if (status == HostKeyStatus.Match) return true;

        return dispatcher.Invoke(() =>
        {
            var w = owner();
            MessageBoxResult r;
            if (status == HostKeyStatus.Unknown)
            {
                r = Show(w,
                    $"Primera conexión a {host}:{port}.\n\nTipo de clave: {type}\nHuella: {fp}\n\n" +
                    "¿Confiar en este servidor y recordar su clave?",
                    "Servidor desconocido", MessageBoxButton.YesNo, MessageBoxImage.Question);
            }
            else
            {
                r = Show(w,
                    $"¡ATENCIÓN! La clave de {host}:{port} CAMBIÓ.\n\n" +
                    $"Guardada: {known}\nRecibida: {fp} ({type})\n\n" +
                    "Puede ser una reinstalación del servidor o un ataque (man-in-the-middle).\n" +
                    "¿Aceptar la clave nueva igualmente?",
                    "Clave de host distinta", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            }
            if (r != MessageBoxResult.Yes) return false;
            KnownHosts.Instance.Trust(host, port, type, fp);
            return true;
        });
    }

    internal static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton b,
        MessageBoxImage i, MessageBoxResult def = MessageBoxResult.Yes)
        => owner is { IsVisible: true }
            ? MessageBox.Show(owner, text, caption, b, i, def)
            : MessageBox.Show(text, caption, b, i, def);
}

/// <summary>
/// Credenciales de sesiones guardadas pedidas con diálogos (bastiones y túneles: no tienen terminal propia).
/// Lo tecleado se recuerda en memoria mientras Melon esté abierto, para reconectar sin volver a preguntar.
/// </summary>
public static class DialogCredentials
{
    private sealed record Typed(string? User, string? Password, string? Passphrase);
    private static readonly Dictionary<string, Typed> Memory = new();

    /// <summary>Llamar en el hilo de UI.</summary>
    public static CredentialSource Create(Dispatcher dispatcher, Func<Window?> owner) => (node, force) =>
        Task.FromResult(Ask(node, force, dispatcher, owner));

    public static void Remember(SessionNode node, SshConnectParams p)
        => Memory[node.Id] = new Typed(p.Username, p.Password, p.Passphrase);

    private static SshConnectParams? Ask(SessionNode node, bool force, Dispatcher dispatcher, Func<Window?> owner)
    {
        var w = owner();
        Memory.TryGetValue(node.Id, out var mem);
        if (force) mem = mem == null ? null : mem with { Password = null, Passphrase = null };

        var user = !string.IsNullOrWhiteSpace(node.Username) ? node.Username.Trim() : mem?.User;
        if (string.IsNullOrEmpty(user))
        {
            user = AskText(w, "Usuario", $"Usuario para {node.Name} ({node.Host}):");
            if (user == null) return null;
        }

        string? password = null, keyFile = null, passphrase = null;
        if (node.Auth == SshAuth.PrivateKey && (string.IsNullOrEmpty(node.KeyFile) || !File.Exists(node.KeyFile)))
        {
            if (!MissingKeyDialog.Resolve(w, node)) return null;
            SaveStore();
        }
        if (node.Auth == SshAuth.PrivateKey)
        {
            keyFile = node.KeyFile;
            if (string.IsNullOrEmpty(keyFile) || !File.Exists(keyFile))
                throw new InvalidOperationException($"No se encuentra el archivo de clave de {node.Name}: {keyFile}");
            passphrase = mem?.Passphrase ?? (force ? null : Secret.Unprotect(node.ProtectedPassphrase));
            if (passphrase == null && NeedsPassphrase(keyFile))
            {
                passphrase = PasswordDialog.Ask(w, "Passphrase de la clave",
                    $"Passphrase para {Path.GetFileName(keyFile)} ({node.Name})", out var save);
                if (passphrase == null) return null;
                if (save) { node.ProtectedPassphrase = Secret.Protect(passphrase); SaveStore(); }
            }
        }
        else
        {
            password = mem?.Password ?? (force ? null : Secret.Unprotect(node.ProtectedPassword));
            if (password == null)
            {
                password = PasswordDialog.Ask(w, "Contraseña", $"Contraseña para {user}@{node.Host} ({node.Name})", out var save);
                if (password == null) return null;
                if (save) { node.ProtectedPassword = Secret.Protect(password); SaveStore(); }
            }
        }

        var p = new SshConnectParams
        {
            Host = node.Host,
            Port = node.Port,
            Username = user,
            Password = password,
            KeyFile = keyFile,
            Passphrase = passphrase,
            // 2FA y otras preguntas del servidor: llegan desde el hilo de SSH.NET
            Prompt = (text, echo) => dispatcher.Invoke(() => echo
                ? AskText(owner(), node.Name, text)
                : PasswordDialog.Ask(owner(), node.Name, text, out _, allowSave: false)),
        };
        Remember(node, p);
        return p;
    }

    public static void Forget(SessionNode node) => Memory.Remove(node.Id);

    private static string? AskText(Window? owner, string title, string prompt)
        => owner is { IsVisible: true }
            ? InputDialog.Ask(owner, title, prompt)
            : InputDialog.Ask(null!, title, prompt);

    private static void SaveStore()
    {
        try { SessionStore.Main?.Save(); } catch { /* se vuelve a guardar en el próximo cambio */ }
    }

    private static bool NeedsPassphrase(string keyFile)
    {
        try { _ = new PrivateKeyFile(keyFile); return false; }
        catch (SshPassPhraseNullOrEmptyException) { return true; }
        catch { return true; }
    }
}

/// <summary>
/// Saltos por bastiones (como ProxyJump de OpenSSH): se conecta a cada salto y se abre un reenvío
/// local en 127.0.0.1 hacia el siguiente; la conexión final va a ese puerto. La clave de host de cada
/// equipo se verifica con su nombre real, no con 127.0.0.1.
/// </summary>
public sealed class JumpChain : IDisposable
{
    private readonly List<SshClient> _clients = new();
    private int _lost;

    /// <summary>Dónde conectarse para llegar al destino (127.0.0.1 y un puerto local).</summary>
    public string Host { get; private set; } = "";
    public int Port { get; private set; }

    /// <summary>Nombres de los saltos, en orden (para mostrar).</summary>
    public IReadOnlyList<string> Hops { get; private set; } = [];

    /// <summary>Se cortó algún salto (hilo de fondo).</summary>
    public event Action<string?>? Lost;

    public bool IsConnected => _lost == 0 && _clients.All(c => c.IsConnected);

    /// <summary>Saltos de <paramref name="target"/>, del primero al último. Lanza si falta alguno o hay un ciclo.</summary>
    public static List<SessionNode> Resolve(SessionNode target)
    {
        var hops = new List<SessionNode>();
        var seen = new HashSet<string> { target.Id };
        for (var id = target.JumpId; id != null;)
        {
            var hop = SessionStore.Main?.FindSession(id)
                ?? throw new InvalidOperationException("La sesión configurada para saltar ya no existe. Editá la sesión y elegí otra.");
            if (!seen.Add(hop.Id) || hops.Count >= 8)
                throw new InvalidOperationException("Los saltos forman un ciclo (una sesión salta por otra que salta por la primera).");
            if (!hop.IsSsh)
                throw new InvalidOperationException($"\"{hop.Name}\" no es una sesión SSH: sólo se puede saltar por un servidor SSH.");
            hops.Insert(0, hop);
            id = hop.JumpId;
        }
        return hops;
    }

    public static async Task<JumpChain> OpenAsync(SessionNode target, CredentialSource creds,
        Dispatcher dispatcher, Func<Window?> owner, Action<string>? status = null, CancellationToken ct = default)
    {
        var hops = Resolve(target);
        var chain = new JumpChain { Hops = hops.Select(h => h.Name).ToList() };
        try
        {
            string host = hops[0].Host;
            int port = hops[0].Port;
            for (int i = 0; i < hops.Count; i++)
            {
                var hop = hops[i];
                status?.Invoke($"Saltando por {hop.Name} ({hop.Host}:{hop.Port})…");
                var (client, _) = await ConnectClientAsync(hop, host, port, creds, dispatcher, owner, ct);
                chain._clients.Add(client);
                client.ErrorOccurred += (_, e) => chain.RaiseLost(e.Exception.Message);

                var next = i + 1 < hops.Count ? hops[i + 1] : target;
                var fwd = new ForwardedPortLocal("127.0.0.1", 0, next.Host, (uint)next.Port);
                client.AddForwardedPort(fwd);
                fwd.Start();
                if (fwd.BoundPort == 0) throw new InvalidOperationException("No se pudo abrir el puerto local del salto.");
                host = "127.0.0.1";
                port = (int)fwd.BoundPort;
            }
            chain.Host = host;
            chain.Port = port;
            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Conecta un SshClient a la sesión <paramref name="node"/> por host:port (puede ser el reenvío de un salto),
    /// reintentando la autenticación hasta 3 veces.
    /// </summary>
    public static async Task<(SshClient client, SshConnectParams p)> ConnectClientAsync(SessionNode node,
        string host, int port, CredentialSource creds, Dispatcher dispatcher, Func<Window?> owner, CancellationToken ct,
        SshConnectParams? known = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            var p = attempt == 1 && known != null ? known : await creds(node, attempt > 1)
                ?? throw new OperationCanceledException("Cancelado.");
            var client = new SshClient(SshConnection.CreateConnectionInfo(p.At(host, port)))
            {
                KeepAliveInterval = SshConnection.KeepAlive,
            };
            client.HostKeyReceived += (_, e) => e.CanTrust = HostKeys.Verify(node.Host, node.Port, e, dispatcher, owner);
            try
            {
                await client.ConnectAsync(ct);
                return (client, p);
            }
            catch (SshAuthenticationException) when (attempt < 3)
            {
                client.Dispose();
                DialogCredentials.Forget(node);
                if (node.Auth == SshAuth.PrivateKey && string.IsNullOrEmpty(p.Passphrase)) throw;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    private void RaiseLost(string? reason)
    {
        if (Interlocked.Exchange(ref _lost, 1) == 0) Lost?.Invoke(reason);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _lost, 1);
        // del último al primero: cada uno viaja por el anterior
        for (int i = _clients.Count - 1; i >= 0; i--)
        {
            var c = _clients[i];
            try { foreach (var f in c.ForwardedPorts.ToList()) { try { f.Stop(); } catch { } } } catch { }
            try { if (c.IsConnected) c.Disconnect(); } catch { }
            try { c.Dispose(); } catch { }
        }
        _clients.Clear();
    }
}
