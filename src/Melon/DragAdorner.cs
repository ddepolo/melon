using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Melon;

/// <summary>Etiqueta semitransparente que sigue al mouse mientras se arrastra un nodo del árbol.</summary>
internal sealed class DragAdorner : Adorner
{
    private readonly Border _box;
    private readonly TextBlock _target;
    private Point _pos;

    public DragAdorner(UIElement adorned, string glyph, Brush glyphBrush, string name) : base(adorned)
    {
        IsHitTestVisible = false;

        _target = new TextBlock
        {
            Foreground = (Brush)Application.Current.Resources["FgDim"],
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
        };
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = (FontFamily)Application.Current.Resources["Icons"],
            Foreground = glyphBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        title.Children.Add(new TextBlock
        {
            Text = name,
            Foreground = (Brush)Application.Current.Resources["Fg"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        var stack = new StackPanel();
        stack.Children.Add(title);
        stack.Children.Add(_target);

        _box = new Border
        {
            Child = stack,
            Padding = new Thickness(9, 5, 10, 5),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x2D, 0x2D, 0x30)),
            BorderBrush = (Brush)Application.Current.Resources["Accent"],
            BorderThickness = new Thickness(1),
            Opacity = 0.92,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Opacity = 0.5 },
        };
        AddVisualChild(_box);
    }

    public void Update(Point position, string targetText, bool allowed)
    {
        _pos = position;
        _target.Text = targetText;
        _box.BorderBrush = allowed
            ? (Brush)Application.Current.Resources["Accent"]
            : (Brush)Application.Current.Resources["Line"];
        _box.Opacity = allowed ? 0.92 : 0.6;
        InvalidateMeasure();
        InvalidateArrange();
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _box;

    protected override Size MeasureOverride(Size constraint)
    {
        _box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _box.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _box.Arrange(new Rect(new Point(_pos.X + 16, _pos.Y + 12), _box.DesiredSize));
        return finalSize;
    }
}
