using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Melon.Dialogs;
using Melon.Services;

namespace Melon.Files;

/// <summary>
/// Panel de archivos de esta PC, a la izquierda del remoto (vista doble, como WinSCP).
/// Arrastrar desde acá al panel remoto sube; arrastrar del remoto acá descarga.
/// </summary>
public partial class LocalBrowser : UserControl
{
    private readonly ListDragSource _drag;
    private List<LocalItem> _items = new();
    private string? _path; // null = "Este equipo" (lista de unidades)
    private bool _showHidden = true;

    /// <summary>Subir estas rutas locales a la carpeta remota actual.</summary>
    public Func<IReadOnlyList<string>, Task>? Upload { get; set; }

    /// <summary>Descargar estos elementos remotos a esta carpeta local.</summary>
    public Func<IReadOnlyList<RemoteItem>, string, Task>? Download { get; set; }

    public event Action<string, bool>? Status;

    public LocalBrowser()
    {
        InitializeComponent();
        _drag = new ListDragSource(List, CreateDragData);
    }

    private Window? Owner => Window.GetWindow(this);

    /// <summary>Carpeta actual, o null si se están viendo las unidades.</summary>
    public string? CurrentPath => _path;

    public List<string> SelectedPaths =>
        List.SelectedItems.Cast<LocalItem>().Where(i => !i.IsParent && !i.IsDrive).Select(i => i.FullPath).ToList();

    public bool ShowHidden
    {
        get => _showHidden;
        set { _showHidden = value; if (IsLoaded) Populate(); }
    }

    public void Start()
    {
        if (_items.Count > 0 || PathBox.Text.Length > 0) return;
        var start = AppSettings.Current.LocalPath;
        if (string.IsNullOrEmpty(start) || !Directory.Exists(start))
            start = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Navigate(start);
    }

    // ================================================================ navegación

    public void Navigate(string? path)
    {
        try
        {
            List<LocalItem> items;
            if (string.IsNullOrWhiteSpace(path))
            {
                path = null;
                items = DriveInfo.GetDrives().Select(LocalItem.From).ToList();
            }
            else
            {
                path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
                var dir = new DirectoryInfo(path);
                if (!dir.Exists) throw new DirectoryNotFoundException($"No existe la carpeta {path}");
                items = dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
                           // fuera lo que es oculto Y de sistema ($Recycle.Bin, pagefile.sys…)
                           .Where(i => !(i.Attributes.HasFlag(FileAttributes.Hidden) && i.Attributes.HasFlag(FileAttributes.System)))
                           .Select(LocalItem.From)
                           .OrderByDescending(i => i.IsDirectory)
                           .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                           .ToList();
                path = dir.FullName;
            }
            _path = path;
            _items = items;
            PathBox.Text = path ?? "Este equipo";
            Populate();
            if (path != null)
            {
                AppSettings.Current.LocalPath = path;
                AppSettings.Current.Save();
            }
        }
        catch (Exception ex)
        {
            Status?.Invoke($"No se pudo abrir {path}: {ex.Message}", true);
            PathBox.Text = _path ?? "Este equipo";
        }
    }

    private void Populate(string? select = null)
    {
        var show = _items.Where(i => _showHidden || !i.IsHidden).ToList();
        if (_path != null) show.Insert(0, LocalItem.Parent(Path.GetDirectoryName(_path)));
        List.ItemsSource = show;
        if (select != null) List.SelectedItem = show.FirstOrDefault(i => i.Name.Equals(select, StringComparison.OrdinalIgnoreCase));
    }

    public void Refresh(string? select = null)
    {
        Navigate(_path);
        if (select != null) Populate(select);
    }

    private void GoUp()
    {
        if (_path != null) Navigate(Path.GetDirectoryName(_path)); // en la raíz de una unidad: null = unidades
    }

