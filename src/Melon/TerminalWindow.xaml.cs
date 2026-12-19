using System.Windows;
using Melon.Services;
using Melon.Terminal;

namespace Melon;

/// <summary>Ventana independiente con una sola terminal (para trabajar con varios servidores a la vista).</summary>
public partial class TerminalWindow : Window
{
    private readonly MainWindow _main;
    private bool _released;

    public SessionTab Tab { get; }

    public TerminalWindow(MainWindow main, SessionTab tab)
    {
        InitializeComponent();
        _main = main;
        Tab = tab;
        DataContext = tab;
        tab.OwnerWindow = () => this;
        tab.Root.Visibility = Visibility.Visible;
        Host.Children.Add(tab.Root);
        FilesToggle.IsChecked = tab.FilesVisible;
        UpdateButtons();
        tab.PropertyChanged += Tab_PropertyChanged;
        Activated += (_, _) => Tab.Focus();
        Closed += (_, _) => { Tab.PropertyChanged -= Tab_PropertyChanged; if (!_released) _main.OnDetachedClosed(this); };
    }

    /// <summary>Panel al que van las acciones (en una pestaña dividida, el activo).</summary>
    private SessionTab Pane => Tab is SplitTab s ? s.Leaf : Tab;

    private void Tab_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        FilesToggle.Visibility = Tab.SupportsFiles ? Visibility.Visible : Visibility.Collapsed;
        FilesToggle.IsChecked = Tab.FilesVisible;
        FullScreenButton.Visibility = Pane is Rdp.RdpTab ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Saca el contenido (sin cortar la conexión) y cierra la ventana.</summary>
    internal void ReleaseAndClose()
    {
        _released = true;
        Host.Children.Remove(Tab.Root);
        Close();
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        Tab.Disconnect();
        _ = Tab.ConnectAsync();
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (Pane is Rdp.RdpTab { CanFullScreen: true } rdp) rdp.EnterFullScreen();
    }

    private void FilesToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (Tab == null || Tab.FilesVisible == (FilesToggle.IsChecked == true)) return;
        Tab.FilesVisible = FilesToggle.IsChecked == true;
        AppSettings.Current.FilesPanelOpen = Tab.FilesVisible;
        AppSettings.Current.Save();
    }

    private async void AttachBack_Click(object sender, RoutedEventArgs e) => await _main.AttachBackAsync(this);
}
