using Melon.Ssh;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Melon.Files;

/// <summary>
/// Conexión SFTP aparte de la terminal (SSH.NET no comparte la sesión entre SshClient y
/// SftpClient), con las mismas credenciales. Todas las rutas son absolutas.
/// </summary>
public sealed class SftpSession : IDisposable
{
    private SftpClient? _client;

    public string Home { get; private set; } = "/";
    public bool IsConnected => _client?.IsConnected == true;

    private SftpClient Client => _client ?? throw new InvalidOperationException("SFTP no conectado.");

    public async Task ConnectAsync(SshConnectParams p, Func<HostKeyEventArgs, bool> verifyHostKey, CancellationToken ct = default)
    {
        Dispose();
        var client = new SftpClient(SshConnection.CreateConnectionInfo(p))
        {
            KeepAliveInterval = Ssh.SshConnection.KeepAlive,
            OperationTimeout = TimeSpan.FromSeconds(60),
        };
        client.HostKeyReceived += (_, e) => e.CanTrust = verifyHostKey(e);
        await client.ConnectAsync(ct).ConfigureAwait(false);
        _client = client;
        Home = client.WorkingDirectory;
    }

    /// <summary>Ruta canónica (resuelve ~, .., enlaces) y verifica que sea una carpeta.</summary>
    public Task<string> ResolveDirectoryAsync(string path) => Task.Run(() =>
    {
        if (path == "~" || path.StartsWith("~/")) path = Home + path[1..];
        Client.ChangeDirectory(path);
        return Client.WorkingDirectory;
    });

    // uid/gid → nombre, leídos de /etc/passwd y /etc/group (SFTP sólo da los números).
    private Dictionary<int, string>? _users, _groups;

    private string UserName(int id) => _users != null && _users.TryGetValue(id, out var n) ? n : id.ToString();
    private string GroupName(int id) => _groups != null && _groups.TryGetValue(id, out var n) ? n : id.ToString();