    private void Open(LocalItem item)
    {
        if (item.IsDirectory) { Navigate(item.FullPath); return; }
        // Abrir un archivo de la PC como lo haría el Explorador.
        try { Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { Status?.Invoke($"No se pudo abrir {item.Name}: {ex.Message}", true); }
    }

    // ================================================================= acciones

    private void NewFolder()
    {
        if (_path == null) return;
        var name = InputDialog.Ask(Owner!, "Nueva carpeta", "Nombre de la carpeta:");
        if (name == null) return;
        try
        {
            Directory.CreateDirectory(Path.Combine(_path, name));
            Refresh(name);
        }
        catch (Exception ex) { Status?.Invoke("Error: " + ex.Message, true); }
    }

    private void Rename(LocalItem item)
    {
        var name = InputDialog.Ask(Owner!, "Renombrar", "Nuevo nombre:", item.Name);
        if (name == null || name == item.Name || _path == null) return;
        try
        {
            var target = Path.Combine(_path, name);
            if (item.IsDirectory) Directory.Move(item.FullPath, target);
            else File.Move(item.FullPath, target);
            Refresh(name);
        }
        catch (Exception ex) { Status?.Invoke("Error: " + ex.Message, true); }
    }

    private void Delete(List<LocalItem> items)
    {
        items = items.Where(i => !i.IsParent && !i.IsDrive).ToList();
        if (items.Count == 0) return;
        var text = items.Count == 1 ? $"¿Enviar \"{items[0].Name}\" a la Papelera?" : $"¿Enviar {items.Count} elementos a la Papelera?";
        if (MessageBox.Show(Owner, text, "Eliminar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { RecycleBin.Send(items.Select(i => i.FullPath)); }
        catch (Exception ex) { Status?.Invoke("Error: " + ex.Message, true); }
        Refresh();
    }

    private void UploadSelection()
    {
        var sel = SelectedPaths;
        if (sel.Count == 0) { Status?.Invoke("Seleccioná archivos o carpetas locales para subir.", false); return; }
        _ = Upload?.Invoke(sel);
    }

    private void ShowInExplorer(string? path)
    {
        try
        {
            if (path == null) Process.Start("explorer.exe");
            else if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex) { Status?.Invoke("Error: " + ex.Message, true); }
    }

    // =================================================================== eventos

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();
    private void Home_Click(object sender, RoutedEventArgs e) => Navigate(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    private void Drives_Click(object sender, RoutedEventArgs e) => Navigate(null);
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
    private void NewFolder_Click(object sender, RoutedEventArgs e) => NewFolder();
    private void Explorer_Click(object sender, RoutedEventArgs e) => ShowInExplorer(_path);

    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var t = PathBox.Text.Trim();
            Navigate(t.Length == 0 || t == "Este equipo" ? null : t);
            List.Focus();
        }
        else if (e.Key == Key.Escape) { PathBox.Text = _path ?? "Este equipo"; List.Focus(); }
    }

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ListDragSource.FindRow(e.OriginalSource)?.DataContext is LocalItem item) Open(item);
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        var current = List.SelectedItem as LocalItem;
        switch (e.Key)
        {
            case Key.Enter when current != null:
                e.Handled = true; Open(current); break;
            case Key.Back:
                e.Handled = true; GoUp(); break;
            case Key.Delete:
                e.Handled = true; Delete(List.SelectedItems.Cast<LocalItem>().ToList()); break;
            case Key.F2 when current is { IsParent: false, IsDrive: false }:
                e.Handled = true; Rename(current); break;
            case Key.F5:
                e.Handled = true; Refresh(); break;
        }
    }

    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = List.ContextMenu!;
        menu.Items.Clear();
        var sel = List.SelectedItems.Cast<LocalItem>().Where(i => !i.IsParent).ToList();
        var one = sel.Count == 1 ? sel[0] : null;

        if (one != null)
            menu.Items.Add(Item("Abrir", () => Open(one), "", "Enter"));
        var files = sel.Where(i => !i.IsDrive).ToList();
        if (files.Count > 0)
        {
            menu.Items.Add(Item("Subir al servidor", UploadSelection, "", "→"));
            menu.Items.Add(new Separator());
            if (one != null)
            {
                menu.Items.Add(Item("Renombrar", () => Rename(one), "", "F2"));
                menu.Items.Add(Item("Copiar ruta", () => Clipboard.SetText(one.FullPath), ""));
                menu.Items.Add(Item("Mostrar en el Explorador", () => ShowInExplorer(one.FullPath), ""));
            }
            menu.Items.Add(Item("Eliminar (Papelera)", () => Delete(files), "", "Supr"));
            menu.Items.Add(new Separator());
        }
        if (_path != null) menu.Items.Add(Item("Nueva carpeta", NewFolder, ""));
        menu.Items.Add(Item("Actualizar", () => Refresh(), "", "F5"));
        if (menu.Items.Count == 0) e.Handled = true;
    }

    // ------------------------------------------------------------ arrastrar

    private DataObject? CreateDragData()
    {
        var paths = SelectedPaths;
        if (paths.Count == 0) return null;
        // FileDrop: lo entiende el panel remoto (sube) y también el Explorador de Windows.
        return new DataObject(DataFormats.FileDrop, paths.ToArray());
    }

    private void List_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _path != null && e.Data.GetDataPresent(ListDragSource.RemoteFormat) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void List_Drop(object sender, DragEventArgs e)
    {
        if (_path == null || e.Data.GetData(ListDragSource.RemoteFormat) is not List<RemoteItem> items || Download == null) return;
        var target = ListDragSource.FindRow(e.OriginalSource)?.DataContext is LocalItem { IsDirectory: true, IsParent: false, IsDrive: false } dir
            ? dir.FullPath : _path;
        await Download(items, target);
    }

    private static MenuItem Item(string header, Action action, string? glyph = null, string? gesture = null)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
        if (glyph != null)
            mi.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["Icons"], FontSize = 13 };
        mi.Click += (_, _) => action();
        return mi;
    }
}

/// <summary>Enviar a la Papelera de reciclaje (SHFileOperation).</summary>
internal static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;

    public static void Send(IEnumerable<string> paths)
    {
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = string.Join('\0', paths) + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        var r = SHFileOperation(ref op);
        if (r != 0) throw new IOException($"No se pudo enviar a la Papelera (código {r}).");
    }
}
