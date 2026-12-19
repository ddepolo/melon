using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Melon.Terminal;

/// <summary>
/// Pestaña dividida: dos pestañas (SSH o Escritorio remoto, de servidores iguales o distintos) a la vista,
/// lado a lado o una arriba de la otra, con un divisor para cambiar el tamaño. Cada panel conserva su conexión.
/// Las acciones de la pestaña (reconectar, archivos, guardar la salida…) se aplican al panel activo
/// (<see cref="Leaf"/>): el último donde se hizo clic o se escribió. Se puede anidar (un panel puede ser otra división).
/// </summary>
public sealed class SplitTab : SessionTab
{
    private readonly Grid _grid = new();
    private readonly GridSplitter _splitter = new();
    private readonly Border _frameA = new(), _frameB = new();
    private SessionTab _active;
    private string _autoTitle;

    public SessionTab First { get; private set; }
    public SessionTab Second { get; private set; }
    public Orientation Orientation { get; private set; }

    private static Brush ActiveBrush => (Brush)Application.Current.Resources["Accent"];
    private static Brush IdleBrush => (Brush)Application.Current.Resources["Bg"];

    /// <param name="orientation">Horizontal = lado a lado; Vertical = uno arriba del otro.</param>
    public SplitTab(SessionTab first, SessionTab second, Orientation orientation)
        : base(first.Node, AutoTitle(first, second))
    {
        First = first;
        Second = second;
        Orientation = orientation;
        _active = first;
        _autoTitle = Title;
        _grid.Background = (Brush)Application.Current.Resources["Bg"];
        _splitter.Background = (Brush)Application.Current.Resources["Line"];
        _splitter.ResizeBehavior = GridResizeBehavior.PreviousAndNext;
        foreach (var (pane, frame) in new[] { (first, _frameA), (second, _frameB) })
        {
            frame.BorderThickness = new Thickness(2); // mismo grosor en los dos: cambiar de panel no cambia el tamaño de la terminal
            Attach(pane, frame);
            _grid.Children.Add(frame);
        }
        _grid.Children.Add(_splitter);
        Layout();
        UpdateFrames();
        UpdateState();
    }

    private static string AutoTitle(SessionTab a, SessionTab b) => $"{a.Title} │ {b.Title}";

    private void Attach(SessionTab pane, Border frame)
    {
        pane.OwnerWindow = () => OwnerWindow();
        pane.Root.Visibility = Visibility.Visible;
        frame.Child = pane.Root;
        pane.PropertyChanged += Pane_PropertyChanged;
        pane.Activated += Pane_Activated;
    }

    /// <summary>
    /// Pone <paramref name="replacement"/> en el lugar de <paramref name="old"/> (también dentro de divisiones anidadas),
    /// sin tocar los demás paneles. <paramref name="replacement"/> tiene que estar fuera de cualquier ventana.
    /// </summary>
    public bool Replace(SessionTab old, SessionTab replacement)
    {
        if (First != old && Second != old)
            return (First as SplitTab)?.Replace(old, replacement) == true || (Second as SplitTab)?.Replace(old, replacement) == true;
        var frame = First == old ? _frameA : _frameB;
        old.PropertyChanged -= Pane_PropertyChanged;
        old.Activated -= Pane_Activated;
        frame.Child = null;
        if (First == old) First = replacement; else Second = replacement;
        Attach(replacement, frame);
        if (Title == _autoTitle) Title = _autoTitle = AutoTitle(First, Second);
        UpdateState();
        Pane_Activated(replacement);
        return true;
    }

    /// <summary>¿Hay un panel libre (botón «Dividir») en esta división o en una anidada?</summary>
    public EmptyPaneTab? EmptyPane => Panes.OfType<EmptyPaneTab>().FirstOrDefault();

    /// <summary>Panel activo, bajando por las divisiones anidadas hasta una pestaña SSH o RDP.</summary>
    public SessionTab Leaf => _active is SplitTab s ? s.Leaf : _active;

    /// <summary>Todas las pestañas SSH/RDP de esta división (también las anidadas).</summary>
    public IEnumerable<SessionTab> Panes => LeavesOf(First).Concat(LeavesOf(Second));

    public static IEnumerable<SessionTab> LeavesOf(SessionTab t) => t is SplitTab s ? s.Panes : [t];

    /// <summary>El otro panel (el que queda si se cierra <paramref name="pane"/>).</summary>
    public SessionTab Other(SessionTab pane) => pane == First ? Second : First;

    /// <summary>Panel de primer nivel que contiene a <paramref name="leaf"/>.</summary>
    public SessionTab TopPaneOf(SessionTab leaf) => LeavesOf(First).Contains(leaf) ? First : Second;

