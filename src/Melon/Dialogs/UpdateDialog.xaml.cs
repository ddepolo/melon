using System.Windows;
using System.Windows.Media;
using Melon.Update;

namespace Melon.Dialogs;

/// <summary>Versión actual, instalar (si es una copia suelta) y buscar / aplicar actualizaciones.</summary>
public partial class UpdateDialog : Window
{
    private UpdateInfo? _available;
    private readonly Func<int> _openConnections;
    private readonly Action _closeForUpdate;
    private CancellationTokenSource? _cts;

    private UpdateDialog(UpdateInfo? available, Func<int> openConnections, Action closeForUpdate)
    {
        InitializeComponent();
        _available = available;
        _openConnections = openConnections;
        _closeForUpdate = closeForUpdate;
        VersionLine.Text = $"Melon {Updater.Current.ToString(3)}";
        StateLine.Text = Updater.IsDevBuild ? "Versión de desarrollo (dotnet run): no se instala ni se actualiza."
            : Updater.IsInstalled ? $"Instalado en {Updater.InstallDir}"
            : Updater.InstallExists ? $"Copia sin instalar. Ya hay una instalación en {Updater.InstallDir}."
            : "Copia sin instalar.";
        InstallPanel.Visibility = !Updater.IsDevBuild && !Updater.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanel.Visibility = Updater.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        ShowAvailable();
        Closed += (_, _) => _cts?.Cancel();
    }

    public static void Show(Window owner, UpdateInfo? available, Func<int> openConnections, Action closeForUpdate)
        => new UpdateDialog(available, openConnections, closeForUpdate) { Owner = owner }.ShowDialog();

    private void ShowAvailable()
    {
        if (_available == null)
        {
            UpdateTitle.Text = "Buscá si hay una versión nueva.";
            UpdateNotes.Visibility = Visibility.Collapsed;
            UpdateButton.Visibility = Visibility.Collapsed;
            return;
        }
        UpdateTitle.Text = $"Hay una versión nueva: {_available.Version.ToString(3)}" +
                           (_available.Published > DateTime.MinValue ? $" ({_available.Published.ToLocalTime():dd/MM/yyyy})" : "") +
                           $" · {_available.Size / 1024.0 / 1024:0.#} MB";
        UpdateNotes.Text = string.IsNullOrWhiteSpace(_available.Notes) ? "" : _available.Notes;
        UpdateNotes.Visibility = UpdateNotes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Visibility = Visibility.Visible;
    }

    private void ShowMessage(string? text, bool error = false)
    {
        Message.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        Message.Text = text ?? "";
        Message.Foreground = error ? Brushes.IndianRed : (Brush)FindResource("FgDim");
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        ShowMessage("Buscando…");
        try
        {
            _available = await Updater.CheckAsync();
            ShowAvailable();
            ShowMessage(_available == null ? "Tenés la última versión." : null);
        }
        catch (Exception ex) { ShowMessage("No se pudo buscar: " + ex.Message, true); }
        finally { CheckButton.IsEnabled = true; }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_available == null) return;
        var open = _openConnections();
        if (open > 0 && MessageBox.Show(this,
                $"Para actualizar, Melon se cierra y se vuelve a abrir solo. Se van a cortar {open} conexión(es) abierta(s).\n\n¿Seguir?",
                "Actualizar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        UpdateButton.IsEnabled = CheckButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        ShowMessage("Descargando…");
        _cts = new CancellationTokenSource();
        try
        {
            await Updater.PrepareUpdateAsync(_available, new Progress<double>(p => Progress.Value = p), _cts.Token);
            ShowMessage("Listo. Melon se reinicia…");
            await Task.Delay(400);
            _closeForUpdate();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowMessage("No se pudo actualizar: " + ex.Message, true);
            UpdateButton.IsEnabled = CheckButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Updater.Install(DesktopShortcut.IsChecked == true);
            // La copia instalada ya se abrió: cerrar ésta.
            _closeForUpdate();
        }
        catch (Exception ex) { ShowMessage("No se pudo instalar: " + ex.Message, true); }
    }

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { Clipboard.SetText(e.Uri.AbsoluteUri); ShowMessage("No se pudo abrir el navegador: se copió la dirección.", false); }
        e.Handled = true;
    }

    /// <summary>Muestra el archivo LICENSE.txt que va junto al programa.</summary>
    private void License_Click(object sender, RoutedEventArgs e)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "LICENSE.txt");
        if (!File.Exists(file)) { ShowMessage("Licencia MIT. Copyright (c) 2026 Diego Depolo.", false); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{file}\"") { UseShellExecute = true }); }
        catch (Exception ex) { ShowMessage("No se pudo abrir la licencia: " + ex.Message, true); }
    }
}
