using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Melon.Models;
using Melon.Services;
using Melon.Terminal;

namespace Melon.Dialogs;

/// <summary>
/// Comandos guardados: el menú para mandarlos a una terminal y la ventana para administrarlos.
/// Se guardan en commands.json y se sincronizan con la cuenta.
/// </summary>
public static class CommandsDialog
{
    // ============================================================ menú

    /// <summary>
    /// Ítems del menú de comandos (agrupados) más "Administrar…". <paramref name="target"/> es la terminal
    /// a la que se mandan; null deja los comandos deshabilitados (sólo administrar).
    /// </summary>
    public static List<Control> MenuItems(Window owner, TerminalView? target)
    {
        var items = new List<Control>();
        var cmds = CommandStore.Main.Sorted().ToList();
        if (cmds.Count == 0)
            items.Add(new MenuItem { Header = "Todavía no hay comandos guardados", IsEnabled = false });
        MenuItem Cmd(SavedCommand c)
        {
            var mi = new MenuItem { Header = Escape(c.DisplayName), ToolTip = c.Text, IsEnabled = target != null };
            if (!c.Enter) mi.InputGestureText = "sin Enter";
            mi.Click += (_, _) => { if (target != null) Send(owner, c, target); };
            return mi;
        }
        foreach (var group in cmds.GroupBy(c => c.Group))
        {
            if (group.Key.Length == 0) { foreach (var c in group) items.Add(Cmd(c)); continue; }
            var sub = new MenuItem { Header = Escape(group.Key) };
            foreach (var c in group) sub.Items.Add(Cmd(c));
            items.Add(sub);
        }
        items.Add(new Separator());
        var manage = new MenuItem { Header = "Administrar comandos…" };
        manage.Click += (_, _) => Manage(owner);
        items.Add(manage);
        return items;
    }

