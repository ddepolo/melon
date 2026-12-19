using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Melon.Services;

namespace Melon.Files;

/// <summary>
/// Datos de un arrastre desde el panel remoto. Adentro de Melon viaja la lista de
/// <see cref="RemoteItem"/> (el panel local la descarga con progreso). Para el Explorador de
/// Windows (u otra app) se ofrece además FileDrop con "entrega diferida": mientras el botón
/// sigue apretado se devuelven las rutas temporales donde van a quedar los archivos, y recién
/// al soltar se descargan ahí; después el Explorador los copia a su destino.
/// </summary>
public sealed class RemoteDragData : System.Windows.IDataObject
{
    private readonly List<RemoteItem> _items;
    private readonly Func<IReadOnlyList<RemoteItem>, string, Task<bool>> _download;
    private readonly string _tempDir;
    private readonly string[] _paths;
    private bool _downloaded, _failed;

    public RemoteDragData(List<RemoteItem> items, Func<IReadOnlyList<RemoteItem>, string, Task<bool>> download)
    {
        _items = items;
        _download = download;
        _tempDir = Path.Combine(AppPaths.LocalDir, "drag", Guid.NewGuid().ToString("N")[..8]);
        _paths = items.Select(i => Path.Combine(_tempDir, i.Name)).ToArray();
    }

    public object? GetData(string format) => GetData(format, true);
    public object? GetData(Type format) => GetData(format.FullName!, true);

    public object? GetData(string format, bool autoConvert)
    {
        if (format == ListDragSource.RemoteFormat) return _items;
        if (format != DataFormats.FileDrop || _failed) return null;
        // Durante el arrastre (botón apretado) sólo se informan las rutas; al soltar, se descarga.
        if (!_downloaded && !LeftButtonDown()) Materialize();
        return _failed ? null : _paths;
    }

    private void Materialize()
    {
        _downloaded = true;
        try
        {
            Directory.CreateDirectory(_tempDir);
            var task = _download(_items, _tempDir);
            // Esperar sin congelar Melon (se ve el progreso). El Explorador espera a que volvamos.
            var frame = new DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            if (!task.IsCompleted) Dispatcher.PushFrame(frame);
            _failed = !task.Result;
        }
        catch { _failed = true; }
    }

    public bool GetDataPresent(string format) => format == ListDragSource.RemoteFormat || format == DataFormats.FileDrop;
    public bool GetDataPresent(Type format) => GetDataPresent(format.FullName!);
    public bool GetDataPresent(string format, bool autoConvert) => GetDataPresent(format);
    public string[] GetFormats() => [ListDragSource.RemoteFormat, DataFormats.FileDrop];
    public string[] GetFormats(bool autoConvert) => GetFormats();

    public void SetData(object data) => throw new NotSupportedException();
    public void SetData(string format, object data) => throw new NotSupportedException();
    public void SetData(Type format, object data) => throw new NotSupportedException();
    public void SetData(string format, object data, bool autoConvert) => throw new NotSupportedException();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static bool LeftButtonDown()
    {
        // con los botones invertidos (zurdos), el "izquierdo" lógico es VK_RBUTTON
        var vk = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 0x02 : 0x01;
        return (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    /// <summary>Borra carpetas temporales de arrastres anteriores (más de un día).</summary>
    public static void CleanupOld()
    {
        try
        {
            var root = Path.Combine(AppPaths.LocalDir, "drag");
            if (!Directory.Exists(root)) return;
            foreach (var d in Directory.EnumerateDirectories(root))
                if (Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-1))
                    try { Directory.Delete(d, true); } catch { }
        }
        catch { }
    }
}
