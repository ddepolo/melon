using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Melon.Files;

/// <summary>
/// Hace que se pueda arrastrar la selección de un ListView. Si se hace clic sobre algo ya
/// seleccionado (sin Ctrl/Shift), la selección se reduce recién al soltar, así se puede
/// arrastrar varios elementos a la vez.
/// </summary>
public sealed class ListDragSource
{
    /// <summary>Formato de datos para arrastrar archivos remotos entre paneles.</summary>
    public const string RemoteFormat = "Melon.RemoteItems";

    private readonly ListView _list;
    private readonly Func<DataObject?> _createData;
    private Point _start;
    private ListViewItem? _pressed;
    private bool _deferSelect;

    public bool IsDragging { get; private set; }

    public ListDragSource(ListView list, Func<DataObject?> createData)
    {
        _list = list;
        _createData = createData;
        list.PreviewMouseLeftButtonDown += OnDown;
        list.PreviewMouseMove += OnMove;
        list.PreviewMouseLeftButtonUp += OnUp;
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        _start = e.GetPosition(_list);
        _pressed = FindRow(e.OriginalSource);
        _deferSelect = false;
        if (_pressed is { IsSelected: true } && e.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None
            && _list.SelectedItems.Count > 1)
        {
            _deferSelect = true;
            _pressed.Focus();
            e.Handled = true;
        }
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_deferSelect && _pressed != null)
        {
            // fue un clic, no un arrastre: dejar seleccionado sólo ese
            _list.SelectedItems.Clear();
            _pressed.IsSelected = true;
        }
        _deferSelect = false;
        _pressed = null;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pressed == null || IsDragging) return;
        var d = e.GetPosition(_list) - _start;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        if (!_pressed.IsSelected) { _list.SelectedItems.Clear(); _pressed.IsSelected = true; }
        _deferSelect = false;
        _pressed = null;
        var data = _createData();
        if (data == null) return;
        IsDragging = true;
        try { DragDrop.DoDragDrop(_list, data, DragDropEffects.Copy); }
        finally { IsDragging = false; }
    }

    public static ListViewItem? FindRow(object source)
    {
        var d = source as DependencyObject;
        while (d != null && d is not ListViewItem)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as ListViewItem;
    }
}
