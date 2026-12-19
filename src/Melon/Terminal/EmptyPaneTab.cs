using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Melon.Models;

namespace Melon.Terminal;

/// <summary>
/// Lado libre de una pestaña dividida (botón «Dividir»): espera una pestaña. Se llena arrastrando una pestaña
/// de la barra, eligiendo una de las abiertas, o abriendo una sesión (árbol, historial o conexión rápida).
/// No tiene conexión.
/// </summary>
public sealed class EmptyPaneTab : SessionTab
{
    /// <summary>Formato de arrastre de una pestaña (desde la barra de pestañas).</summary>
    public const string DragFormat = "Melon.SessionTab";

    private readonly Border _root = new();
    private readonly WrapPanel _choices = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _choicesHint = new();
    private readonly Func<IEnumerable<SessionTab>> _candidates;
    private readonly Action<SessionTab> _choose;
    private readonly Action _close;

    /// <param name="candidates">Pestañas que se pueden poner acá.</param>
    /// <param name="choose">Poner esta pestaña en el panel.</param>
    /// <param name="close">Cerrar el panel vacío (vuelve a quedar una sola pestaña).</param>
    public EmptyPaneTab(Func<IEnumerable<SessionTab>> candidates, Action<SessionTab> choose, Action close)
        : base(new SessionNode { Kind = NodeKind.Ssh, Name = "Panel libre" }, "…")
    {
        _candidates = candidates;
        _choose = choose;
        _close = close;
        State = TabState.Connected; // no cuenta como desconectado en el punto de color de la pestaña
        Build();
        _root.IsVisibleChanged += (_, _) => { if (_root.IsVisible) Refresh(); };
        _root.PreviewMouseDown += (_, _) => RaiseActivated();
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private void Build()
    {
        _root.Background = Res("Bg");
        _root.BorderBrush = Res("Line");
        _root.BorderThickness = new Thickness(2);
        _root.AllowDrop = true;
        _root.Focusable = true;
        _root.DragEnter += (_, e) => Highlight(e, true);
        _root.DragOver += (_, e) => Highlight(e, true);
        _root.DragLeave += (_, e) => Highlight(e, false);
        _root.Drop += (_, e) =>
        {
            Highlight(e, false);
            if (e.Data.GetData(DragFormat) is SessionTab tab && tab != this) { _choose(tab); e.Handled = true; }
        };

        var dim = Res("FgDim");
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = "", FontFamily = (FontFamily)Application.Current.Resources["Icons"], FontSize = 34,
            Foreground = dim, HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Arrastrá una pestaña acá", FontSize = 15, Foreground = Res("Fg"),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 4),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "o hacé doble clic en una sesión, o usá la conexión rápida: se abre de este lado.",
            Foreground = dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 360,
        });
        _choicesHint.Foreground = dim;
        _choicesHint.FontSize = 12;
        _choicesHint.HorizontalAlignment = HorizontalAlignment.Center;
        _choicesHint.Margin = new Thickness(0, 16, 0, 0);
        panel.Children.Add(_choicesHint);
        panel.Children.Add(_choices);
        var close = new Button { Content = "Cerrar este panel", Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        close.Click += (_, _) => _close();
        panel.Children.Add(close);
        _root.Child = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private void Highlight(DragEventArgs e, bool on)
    {
        var ok = e.Data.GetDataPresent(DragFormat);
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        _root.BorderBrush = on && ok ? Res("Accent") : Res("Line");
        e.Handled = true;
    }

    /// <summary>Vuelve a armar la lista de pestañas abiertas que se pueden traer.</summary>
    public void Refresh()
    {
        _choices.Children.Clear();
        var tabs = _candidates().ToList();
        _choicesHint.Text = tabs.Count > 0 ? "También podés traer una de las abiertas:" : "";
        foreach (var t in tabs)
        {
            var tab = t;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = tab.StateBrush, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = tab.Title, VerticalAlignment = VerticalAlignment.Center });
            var b = new Button { Content = row, Margin = new Thickness(4), Padding = new Thickness(10, 5, 10, 5), ToolTip = tab.StateText };
            b.Click += (_, _) => _choose(tab);
            _choices.Children.Add(b);
        }
    }

    public override FrameworkElement Root => _root;
    public override string? EffectiveUser => null;
    public override string? SessionPassword => null;
    public override string StateText => "Panel libre: arrastrá una pestaña o abrí una sesión";
    public override Task ConnectAsync() => Task.CompletedTask;
    public override void Disconnect() { }
    public override void Focus() => _root.Focus();
    public override void Dispose() { }
}
