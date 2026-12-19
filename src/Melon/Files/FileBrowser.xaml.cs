using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Melon.Dialogs;
using Melon.Services;
using Microsoft.Win32;

namespace Melon.Files;

/// <summary>
/// Explorador SFTP de una pestaña: navegar, subir (también arrastrando desde el Explorador),
/// descargar, editar con el editor local (se sube al guardar), renombrar, borrar y permisos.
/// </summary>
public partial class FileBrowser : UserControl, IDisposable
{
    private readonly Func<Task<SftpSession>> _getSession;
    private readonly RemoteEditor _editor;
    private readonly ObservableCollection<TransferItem> _transfers = new();
    private readonly SemaphoreSlim _transferLock = new(1, 1);
    private List<RemoteItem> _items = new();
    private string? _path;
    private bool _loading;
    private bool _disposed;
    private bool _init = true;
    private static bool _cleaned; // temporales de arrastres anteriores
    private readonly ListDragSource _drag;

    /// <summary>Cambió la vista doble o se ocultó/mostró la terminal: el contenedor ajusta anchos.</summary>
    public event Action? LayoutChanged;

    public bool IsDual => DualToggle.IsChecked == true;
    public bool IsExpanded => ExpandToggle.IsChecked == true;

    public FileBrowser(Func<Task<SftpSession>> getSession)
    {
        InitializeComponent();
        _getSession = getSession;
        TransferList.ItemsSource = _transfers;
        HiddenToggle.IsChecked = AppSettings.Current.ShowHiddenFiles;
        DualToggle.IsChecked = AppSettings.Current.FilesDualMode;
        FollowToggle.IsChecked = AppSettings.Current.FollowTerminal;
        IsVisibleChanged += (_, _) =>
        {
            var cwd = Follow && IsVisible ? GetTerminalCwd?.Invoke() : null;
            if (cwd != null && cwd != _followed && _path != null) { _followed = cwd; _ = NavigateAsync(cwd, quiet: true); }
        };
        Local.ShowHidden = AppSettings.Current.ShowHiddenFiles;
        Local.Upload = paths => _path == null ? Task.CompletedTask : UploadAsync(paths, _path);
        Local.Download = DownloadAsync;
        Local.Status += (msg, error) => SetStatus(msg, error);
        _drag = new ListDragSource(List, CreateDragData);
        if (!_cleaned) { _cleaned = true; Task.Run(RemoteDragData.CleanupOld); }
        ApplyDual();
        _init = false;

        _editor = new RemoteEditor(getSession, Dispatcher);
        _editor.Notify += (msg, error) => Dispatcher.BeginInvoke(() => SetStatus(msg, error));
        _editor.ConfirmOverwrite = text => MessageBox.Show(Owner, text, "Archivo modificado en el servidor",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private Window? Owner => Window.GetWindow(this);

    /// <summary>Se mostró el panel (o se reconectó): cargar si hace falta.</summary>
    public async Task ActivateAsync()
    {
        if (_loading) return;
        var cwd = Follow ? GetTerminalCwd?.Invoke() : null;
        if (cwd != null && cwd != _followed) { _followed = cwd; await NavigateAsync(cwd, quiet: _items.Count > 0); }
        else if (_items.Count == 0) await NavigateAsync(_path ?? "~");
    }

    // ------------------------------------------------- seguir a la terminal

    /// <summary>Carpeta actual de la terminal (null si la shell no la informa).</summary>
    public Func<string?>? GetTerminalCwd { get; set; }

    /// <summary>Hace "cd" en la terminal.</summary>
    public Action<string>? SendCd { get; set; }

    private bool Follow => FollowToggle.IsChecked == true;
    private string? _followed; // última carpeta de la terminal a la que fue el panel

    /// <summary>La terminal cambió de carpeta.</summary>
    public void OnTerminalCwd(string path)
    {
        if (!Follow || !IsVisible || path == _followed) return; // oculto: se sigue al volver a mostrarse
        _followed = path;
        _ = NavigateAsync(path, quiet: true);
    }

    private void Follow_Changed(object sender, RoutedEventArgs e)
    {
        if (_init) return;
        AppSettings.Current.FollowTerminal = Follow;
        AppSettings.Current.Save();
        if (!Follow) return;
        var cwd = GetTerminalCwd?.Invoke();
        if (cwd == null)
            SetStatus("La terminal todavía no informó su carpeta. Se va a seguir en el próximo cd (si la shell la informa).", false);
        else if (!_loading) { _followed = cwd; _ = NavigateAsync(cwd, quiet: true); }
    }

    /// <summary>La terminal se desconectó: la conexión SFTP se rehace en la próxima acción.</summary>
    public void OnDisconnected()
    {
        if (_items.Count == 0) ShowOverlay("La terminal no está conectada.\nLos archivos del servidor aparecen al conectarse.", retry: false);
        SetStatus("Sin conexión. Se reconecta en la próxima acción.", false);
    }

    // ================================================================ navegación

    /// <param name="quiet">Si falla, no mostrar error (navegación automática al seguir a la terminal).</param>
    public async Task NavigateAsync(string path, bool quiet = false)
    {
        if (_disposed) return;
        _loading = true;
        if (_items.Count == 0) ShowOverlay("Conectando por SFTP…", retry: false);
        try
        {
            var s = await _getSession();
            var resolved = await s.ResolveDirectoryAsync(path);
            var items = await s.ListAsync(resolved);
            _path = resolved;
            _items = items;
            PathBox.Text = resolved;
            Populate();
            Overlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (_items.Count == 0) ShowOverlay("No se pudo abrir SFTP:\n" + ex.Message, retry: true);
            else if (!quiet) SetStatus($"No se pudo abrir {path}: {ex.Message}", true);
            PathBox.Text = _path ?? "";
        }
        finally { _loading = false; }
    }

    private void Populate(string? select = null)
    {
        var show = _items.Where(i => HiddenToggle.IsChecked == true || !i.IsHidden).ToList();
        if (_path != null && _path != "/") show.Insert(0, RemoteItem.Parent(_path));
        List.ItemsSource = show;
        if (select != null) List.SelectedItem = show.FirstOrDefault(i => i.Name == select);
        int dirs = _items.Count(i => i.IsDirectory), files = _items.Count - dirs;
        SetStatus($"{dirs} carpeta(s), {files} archivo(s)", false);
    }

    private Task RefreshAsync() => NavigateAsync(_path ?? "~");

    private void ShowOverlay(string text, bool retry)
    {
        Overlay.Visibility = Visibility.Visible;
        OverlayText.Text = text;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string text, bool error, string? openFolder = null)
    {
        StatusText.Inlines.Clear();
        StatusText.Inlines.Add(new Run(text));
        StatusText.Foreground = error ? Brushes.IndianRed : (Brush)FindResource("FgDim");
        if (openFolder != null)
        {
            var link = new Hyperlink(new Run("Abrir carpeta")) { Foreground = (Brush)FindResource("Accent") };
            link.Click += (_, _) => Process.Start(new ProcessStartInfo(openFolder) { UseShellExecute = true });
            StatusText.Inlines.Add(new Run("  "));
            StatusText.Inlines.Add(link);
        }
    }

    private RemoteItem? Current => List.SelectedItem as RemoteItem;

    private List<RemoteItem> Selection => List.SelectedItems.Cast<RemoteItem>().Where(i => !i.IsParent).ToList();

    private async Task OpenItemAsync(RemoteItem item)
    {
        if (item.IsDirectory) await NavigateAsync(item.FullPath);
        else await EditAsync(item, null);
    }

    // =================================================================== edición

    private async Task EditAsync(RemoteItem item, string? editor)
    {
        if (item.Size > 20 * 1024 * 1024 &&
            MessageBox.Show(Owner, $"{item.Name} pesa {item.SizeText}. ¿Abrirlo igual en el editor?", "Editar",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            SetStatus($"Abriendo {item.Name}…", false);
            await _editor.OpenAsync(item.FullPath, editor);
        }
        catch (Exception ex) { SetStatus($"No se pudo abrir {item.Name}: {ex.Message}", true); }
    }

    private async Task EditWithAsync(RemoteItem item)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Elegí el editor",
            Filter = "Programas|*.exe|Todos los archivos|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        if (dlg.ShowDialog(Owner) != true) return;
        if (MessageBox.Show(Owner, $"¿Usar {Path.GetFileName(dlg.FileName)} siempre para editar?", "Editor",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            AppSettings.Current.EditorPath = dlg.FileName;
            AppSettings.Current.Save();
        }
        await EditAsync(item, dlg.FileName);
    }

    // ============================================================ transferencias

    private async Task<bool> RunTransferAsync(TransferItem t, Func<TransferItem, CancellationToken, Task<string>> work)
    {
        _transfers.Add(t);
        await _transferLock.WaitAsync();
        try
        {
            t.Begin();
            var done = await work(t, t.Cts.Token);
            t.Complete(done);
            _ = RemoveLaterAsync(t, 4000);
            return true;
        }
        catch (OperationCanceledException) { t.Fail("Cancelado."); _ = RemoveLaterAsync(t, 4000); return false; }
        catch (Exception ex) { t.Fail("Error: " + ex.Message); return false; }
        finally { _transferLock.Release(); }
    }

    private async Task RemoveLaterAsync(TransferItem t, int ms)
    {
        await Task.Delay(ms);
        _transfers.Remove(t);
    }

    private void CancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TransferItem t) t.Cts.Cancel();
    }

    /// <summary>Sube archivos y carpetas locales a una carpeta remota.</summary>
    public async Task UploadAsync(IReadOnlyList<string> localPaths, string remoteDir)
    {
        if (localPaths.Count == 0) return;

        // Conflictos: sólo se revisan los nombres de primer nivel.
        if (remoteDir == _path)
        {
            var existing = localPaths.Select(Path.GetFileName).Where(n => _items.Any(i => i.Name == n)).ToList();
            if (existing.Count > 0)
            {
                var r = MessageBox.Show(Owner,
                    $"Ya existen en el servidor: {string.Join(", ", existing.Take(5))}{(existing.Count > 5 ? "…" : "")}\n\n" +
                    "Sí = reemplazar   ·   No = omitir los que existen",
                    "Subir", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (r == MessageBoxResult.Cancel) return;
                if (r == MessageBoxResult.No)
                    localPaths = localPaths.Where(p => !existing.Contains(Path.GetFileName(p))).ToList();
            }
        }

        // Plan: (local, remoto, tamaño) + carpetas a crear
        var files = new List<(string local, string remote, long size)>();
        var dirs = new List<string>();
        foreach (var p in localPaths)
        {
            var name = Path.GetFileName(p.TrimEnd('\\'));
            if (Directory.Exists(p))
            {
                var rootRemote = RemotePath.Combine(remoteDir, name);
                dirs.Add(rootRemote);
                foreach (var d in Directory.EnumerateDirectories(p, "*", SearchOption.AllDirectories))
                    dirs.Add(RemotePath.Combine(rootRemote, Path.GetRelativePath(p, d).Replace('\\', '/')));
                foreach (var f in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                    files.Add((f, RemotePath.Combine(rootRemote, Path.GetRelativePath(p, f).Replace('\\', '/')), new FileInfo(f).Length));
            }
            else if (File.Exists(p))
            {
                files.Add((p, RemotePath.Combine(remoteDir, name), new FileInfo(p).Length));
            }
        }
        if (files.Count == 0 && dirs.Count == 0) return;

        var t = new TransferItem
        {
            Title = files.Count == 1 && dirs.Count == 0 ? $"↑ {Path.GetFileName(files[0].local)}" : $"↑ {files.Count} archivo(s)",
            Total = files.Sum(f => f.size),
        };
        await RunTransferAsync(t, async (t, ct) =>
        {
            var s = await _getSession();
            foreach (var d in dirs) await s.EnsureDirectoryAsync(d, ct);
            long before = 0;
            foreach (var (local, remote, size) in files)
            {
                ct.ThrowIfCancellationRequested();
                t.Title = $"↑ {Path.GetFileName(local)}" + (files.Count > 1 ? $"  ({files.IndexOf((local, remote, size)) + 1}/{files.Count})" : "");
                var b = before;
                await s.UploadFileAsync(local, remote, done => t.Report(b + done), ct);
                before += size;
                t.Report(before);
            }
            return $"Subido: {files.Count} archivo(s), {RemoteItem.FormatSize(before)}";
        });
        if (remoteDir == _path) await RefreshAsync();
    }

    /// <summary>Descarga archivos y carpetas remotas a una carpeta local.</summary>
    /// <returns>true si se descargó todo.</returns>
    public async Task<bool> DownloadAsync(IReadOnlyList<RemoteItem> items, string localDir) => await DownloadAsync(items, localDir, announce: true);

    public async Task<bool> DownloadAsync(IReadOnlyList<RemoteItem> items, string localDir, bool announce)
    {
        if (items.Count == 0) return false;
        var existing = items.Where(i => File.Exists(Path.Combine(localDir, i.Name)) || Directory.Exists(Path.Combine(localDir, i.Name)))
                            .Select(i => i.Name).ToList();
        if (existing.Count > 0)
        {
            var r = MessageBox.Show(Owner,
                $"Ya existen en {localDir}: {string.Join(", ", existing.Take(5))}{(existing.Count > 5 ? "…" : "")}\n\n" +
                "Sí = reemplazar   ·   No = omitir los que existen",
                "Descargar", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return false;
            if (r == MessageBoxResult.No) items = items.Where(i => !existing.Contains(i.Name)).ToList();
            if (items.Count == 0) return false;
        }

        var t = new TransferItem { Title = items.Count == 1 ? $"↓ {items[0].Name}" : $"↓ {items.Count} elemento(s)" };
        var ok = await RunTransferAsync(t, async (t, ct) =>
        {
            var s = await _getSession();
            var files = new List<(string remote, string local, long size)>();
            foreach (var i in items)
            {
                if (i.IsDirectory)
                {
                    var baseLocal = Path.Combine(localDir, i.Name);
                    Directory.CreateDirectory(baseLocal);
                    foreach (var (remote, rel, size) in await s.EnumerateFilesAsync(i.FullPath, ct))
                        files.Add((remote, Path.Combine(baseLocal, rel.Replace('/', Path.DirectorySeparatorChar)), size));
                }
                else files.Add((i.FullPath, Path.Combine(localDir, i.Name), i.Size));
            }
            t.Total = files.Sum(f => f.size);
            long before = 0;
            int n = 0;
            foreach (var (remote, local, size) in files)
            {
                ct.ThrowIfCancellationRequested();
                n++;
                t.Title = $"↓ {RemotePath.FileName(remote)}" + (files.Count > 1 ? $"  ({n}/{files.Count})" : "");
                var b = before;
                await s.DownloadFileAsync(remote, local, done => t.Report(b + done), ct);
                before += size;
                t.Report(before);
            }
            return $"Descargado: {files.Count} archivo(s), {RemoteItem.FormatSize(before)}";
        });
        if (ok && announce) SetStatus($"Descargado en {localDir}", false, openFolder: localDir);
        if (IsDual && Local.CurrentPath != null &&
            string.Equals(Path.GetFullPath(localDir).TrimEnd('\\'), Local.CurrentPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            Local.Refresh();
        return ok;
    }

    private static string DefaultDownloadFolder()
    {
        var configured = AppSettings.Current.DownloadFolder;
        if (!string.IsNullOrEmpty(configured) && Directory.Exists(configured)) return configured;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private async Task DownloadToAsync(IReadOnlyList<RemoteItem> items)
    {
        var dlg = new OpenFolderDialog { Title = "Descargar en…", InitialDirectory = DefaultDownloadFolder() };
        if (dlg.ShowDialog(Owner) != true) return;
        await DownloadAsync(items, dlg.FolderName);
    }

    // ================================================================= acciones

    private async Task NewFolderAsync()
    {
        if (_path == null) return;
        var name = InputDialog.Ask(Owner!, "Nueva carpeta", "Nombre de la carpeta:");
        if (name == null) return;
        await DoAsync(async s => await s.CreateDirectoryAsync(RemotePath.Combine(_path, name)), select: name);
    }

    private async Task NewFileAsync()
    {
        if (_path == null) return;
        var name = InputDialog.Ask(Owner!, "Nuevo archivo", "Nombre del archivo:");
        if (name == null) return;
        var full = RemotePath.Combine(_path, name);
        await DoAsync(async s => await s.CreateEmptyFileAsync(full), select: name);
        var created = _items.FirstOrDefault(i => i.Name == name);
        if (created != null) await EditAsync(created, null);
    }

    private async Task RenameAsync(RemoteItem item)
    {
        var name = InputDialog.Ask(Owner!, "Renombrar", "Nuevo nombre:", item.Name);
        if (name == null || name == item.Name || _path == null) return;
        await DoAsync(async s => await s.RenameAsync(item.FullPath, RemotePath.Combine(_path, name)), select: name);
    }

    private async Task DeleteAsync(List<RemoteItem> items)
    {
        if (items.Count == 0) return;
        var text = items.Count == 1
            ? $"¿Eliminar {(items[0].IsDirectory ? "la carpeta" : "el archivo")} \"{items[0].Name}\"{(items[0].IsDirectory ? " con todo su contenido" : "")}?"
            : $"¿Eliminar {items.Count} elementos? Las carpetas se borran con todo su contenido.";
        if (MessageBox.Show(Owner, text + "\n\nEsto no se puede deshacer.", "Eliminar en el servidor",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await DoAsync(async s =>
        {
            foreach (var i in items) await s.DeleteAsync(i.FullPath, i.IsDirectory && !i.IsLink);
        });
    }

    private async Task ChmodAsync(RemoteItem item)
    {
        var current = Convert.ToString(item.Mode, 8).PadLeft(3, '0');
        var text = InputDialog.Ask(Owner!, "Permisos", $"Permisos de {item.Name} en octal (p. ej. 644, 755):", current);
        if (text == null) return;
        try
        {
            var t = text.Trim();
            if (t.Length != 3 || t.Any(c => c is < '0' or > '7')) throw new FormatException();
            var mode = Convert.ToInt32(t, 8);
            await DoAsync(async s => await s.ChmodAsync(item.FullPath, mode), select: item.Name);
        }
        catch (FormatException) { SetStatus("Permisos inválidos: usá 3 dígitos del 0 al 7, por ejemplo 644 o 755.", true); }
    }

    /// <summary>Ejecuta una operación, muestra el error si falla y refresca.</summary>
    private async Task DoAsync(Func<SftpSession, Task> op, string? select = null)
    {
        try
        {
            await op(await _getSession());
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message, true);
            return;
        }
        await RefreshAsync();
        if (select != null) List.SelectedItem = (List.ItemsSource as IEnumerable<RemoteItem>)?.FirstOrDefault(i => i.Name == select);
    }

    // =================================================================== eventos

    private async void Up_Click(object sender, RoutedEventArgs e) { if (_path != null) await NavigateAsync(RemotePath.Parent(_path)); }
    private async void Home_Click(object sender, RoutedEventArgs e) => await NavigateAsync("~");
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void Retry_Click(object sender, RoutedEventArgs e) => await NavigateAsync(_path ?? "~");
    private async void NewFolder_Click(object sender, RoutedEventArgs e) => await NewFolderAsync();

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (_path == null) return;
        var dlg = new OpenFileDialog { Title = $"Subir a {_path}", Multiselect = true };
        if (dlg.ShowDialog(Owner) == true) await UploadAsync(dlg.FileNames, _path);
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selection;
        if (sel.Count == 0) { SetStatus("Seleccioná archivos o carpetas para descargar.", false); return; }
        await DownloadAsync(sel, DownloadTarget);
    }

    /// <summary>En vista doble se descarga a la carpeta del panel local; si no, a Descargas.</summary>
    private string DownloadTarget => IsDual && Local.CurrentPath != null ? Local.CurrentPath : DefaultDownloadFolder();

    private void Hidden_Changed(object sender, RoutedEventArgs e)
    {
        if (_init) return;
        AppSettings.Current.ShowHiddenFiles = HiddenToggle.IsChecked == true;
        AppSettings.Current.Save();
        Local.ShowHidden = HiddenToggle.IsChecked == true;
        if (_path != null) Populate();
    }

    // ---------- vista doble (local | remoto)

    private void Dual_Changed(object sender, RoutedEventArgs e)
    {
        if (_init) return;
        AppSettings.Current.FilesDualMode = IsDual;
        AppSettings.Current.Save();
        ApplyDual();
        LayoutChanged?.Invoke();
    }

    private void Expand_Changed(object sender, RoutedEventArgs e)
    {
        if (_init) return;
        LayoutChanged?.Invoke();
    }

    private void ApplyDual()
    {
        var dual = IsDual;
        LocalCol.Width = dual ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LocalCol.MinWidth = dual ? 160 : 0;
        MidCol.Width = dual ? GridLength.Auto : new GridLength(0);
        Local.Visibility = Mid.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        RemoteTitle.Text = dual ? "SERVIDOR" : "ARCHIVOS (SFTP)";
        UploadButton.Visibility = dual ? Visibility.Collapsed : Visibility.Visible; // en vista doble se sube con la flecha
        if (dual) Local.Start();
    }

    private async void UploadSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = Local.SelectedPaths;
        if (sel.Count == 0) { SetStatus("Seleccioná archivos o carpetas en el panel de la izquierda (esta PC).", false); return; }
        if (_path == null) { SetStatus("Todavía no hay una carpeta remota abierta.", true); return; }
        await UploadAsync(sel, _path);
    }

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selection;
        if (sel.Count == 0) { SetStatus("Seleccioná archivos o carpetas en el panel del servidor.", false); return; }
        if (Local.CurrentPath == null) { SetStatus("Elegí una carpeta en el panel de la izquierda (no la lista de unidades).", false); return; }
        await DownloadAsync(sel, Local.CurrentPath);
    }

    private DataObject? CreateDragData()
    {
        var sel = Selection;
        // Adentro de Melon viaja la lista; al Explorador se le entregan los archivos al soltar.
        return sel.Count == 0 ? null : new DataObject(new RemoteDragData(sel, (items, dir) => DownloadAsync(items, dir, announce: false)));
    }

    private async void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await NavigateAsync(PathBox.Text.Trim()); List.Focus(); }
        else if (e.Key == Key.Escape) { PathBox.Text = _path ?? ""; List.Focus(); }
    }

    private async void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindRow(e.OriginalSource)?.DataContext is RemoteItem item) await OpenItemAsync(item);
    }

    private async void List_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when Current != null:
                e.Handled = true; await OpenItemAsync(Current); break;
            case Key.Back when _path != null:
                e.Handled = true; await NavigateAsync(RemotePath.Parent(_path)); break;
            case Key.Delete:
                e.Handled = true; await DeleteAsync(Selection); break;
            case Key.F2 when Current is { IsParent: false } c:
                e.Handled = true; await RenameAsync(c); break;
            case Key.F5:
                e.Handled = true; await RefreshAsync(); break;
        }
    }

    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = List.ContextMenu!;
        menu.Items.Clear();
        var sel = Selection;
        var one = sel.Count == 1 ? sel[0] : null;

        if (one is { IsDirectory: true })
            menu.Items.Add(Item("Abrir", () => _ = NavigateAsync(one.FullPath), "", "Enter"));
        if (one is { IsDirectory: false })
        {
            var editor = AppSettings.EditorDisplayName(AppSettings.Current.ResolveEditor());
            menu.Items.Add(Item($"Editar con {editor}", () => _ = EditAsync(one, null), "", "Enter"));
            menu.Items.Add(Item("Editar con…", () => _ = EditWithAsync(one), ""));
        }
        if (sel.Count > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(Item(IsDual && Local.CurrentPath != null ? "Copiar a la PC (panel izquierdo)" : "Descargar en Descargas", () => _ = DownloadAsync(sel, DownloadTarget), ""));
            menu.Items.Add(Item("Descargar en…", () => _ = DownloadToAsync(sel), ""));
            menu.Items.Add(new Separator());
            if (one != null)
            {
                menu.Items.Add(Item("Renombrar", () => _ = RenameAsync(one), "", "F2"));
                menu.Items.Add(Item("Permisos…", () => _ = ChmodAsync(one), ""));
                menu.Items.Add(Item("Copiar ruta", () => Clipboard.SetText(one.FullPath), ""));
            }
            menu.Items.Add(Item("Eliminar", () => _ = DeleteAsync(sel), "", "Supr"));
            menu.Items.Add(new Separator());
        }
        // Terminal ↔ panel
        var cdTarget = one is { IsDirectory: true } ? one.FullPath : _path;
        if (SendCd != null && cdTarget != null)
            menu.Items.Add(Item(one is { IsDirectory: true } ? "Abrir en la terminal (cd)" : "Llevar la terminal a esta carpeta (cd)",
                () => SendCd(cdTarget), "\uE756"));
        var termCwd = GetTerminalCwd?.Invoke();
        if (termCwd != null)
            menu.Items.Add(Item($"Ir a la carpeta de la terminal ({termCwd})", () => { _followed = termCwd; _ = NavigateAsync(termCwd); }, "\uE895"));
        if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator());
        menu.Items.Add(Item("Subir archivos…", () => Upload_Click(this, new RoutedEventArgs()), ""));
        menu.Items.Add(Item("Nueva carpeta", () => _ = NewFolderAsync(), ""));
        menu.Items.Add(Item("Nuevo archivo", () => _ = NewFileAsync(), ""));
        menu.Items.Add(Item("Actualizar", () => _ = RefreshAsync(), "", "F5"));
    }

    // ---------- arrastrar desde el Explorador de Windows = subir

    private void List_DragOver(object sender, DragEventArgs e)
    {
        // No aceptar lo que se arrastra desde este mismo panel.
        e.Effects = !_drag.IsDragging && e.Data.GetDataPresent(DataFormats.FileDrop) && _path != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void List_Drop(object sender, DragEventArgs e)
    {
        if (_drag.IsDragging || _path == null || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var target = FindRow(e.OriginalSource)?.DataContext is RemoteItem { IsDirectory: true } dir ? dir.FullPath : _path;
        await UploadAsync(paths, target);
    }

    // ================================================================= helpers

    private static ListViewItem? FindRow(object source)
    {
        var d = source as DependencyObject;
        while (d != null && d is not ListViewItem)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as ListViewItem;
    }

    private static MenuItem Item(string header, Action action, string? glyph = null, string? gesture = null)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
        if (glyph != null)
            mi.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["Icons"], FontSize = 13 };
        mi.Click += (_, _) => action();
        return mi;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var t in _transfers) t.Cts.Cancel();
        _editor.Dispose();
    }
}
