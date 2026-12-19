using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Melon.Models;
using Melon.Terminal;

namespace Melon.Dialogs;

/// <summary>Agregar o editar una regla de resaltado de la terminal, con una línea para probarla.</summary>
public static class HighlightRuleDialog
{
    private static readonly string[] Palette =
        ["#F14C4C", "#E5C07B", "#7CC36E", "#4EC9B0", "#569CD6", "#C678DD", "#FF8C00", "#FFFFFF"];

    /// <summary>La regla editada (una copia), o null si se canceló. <paramref name="rule"/> null = regla nueva.</summary>
    public static HighlightRule? Edit(Window owner, HighlightRule? rule)
    {
        var r = rule?.Clone() ?? new HighlightRule { Name = "", Color = Palette[4] };
        HighlightRule? result = null;

        var w = new Window { Title = rule == null ? "Nueva regla de resaltado" : "Regla de resaltado", SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize };
        if (Application.Current.TryFindResource("DialogWindow") is Style style) w.Style = style;
        w.Owner = owner;
        w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var dim = Application.Current.TryFindResource("FgDim") as Brush ?? Brushes.Gray;

        var panel = new StackPanel { Margin = new Thickness(18), Width = 480 };
        TextBlock Label(string text, double top = 10) => new() { Text = text, Margin = new Thickness(0, top, 0, 4) };

        panel.Children.Add(Label("Nombre", 0));
        var name = new TextBox { Text = r.Name };
        System.Windows.Automation.AutomationProperties.SetName(name, "Nombre");
        panel.Children.Add(name);

        var kinds = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var words = new RadioButton { Content = "Palabras", IsChecked = !r.IsRegex, Margin = new Thickness(0, 0, 16, 0) };
        var regex = new RadioButton { Content = "Expresión regular", IsChecked = r.IsRegex };
        kinds.Children.Add(words);
        kinds.Children.Add(regex);
        panel.Children.Add(kinds);

        var patternLabel = Label("");
        panel.Children.Add(patternLabel);
        var pattern = new TextBox
        {
            Text = r.Pattern, AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, Height = 64,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        };
        System.Windows.Automation.AutomationProperties.SetName(pattern, "Palabras o expresión");
        panel.Children.Add(pattern);

        var matchCase = new CheckBox { Content = "Distinguir mayúsculas y minúsculas", IsChecked = r.MatchCase, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(matchCase);

        panel.Children.Add(Label("Color", 12));
        var colors = new StackPanel { Orientation = Orientation.Horizontal };
        var hex = new TextBox { Text = r.Color, Width = 80, Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(hex, "Color (#RRGGBB)");
        foreach (var p in Palette)
        {
            var b = new Button { Width = 22, Height = 22, Margin = new Thickness(0, 0, 4, 0), Background = BrushOf(p), ToolTip = p, Padding = new Thickness(0) };
            System.Windows.Automation.AutomationProperties.SetName(b, "Color " + p);
            b.Click += (_, _) => hex.Text = p;
            colors.Children.Add(b);
        }
        colors.Children.Add(hex);
        panel.Children.Add(colors);
        var background = new CheckBox { Content = "Pintar el fondo (en vez de la letra)", IsChecked = r.Background, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(background);

        panel.Children.Add(Label("Probar con", 14));
        var test = new TextBox { Text = "Nov 20 10:42:01 servidor sshd[812]: error: Connection refused from 192.0.2.10" };
        System.Windows.Automation.AutomationProperties.SetName(test, "Texto de prueba");
        panel.Children.Add(test);
        var previewBox = new Border { Background = new SolidColorBrush(TerminalView.ThemeBackground(Services.AppSettings.Current.TermTheme)), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 6, 0, 0), CornerRadius = new CornerRadius(3) };
        panel.Children.Add(previewBox);
        var problem = new TextBlock { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(problem);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "Aceptar", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        if (Application.Current.TryFindResource("PrimaryButton") is Style primary) ok.Style = primary;
        var cancel = new Button { Content = "Cancelar", IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        HighlightRule Current() => new()
        {
            Enabled = r.Enabled,
            Name = name.Text.Trim(),
            Pattern = pattern.Text.Trim(),
            IsRegex = regex.IsChecked == true,
            MatchCase = matchCase.IsChecked == true,
            Color = hex.Text.Trim().ToUpperInvariant(),
            Background = background.IsChecked == true,
        };

        void Refresh()
        {
            patternLabel.Text = regex.IsChecked == true
                ? "Expresión regular (como en JavaScript)"
                : "Palabras separadas por coma (se resaltan enteras: «error» no pinta «terror»)";
            var cur = Current();
            var issue = HighlightRule.IsColor(cur.Color) ? cur.Problem() : "El color tiene que ser #RRGGBB (por ejemplo #F14C4C).";
            problem.Text = issue ?? "";
            ok.IsEnabled = issue == null;
            var theme = Services.AppSettings.Current.TermTheme;
            var fg = theme == "claro" ? BrushOf("#383A42") : BrushOf("#E6E6E6");
            previewBox.Child = Preview(test.Text, issue == null ? [cur] : [], theme == "claro", new FontFamily("Cascadia Mono, Consolas"), 13, fg);
        }

        foreach (var tb in new[] { name, pattern, hex, test }) tb.TextChanged += (_, _) => Refresh();
        foreach (var cb in new ToggleButtonLike[] { new(words), new(regex), new(matchCase), new(background) }) cb.Changed(Refresh);
        ok.Click += (_, _) =>
        {
            var cur = Current();
            if (string.IsNullOrEmpty(cur.Name)) cur.Name = cur.IsRegex ? "Expresión" : cur.Words().FirstOrDefault() ?? "Regla";
            result = cur;
            w.DialogResult = true;
        };
        Refresh();

        w.Content = panel;
        w.Loaded += (_, _) => { pattern.Focus(); pattern.CaretIndex = pattern.Text.Length; };
        return w.ShowDialog() == true ? result : null;
    }

    private readonly struct ToggleButtonLike(System.Windows.Controls.Primitives.ToggleButton b)
    {
        public void Changed(Action a) { b.Checked += (_, _) => a(); b.Unchecked += (_, _) => a(); }
    }

    public static Brush BrushOf(string? hex)
    {
        try { if (HighlightRule.IsColor(hex)) return (Brush)new BrushConverter().ConvertFromString(hex!)!; } catch { }
        return Brushes.Gray;
    }

    /// <summary>Oscurece los colores en el tema claro (lo mismo que hace terminal.js).</summary>
    private static string Shade(string hex, bool light)
    {
        if (!light) return hex;
        var n = Convert.ToInt32(hex[1..], 16);
        int F(int v) => (int)Math.Round(v * 0.6);
        return $"#{F(n >> 16):X2}{F((n >> 8) & 255):X2}{F(n & 255):X2}";
    }

    /// <summary>Tramos resaltados de un texto con las mismas reglas que la terminal (la primera regla gana).</summary>
    public static List<(int start, int length, HighlightRule rule)> Matches(string text, IEnumerable<HighlightRule> rules)
    {
        var found = new List<(int, int, HighlightRule)>();
        foreach (var rule in rules)
        {
            if (!rule.Enabled || !HighlightRule.IsColor(rule.Color) || rule.Problem() != null || rule.JsSource() is not { } src) continue;
            Regex re;
            try { re = new Regex(src, rule.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
            catch { continue; }
            try
            {
                foreach (Match m in re.Matches(text))
                {
                    if (m.Length == 0 || string.IsNullOrWhiteSpace(m.Value)) continue;
                    int a = m.Index, b = m.Index + m.Length;
                    if (found.Any(f => a < f.Item1 + f.Item2 && b > f.Item1)) continue;
                    found.Add((a, m.Length, rule));
                }
            }
            catch (RegexMatchTimeoutException) { }
        }
        found.Sort((x, y) => x.Item1.CompareTo(y.Item1));
        return found;
    }

    public static TextBlock Preview(string text, IEnumerable<HighlightRule> rules, bool light, FontFamily font, double size, Brush fg)
    {
        var tb = new TextBlock { FontFamily = font, FontSize = size, Foreground = fg, TextWrapping = TextWrapping.Wrap };
        int pos = 0;
        foreach (var (start, length, rule) in Matches(text, rules))
        {
            if (start > pos) tb.Inlines.Add(new Run(text[pos..start]));
            var color = BrushOf(Shade(rule.Color, light));
            var run = new Run(text.Substring(start, length));
            if (rule.Background) { run.Background = color; run.Foreground = light ? Brushes.White : BrushOf("#1E1E1E"); }
            else run.Foreground = color;
            tb.Inlines.Add(run);
            pos = start + length;
        }
        if (pos < text.Length) tb.Inlines.Add(new Run(text[pos..]));
        return tb;
    }
}