    /// <summary>Menú flotante sobre la terminal (Ctrl+Shift+Espacio).</summary>
    public static void ShowPopup(Window owner, TerminalView target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Center };
        foreach (var i in MenuItems(owner, target)) menu.Items.Add(i);
        menu.Closed += (_, _) => target.FocusTerminal();
        menu.IsOpen = true;
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.IsEnabled) is { } first) first.Focus();
    }

    /// <summary>Pide los datos {{…}} si hay y manda el comando.</summary>
    public static bool Send(Window owner, SavedCommand c, TerminalView target)
    {
        var vars = c.Variables();
        Dictionary<string, string>? values = null;
        if (vars.Count > 0)
        {
            values = AskValues(owner, c, vars);
            if (values == null) { target.FocusTerminal(); return false; }
        }
        target.Type(c.Render(values));
        target.FocusTerminal();
        return true;
    }

    private static string Escape(string s) => s.Replace("_", "__"); // el _ es atajo de teclado en los menús

    private static Window NewWindow(Window? owner, string title)
    {
        var w = new Window { Title = title, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize };
        if (Application.Current.TryFindResource("DialogWindow") is Style style) w.Style = style;
        if (owner is { IsLoaded: true }) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w;
    }

    private static Brush Dim => Application.Current.TryFindResource("FgDim") as Brush ?? Brushes.Gray;

    /// <summary>Test hook: responde los datos sin mostrar la ventana.</summary>
    public static Func<SavedCommand, IReadOnlyList<(string Name, string Default)>, Dictionary<string, string>?>? AskHook;

    private static Dictionary<string, string>? AskValues(Window owner, SavedCommand c, IReadOnlyList<(string Name, string Default)> vars)
    {
        if (AskHook != null) return AskHook(c, vars);
        var w = NewWindow(owner, c.DisplayName);
        var panel = new StackPanel { Margin = new Thickness(18), Width = 400 };
        var preview = new TextBlock { FontFamily = new FontFamily("Cascadia Mono, Consolas"), Foreground = Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(preview);
        var boxes = new List<(string Name, TextBox Box)>();
        foreach (var (name, def) in vars)
        {
            panel.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 8, 0, 4) });
            var tb = new TextBox { Text = def };
            System.Windows.Automation.AutomationProperties.SetName(tb, name);
            panel.Children.Add(tb);
            boxes.Add((name, tb));
        }
        Dictionary<string, string> Values() => boxes.ToDictionary(b => b.Name, b => b.Box.Text, StringComparer.OrdinalIgnoreCase);
        void Update() => preview.Text = c.Render(Values()).Replace('\r', '\n').TrimEnd('\n');
        foreach (var (_, tb) in boxes) tb.TextChanged += (_, _) => Update();
        Update();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = c.Enter ? "Ejecutar" : "Escribir", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        if (Application.Current.TryFindResource("PrimaryButton") is Style primary) ok.Style = primary;
        ok.Click += (_, _) => w.DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "Cancelar", IsCancel = true });
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => { boxes[0].Box.Focus(); boxes[0].Box.SelectAll(); };
        return w.ShowDialog() == true ? Values() : null;
    }

    // ============================================================ administrar

    public static void Manage(Window? owner, SavedCommand? select = null)
    {
        var store = CommandStore.Main;
        var w = NewWindow(owner, "Comandos guardados");
        w.SizeToContent = SizeToContent.Manual;
        w.ResizeMode = ResizeMode.CanResizeWithGrip;
        w.Width = 820; w.Height = 520; w.MinWidth = 640; w.MinHeight = 400;
        var changed = false;

        var root = new DockPanel { Margin = new Thickness(16) };

        // ---- abajo
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var close = new Button { Content = "Cerrar", IsCancel = true, IsDefault = false };
        if (Application.Current.TryFindResource("PrimaryButton") is Style primary) close.Style = primary;
        DockPanel.SetDock(close, Dock.Right);
        bottom.Children.Add(close);
        bottom.Children.Add(new TextBlock
        {
            Foreground = Dim, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Text = "En una terminal: Ctrl+Shift+Espacio, o el botón «Comandos» arriba a la derecha. Se sincronizan con tu cuenta.",
        });
        root.Children.Add(bottom);

        // ---- izquierda: lista
        var left = new DockPanel { Width = 270, Margin = new Thickness(0, 0, 14, 0) };
        DockPanel.SetDock(left, Dock.Left);
        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(leftButtons, Dock.Bottom);
        var add = new Button { Content = "Nuevo", Margin = new Thickness(0, 0, 6, 0) };
        var dup = new Button { Content = "Duplicar", Margin = new Thickness(0, 0, 6, 0) };
        var del = new Button { Content = "Eliminar" };
        leftButtons.Children.Add(add); leftButtons.Children.Add(dup); leftButtons.Children.Add(del);
        left.Children.Add(leftButtons);
        var list = new ListBox { BorderThickness = new Thickness(1) };
        list.SetResourceReference(Control.BackgroundProperty, "Bg");
        list.SetResourceReference(Control.ForegroundProperty, "Fg");
        list.SetResourceReference(Control.BorderBrushProperty, "Line");
        // selección con los colores de Melon (como el árbol de sesiones)
        list.Resources[SystemColors.HighlightBrushKey] = new SolidColorBrush(Color.FromRgb(0x37, 0x50, 0x3A));
        list.Resources[SystemColors.HighlightTextBrushKey] = Brushes.White;
        list.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = new SolidColorBrush(Color.FromRgb(0x2E, 0x3A, 0x2F));
        list.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6));
        System.Windows.Automation.AutomationProperties.SetName(list, "Comandos");
        left.Children.Add(list);
        root.Children.Add(left);

        // ---- derecha: edición
        var form = new Grid();
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 5; i++) form.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        void Put(UIElement e, int row, int col, int span = 1) { Grid.SetRow(e, row); Grid.SetColumn(e, col); Grid.SetColumnSpan(e, span); form.Children.Add(e); }
        Label L(string text) => new() { Content = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };

        var name = new TextBox { Margin = new Thickness(0, 3, 0, 3) };
        System.Windows.Automation.AutomationProperties.SetName(name, "Nombre");
        Put(L("Nombre"), 0, 0); Put(name, 0, 1);
        var group = new ComboBox { IsEditable = true, Margin = new Thickness(0, 3, 0, 3) };
        System.Windows.Automation.AutomationProperties.SetName(group, "Grupo");
        Put(L("Grupo"), 1, 0); Put(group, 1, 1);
        var text = new TextBox
        {
            AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 6, 0, 3),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), VerticalContentAlignment = VerticalAlignment.Top,
        };
        System.Windows.Automation.AutomationProperties.SetName(text, "Comando");
        var textLabel = L("Comando"); textLabel.VerticalAlignment = VerticalAlignment.Top; textLabel.Margin = new Thickness(0, 6, 8, 0);
        Put(textLabel, 2, 0); Put(text, 2, 1);
        var enter = new CheckBox { Content = new TextBlock { Text = "Ejecutarlo (mandar Enter al final). Si no, queda escrito para completarlo a mano.", TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 6, 0, 0) };
        Put(enter, 3, 1);
        Put(new TextBlock
        {
            Foreground = Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
            Text = "Puede tener varias líneas: cada una se manda como un Enter. Para datos que cambian, usá {{nombre}} o {{nombre:valor por defecto}}; "
                 + "Melon los pregunta al usarlo. Ejemplo: tail -n {{líneas:100}} -f /var/log/{{archivo:syslog}}",
        }, 4, 1);
        root.Children.Add(form);
        w.Content = root;

        SavedCommand? current = null;
        var loading = false;

        string Label(SavedCommand c) => (c.Group.Length > 0 ? c.Group + " · " : "") + c.DisplayName;
        void Fill(SavedCommand? keep)
        {
            loading = true;
            list.Items.Clear();
            foreach (var c in store.Sorted()) list.Items.Add(new ListBoxItem { Content = Label(c), Tag = c, ToolTip = c.Text });
            group.ItemsSource = store.Items.Select(c => c.Group).Where(g => g.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(g => g).ToList();
            loading = false;
            var item = list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag == keep) ?? list.Items.OfType<ListBoxItem>().FirstOrDefault();
            if (item != null) list.SelectedItem = item; else Show(null);
        }
        void Show(SavedCommand? c)
        {
            current = c;
            loading = true;
            form.IsEnabled = c != null;
            name.Text = c?.Name ?? "";
            group.Text = c?.Group ?? "";
            text.Text = c?.Text ?? "";
            enter.IsChecked = c?.Enter ?? true;
            loading = false;
            dup.IsEnabled = del.IsEnabled = c != null;
        }
        void Edited()
        {
            if (loading || current == null) return;
            current.Name = name.Text.Trim();
            current.Group = (group.Text ?? "").Trim();
            current.Text = text.Text;
            current.Enter = enter.IsChecked == true;
            changed = true;
            if (list.SelectedItem is ListBoxItem li) { li.Content = Label(current); li.ToolTip = current.Text; }
        }
        list.SelectionChanged += (_, _) => { if (!loading) Show((list.SelectedItem as ListBoxItem)?.Tag as SavedCommand); };
        name.TextChanged += (_, _) => Edited();
        text.TextChanged += (_, _) => Edited();
        group.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Edited()));
        group.SelectionChanged += (_, _) => Dispatcher().BeginInvoke(Edited);
        enter.Checked += (_, _) => Edited();
        enter.Unchecked += (_, _) => Edited();
        // Al terminar de editar el grupo o el nombre, reordenar la lista.
        name.LostKeyboardFocus += (_, _) => { if (changed) Fill(current); };
        group.LostKeyboardFocus += (_, _) => { if (changed && !group.IsKeyboardFocusWithin) Fill(current); };

        add.Click += (_, _) =>
        {
            var c = new SavedCommand { Name = "Comando nuevo", Group = current?.Group ?? "" };
            store.Items.Add(c);
            changed = true;
            Fill(c);
            name.Focus(); name.SelectAll();
        };
        dup.Click += (_, _) =>
        {
            if (current == null) return;
            var c = current.Clone(); c.Id = Guid.NewGuid().ToString("N"); c.Name += " (copia)";
            store.Items.Add(c);
            changed = true;
            Fill(c);
        };
        del.Click += (_, _) =>
        {
            if (current == null) return;
            if (MessageBox.Show(w, $"¿Eliminar «{current.DisplayName}»? Se borra también en tus otras PCs.", "Comandos guardados",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            store.Items.Remove(current);
            changed = true;
            Fill(null);
        };
        close.Click += (_, _) => w.Close();
        w.Closed += (_, _) =>
        {
            store.Items.RemoveAll(c => string.IsNullOrWhiteSpace(c.Text) && (string.IsNullOrWhiteSpace(c.Name) || c.Name == "Comando nuevo"));
            if (changed) store.Save();
        };
        w.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); };

        Fill(select);
        if (store.Items.Count == 0) add.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        w.ShowDialog();

        System.Windows.Threading.Dispatcher Dispatcher() => w.Dispatcher;
    }
}