    private async Task LoadNamesAsync(CancellationToken ct)
    {
        if (_users != null) return;
        _users = await ReadIdFileAsync("/etc/passwd", ct).ConfigureAwait(false);
        _groups = await ReadIdFileAsync("/etc/group", ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<int, string>> ReadIdFileAsync(string path, CancellationToken ct)
    {
        var map = new Dictionary<int, string>();
        try
        {
            var text = await Task.Run(() => Client.ReadAllText(path), ct).ConfigureAwait(false);
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split(':');
                if (parts.Length >= 3 && int.TryParse(parts[2], out var id)) map.TryAdd(id, parts[0]);
            }
        }
        catch { /* sin permiso o no es Linux: se muestran los números */ }
        return map;
    }

    public async Task<List<RemoteItem>> ListAsync(string path, CancellationToken ct = default)
    {
        await LoadNamesAsync(ct).ConfigureAwait(false);
        var list = new List<RemoteItem>();
        await foreach (var f in Client.ListDirectoryAsync(path, ct).ConfigureAwait(false))
        {
            if (f.Name is "." or "..") continue;
            var item = RemoteItem.From(f, UserName(f.UserId), GroupName(f.GroupId));
            // Un enlace a carpeta se navega como carpeta.
            if (f.IsSymbolicLink)
            {
                try
                {
                    var target = await Client.GetAttributesAsync(f.FullName, ct).ConfigureAwait(false);
                    if (target.IsDirectory)
                        item = new RemoteItem
                        {
                            Name = item.Name, FullPath = item.FullPath, IsDirectory = true, IsLink = true,
                            Modified = item.Modified, Permissions = item.Permissions, Mode = item.Mode,
                            Owner = item.Owner, Group = item.Group,
                        };
                }
                catch (SftpPathNotFoundException) { /* enlace roto */ }
            }
            list.Add(item);
        }
        return list
            .OrderByDescending(i => i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(DateTime modified, long size)> StatAsync(string path, CancellationToken ct = default)
    {
        var a = await Client.GetAttributesAsync(path, ct).ConfigureAwait(false);
        return (a.LastWriteTimeUtc, a.Size);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => Client.ExistsAsync(path, ct);

    public async Task DownloadFileAsync(string remote, string local, Action<long>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        var tmp = local + ".melon-part";
        try
        {
            await using (var fs = File.Create(tmp))
            {
                await Client.DownloadFileAsync(remote, fs,
                    progress == null ? null : new Progress<DownloadFileProgressReport>(r => progress((long)r.TotalBytesDownloaded)),
                    ct).ConfigureAwait(false);
            }
            File.Move(tmp, local, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    public async Task UploadFileAsync(string local, string remote, Action<long>? progress, CancellationToken ct)
    {
        await using var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await Client.UploadFileAsync(fs, remote, canOverride: true,
            progress == null ? null : new Progress<UploadFileProgressReport>(r => progress((long)r.TotalBytesUploaded)),
            ct).ConfigureAwait(false);
    }

    /// <summary>Lista recursiva de archivos de una carpeta remota: (ruta remota, ruta relativa, tamaño).</summary>
    public async Task<List<(string remote, string relative, long size)>> EnumerateFilesAsync(string root, CancellationToken ct)
    {
        var result = new List<(string, string, long)>();
        var pending = new Stack<(string path, string rel)>();
        pending.Push((root, ""));
        while (pending.Count > 0)
        {
            var (dir, rel) = pending.Pop();
            await foreach (var f in Client.ListDirectoryAsync(dir, ct).ConfigureAwait(false))
            {
                if (f.Name is "." or "..") continue;
                var r = rel.Length == 0 ? f.Name : rel + "/" + f.Name;
                if (f.IsDirectory) pending.Push((f.FullName, r));
                else if (f.IsRegularFile) result.Add((f.FullName, r, f.Length));
                // enlaces simbólicos dentro de carpetas: se omiten (evita ciclos)
            }
        }
        return result;
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => Client.CreateDirectoryAsync(path, ct);

    /// <summary>Crea la carpeta y sus padres si no existen.</summary>
    public async Task EnsureDirectoryAsync(string path, CancellationToken ct)
    {
        if (await Client.ExistsAsync(path, ct).ConfigureAwait(false)) return;
        var parent = RemotePath.Parent(path);
        if (parent != path) await EnsureDirectoryAsync(parent, ct).ConfigureAwait(false);
        await Client.CreateDirectoryAsync(path, ct).ConfigureAwait(false);
    }

    public Task CreateEmptyFileAsync(string path) => Task.Run(() => { using var _ = Client.Create(path); });

    public Task RenameAsync(string from, string to, CancellationToken ct = default) => Client.RenameFileAsync(from, to, ct);

    /// <summary>chmod. <paramref name="mode"/> son los bits (0..0x1FF), p. ej. 0x1ED para 755.</summary>
    public Task ChmodAsync(string path, int mode) => Task.Run(() =>
    {
        // SSH.NET espera los dígitos octales escritos como número decimal (755, no 493).
        var digits = (short)(((mode >> 6) & 7) * 100 + ((mode >> 3) & 7) * 10 + (mode & 7));
        Client.ChangePermissions(path, digits);
    });

    /// <summary>Borra un archivo, enlace o carpeta (recursivo).</summary>
    public async Task DeleteAsync(string path, bool isDirectory, CancellationToken ct = default)
    {
        if (!isDirectory)
        {
            await Client.DeleteFileAsync(path, ct).ConfigureAwait(false);
            return;
        }
        await foreach (var f in Client.ListDirectoryAsync(path, ct).ConfigureAwait(false))
        {
            if (f.Name is "." or "..") continue;
            await DeleteAsync(f.FullName, f.IsDirectory && !f.IsSymbolicLink, ct).ConfigureAwait(false);
        }
        await Client.DeleteDirectoryAsync(path, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        var c = _client;
        _client = null;
        if (c == null) return;
        try { if (c.IsConnected) c.Disconnect(); } catch { }
        try { c.Dispose(); } catch { }
    }
}
