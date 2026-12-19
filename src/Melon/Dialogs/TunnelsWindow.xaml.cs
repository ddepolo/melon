using System.Collections.Specialized;
using System.Windows;
using System.Windows.Input;
using Melon.Models;
using Melon.Services;
using Melon.Ssh;

namespace Melon.Dialogs;

/// <summary>Todos los túneles guardados, con su estado; se arrancan y detienen desde acá.</summary>
public partial class TunnelsWindow : Window
{
    private static TunnelsWindow? _open;
    private readonly Action _save;
    private readonly TunnelManager _mgr = TunnelManager.Instance;

    private TunnelsWindow(Action save)
    {
        InitializeComponent();
        _save = save;
        List.ItemsSource = _mgr.Entries;
        _mgr.Entries.CollectionChanged += OnEntriesChanged;
        Closed += (_, _) => { _mgr.Entries.CollectionChanged -= OnEntriesChanged; _open = null; };
        UpdateButtons();
    }

    /// <summary>Abre la ventana (o trae al frente la que ya estaba abierta).</summary>
    public static void ShowFor(Window owner, Action save, SessionNode? select = null)
    {
        if (_open == null)
        {
            _open = new TunnelsWindow(save);
            if (owner.IsVisible) _open.Owner = owner;
            else _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _open.Show();
        }
        else
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
        }
        if (select != null)
            _open.List.SelectedItem = TunnelManager.Instance.ForSession(select).FirstOrDefault();
    }

    private void OnEntriesChanged(object? s, NotifyCollectionChangedEventArgs e) => UpdateButtons();

    private TunnelEntry? Selected => List.SelectedItem as TunnelEntry;

    private void List_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        EmptyText.Visibility = _mgr.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EditButton.IsEnabled = CopyButton.IsEnabled = DeleteButton.IsEnabled = Selected != null;
    }

    private static TunnelEntry? EntryOf(object sender) => (sender as FrameworkElement)?.DataContext as TunnelEntry;

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is { } entry) _ = _mgr.StartAsync(entry);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is { } entry) _mgr.Stop(entry);
    }

    private void StopAll_Click(object sender, RoutedEventArgs e) => _mgr.StopAll();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindButton(d)) return; // doble clic en Iniciar/Detener
        Edit_Click(sender, e);
    }

    private static bool FindButton(DependencyObject? d)
    {
        for (; d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
        {
            if (d is System.Windows.Controls.Button) return true;
            if (d is System.Windows.Controls.ListViewItem) return false;
        }
        return false;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var sessions = SessionStore.Main?.Root.Descendants().Where(n => n.IsSsh)
            .OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList() ?? [];
        if (sessions.Count == 0)
        {
            MessageBox.Show(this, "Primero creá una sesión SSH: el túnel pasa por ese servidor.", Title);
            return;
        }
        var created = TunnelDialog.Create(this, sessions, Selected?.Session);
        if (created is not var (node, spec)) return;
        (node.Tunnels ??= new()).Add(spec);
        _save();
        List.SelectedItem = _mgr.Entries.FirstOrDefault(x => x.Spec.Id == spec.Id);
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry || entry.Session.Tunnels is not { } list) return;
        var i = list.FindIndex(t => t.Id == entry.Spec.Id);
        if (i < 0) return;
        var edited = TunnelDialog.Edit(this, list[i], entry.Session.Host, $"Editar túnel · {entry.Session.Name}");
        if (edited == null) return;
        list[i] = edited;
        _save(); // si estaba prendido, se rearma con los datos nuevos
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        if (MessageBox.Show(this, $"¿Eliminar el túnel \"{entry.Spec.DisplayName}\" de la sesión {entry.Session.Name}?",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _mgr.Stop(entry);
        entry.Session.Tunnels?.RemoveAll(t => t.Id == entry.Spec.Id);
        if (entry.Session.Tunnels is { Count: 0 }) entry.Session.Tunnels = null;
        _save();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        try { Clipboard.SetText($"localhost:{entry.Spec.BindPort}"); } catch { /* portapapeles ocupado */ }
    }
}
