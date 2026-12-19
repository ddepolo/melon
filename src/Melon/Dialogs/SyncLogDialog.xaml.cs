using System.Collections.Specialized;
using System.Windows;
using Melon.Sync;

namespace Melon.Dialogs;

/// <summary>Registro de sincronización de esta PC (se actualiza en vivo).</summary>
public partial class SyncLogDialog : Window
{
    private readonly SyncLog _log;

    private SyncLogDialog(SyncLog log)
    {
        InitializeComponent();
        _log = log;
        List.ItemsSource = log.Entries;
        log.Entries.CollectionChanged += OnChanged;
        Closed += (_, _) => log.Entries.CollectionChanged -= OnChanged;
        Refresh();
    }

    public static void Show(Window owner, SyncLog log) => new SyncLogDialog(log) { Owner = owner }.ShowDialog();

    private void OnChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        EmptyText.Visibility = _log.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = _log.Entries.Count == 0 ? "" : $"{_log.Entries.Count} evento(s)";
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_log.Entries.Count == 0) return;
        if (MessageBox.Show(this, "¿Borrar todo el registro de esta PC?", "Registro", MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes) _log.Clear();
    }
}
