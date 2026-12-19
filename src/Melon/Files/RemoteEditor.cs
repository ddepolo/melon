using System.Diagnostics;
using System.Security.Cryptography;
using System.Windows.Threading;
using Melon.Services;

namespace Melon.Files;

/// <summary>
/// Edición de archivos remotos al estilo WinSCP: se baja una copia a una carpeta
/// temporal, se abre en el editor local y cada vez que se guarda se vuelve a subir.
/// Antes de subir se verifica que el archivo no haya cambiado en el servidor.
/// </summary>
public sealed class RemoteEditor : IDisposable
{
    private readonly Func<Task<SftpSession>> _getSession;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly string _root;

    /// <summary>Mensaje para el usuario (texto, es error).</summary>
    public event Action<string, bool>? Notify;

    /// <summary>El archivo cambió en el servidor desde que se abrió: ¿pisar igual? (se llama en el hilo de UI).</summary>
    public Func<string, bool>? ConfirmOverwrite { get; set; }

    public int OpenCount => _entries.Count;

    public RemoteEditor(Func<Task<SftpSession>> getSession, Dispatcher dispatcher)
    {
        _getSession = getSession;
        _dispatcher = dispatcher;
        _root = Path.Combine(AppPaths.LocalDir, "edit", Guid.NewGuid().ToString("N")[..8]);
    }

    public async Task OpenAsync(string remotePath, string? editor = null)
    {
        var session = await _getSession();
        if (_entries.Remove(remotePath, out var old)) old.Dispose();

        var name = RemotePath.FileName(remotePath);
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N")[..8]);
        var local = Path.Combine(dir, name);

        await session.DownloadFileAsync(remotePath, local, null, CancellationToken.None);
        var (mtime, size) = await session.StatAsync(remotePath);

        var entry = new Entry(remotePath, local)
        {
            RemoteModified = mtime,
            RemoteSize = size,
            LastHash = Hash(local),
        };
        entry.Watcher = new FileSystemWatcher(dir, name)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        // Los editores guardan de distintas formas: escribir en el lugar o renombrar un temporal.
        entry.Watcher.Changed += (_, _) => Schedule(entry);
        entry.Watcher.Created += (_, _) => Schedule(entry);
        entry.Watcher.Renamed += (_, e) => { if (e.Name == name) Schedule(entry); };
        _entries[remotePath] = entry;

        var exe = editor ?? AppSettings.Current.ResolveEditor();
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, ArgumentList = { local } });
        Notify?.Invoke($"Editando {name} con {AppSettings.EditorDisplayName(exe)}: al guardar se sube solo.", false);
    }

    private void Schedule(Entry e)
    {
        // Agrupar ráfagas de eventos del mismo guardado.
        e.Debounce?.Cancel();
        var cts = e.Debounce = new CancellationTokenSource();
        _ = Task.Delay(600, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _dispatcher.BeginInvoke(() => _ = UploadAsync(e));
        }, TaskScheduler.Default);
    }

    private async Task UploadAsync(Entry e)
    {
        if (e.Disposed || e.Uploading) { e.Pending = !e.Disposed; return; }
        e.Uploading = true;
        var name = RemotePath.FileName(e.RemotePath);
        try
        {
            string? hash = await Task.Run(() => TryHash(e.LocalPath));
            if (hash == null || hash == e.LastHash) return; // sin cambios reales (o archivo bloqueado)

            var session = await _getSession();
            var (mtime, size) = await session.StatAsync(e.RemotePath);
            if (mtime != e.RemoteModified || size != e.RemoteSize)
            {
                bool overwrite = ConfirmOverwrite?.Invoke(
                    $"\"{name}\" cambió en el servidor desde que lo abriste.\n\n¿Subir tu versión y pisar la del servidor?") == true;
                if (!overwrite)
                {
                    Notify?.Invoke($"No se subió {name}: cambió en el servidor.", true);
                    e.LastHash = hash; // no volver a preguntar hasta el próximo guardado
                    return;
                }
            }

            await session.UploadFileAsync(e.LocalPath, e.RemotePath, null, CancellationToken.None);
            (e.RemoteModified, e.RemoteSize) = await session.StatAsync(e.RemotePath);
            e.LastHash = hash;
            Notify?.Invoke($"✔ {name} subido ({DateTime.Now:HH:mm:ss})", false);
        }
        catch (Exception ex)
        {
            Notify?.Invoke($"Error al subir {name}: {ex.Message}", true);
        }
        finally
        {
            e.Uploading = false;
            if (e.Pending) { e.Pending = false; Schedule(e); }
        }
    }

    private static string? TryHash(string path)
    {
        for (int i = 0; i < 5; i++)
        {
            try { return Hash(path); }
            catch (IOException) { Thread.Sleep(150); } // el editor todavía lo tiene abierto
        }
        return null;
    }

    private static string Hash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    public void Dispose()
    {
        foreach (var e in _entries.Values) e.Dispose();
        _entries.Clear();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* algún editor lo tiene abierto */ }
    }

    private sealed class Entry(string remotePath, string localPath) : IDisposable
    {
        public string RemotePath { get; } = remotePath;
        public string LocalPath { get; } = localPath;
        public FileSystemWatcher? Watcher { get; set; }
        public CancellationTokenSource? Debounce { get; set; }
        public DateTime RemoteModified { get; set; }
        public long RemoteSize { get; set; }
        public string? LastHash { get; set; }
        public bool Uploading { get; set; }
        public bool Pending { get; set; }
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            Debounce?.Cancel();
            Watcher?.Dispose();
        }
    }
}