    public void ToggleOrientation()
    {
        Orientation = Orientation == Orientation.Horizontal ? Orientation.Vertical : Orientation.Horizontal;
        Layout();
    }

    private void Layout()
    {
        _grid.RowDefinitions.Clear();
        _grid.ColumnDefinitions.Clear();
        bool side = Orientation == Orientation.Horizontal;
        for (int i = 0; i < 3; i++)
        {
            var size = i == 1 ? new GridLength(4) : new GridLength(1, GridUnitType.Star);
            if (side) _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = size, MinWidth = i == 1 ? 0 : 120 });
            else _grid.RowDefinitions.Add(new RowDefinition { Height = size, MinHeight = i == 1 ? 0 : 80 });
        }
        void Place(UIElement e, int index)
        {
            Grid.SetColumn(e, side ? index : 0);
            Grid.SetRow(e, side ? 0 : index);
        }
        Place(_frameA, 0);
        Place(_splitter, 1);
        Place(_frameB, 2);
        _splitter.HorizontalAlignment = HorizontalAlignment.Stretch;
        _splitter.VerticalAlignment = VerticalAlignment.Stretch;
        _splitter.ResizeDirection = side ? GridResizeDirection.Columns : GridResizeDirection.Rows;
        _splitter.Cursor = side ? System.Windows.Input.Cursors.SizeWE : System.Windows.Input.Cursors.SizeNS;
    }

    private void Pane_Activated(SessionTab pane)
    {
        if (_active == pane) { RaiseActivated(); return; }
        _active = pane;
        UpdateFrames();
        // el panel activo cambió: la barra de estado, el botón de archivos y el menú siguen al nuevo
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(SupportsFiles));
        OnPropertyChanged(nameof(FilesVisible));
        OnPropertyChanged(nameof(Leaf));
        OnPropertyChanged(nameof(ColorBrush));
        RaiseActivated(); // para la división de arriba, si está anidada
    }

    private void UpdateFrames()
    {
        _frameA.BorderBrush = _active == First ? ActiveBrush : IdleBrush;
        _frameB.BorderBrush = _active == Second ? ActiveBrush : IdleBrush;
    }

    private void Pane_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(State): UpdateState(); break;
            case nameof(Title):
                // el título automático sigue a los paneles; si se renombró a mano, queda
                if (Title == _autoTitle) Title = _autoTitle = AutoTitle(First, Second);
                break;
            case nameof(IsLogging): OnPropertyChanged(nameof(IsLogging)); break;
            default:
                if (sender == _active || (sender is SessionTab t && LeavesOf(_active).Contains(t)))
                    OnPropertyChanged(e.PropertyName);
                break;
        }
    }

    /// <summary>Punto de color de la pestaña: rojo si algún panel se desconectó, amarillo si alguno conecta, verde si todos andan.</summary>
    private void UpdateState()
    {
        var states = new[] { First.State, Second.State };
        State = states.Contains(TabState.Disconnected) ? TabState.Disconnected
              : states.Contains(TabState.Connecting) ? TabState.Connecting
              : TabState.Connected;
    }

    /// <summary>Saca los paneles (sin cortar sus conexiones) para volver a ponerlos como pestañas sueltas.</summary>
    public void Release()
    {
        foreach (var (pane, frame) in new[] { (First, _frameA), (Second, _frameB) })
        {
            pane.PropertyChanged -= Pane_PropertyChanged;
            pane.Activated -= Pane_Activated;
            frame.Child = null;
        }
        _grid.Children.Clear();
    }

    // ------------------------------------------------------ SessionTab

    public override FrameworkElement Root => _grid;
    public override string? EffectiveUser => Leaf.EffectiveUser;
    public override System.Windows.Media.Brush? ColorBrush => Leaf.ColorBrush;
    public override string? SessionPassword => Leaf.SessionPassword;
    public override string StateText => Leaf.StateText;
    public override bool SupportsFiles => Leaf.SupportsFiles;
    public override bool IsLogging => Panes.Any(p => p.IsLogging);

    public override bool FilesVisible
    {
        get => Leaf.FilesVisible;
        set => Leaf.FilesVisible = value;
    }

    public override Task ConnectAsync() => Leaf.ConnectAsync();
    public override void Disconnect() => Leaf.Disconnect();
    public override void Focus() => Leaf.Focus();

    public override async Task PrepareMoveAsync()
    {
        await First.PrepareMoveAsync();
        await Second.PrepareMoveAsync();
    }

    public override void CompleteMove()
    {
        First.CompleteMove();
        Second.CompleteMove();
    }

    public override void Dispose()
    {
        Release();
        First.Dispose();
        Second.Dispose();
    }
}
