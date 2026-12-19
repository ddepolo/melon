using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Melon.Models;
using Melon.Services;
using Microsoft.Win32;

namespace Melon.Dialogs;

public partial class SessionDialog : Window
{
    private readonly SessionNode _source;
    private string _lastHost = "";

    private SessionDialog(SessionNode source)
    {
        InitializeComponent();
        _source = source;

        HostBox.Text = source.Host;
        _lastHost = source.Host;
        NameBox.Text = source.Name;
        PortBox.Text = source.Port.ToString(CultureInfo.InvariantCulture);
        UserBox.Text = source.Username;
        NotesBox.Text = source.Notes ?? "";
        AuthKey.IsChecked = source.Auth == SshAuth.PrivateKey;
        AuthPassword.IsChecked = source.Auth == SshAuth.Password;
        KeyFileBox.Text = source.KeyFile ?? "";

        SavePassword.IsChecked = source.ProtectedPassword != null;
        SavedHint.Visibility = source.ProtectedPassword != null ? Visibility.Visible : Visibility.Collapsed;
        SavePassphrase.IsChecked = source.ProtectedPassphrase != null;

        UserBox.TextChanged += (_, _) => UpdateUserHint();
        UpdateUserHint();
        Loaded += (_, _) => (string.IsNullOrEmpty(source.Host) ? HostBox : NameBox).Focus();
        _tunnels = new System.Collections.ObjectModel.ObservableCollection<TunnelSpec>(source.Tunnels?.Select(t => t.Clone()) ?? []);
        TunnelList.ItemsSource = _tunnels;
        _tunnels.CollectionChanged += (_, _) => NoTunnels.Visibility = _tunnels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoTunnels.Visibility = _tunnels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        JumpOptions.Fill(JumpCombo, source);
        UpdateAuthPanels();
    }

    private readonly System.Collections.ObjectModel.ObservableCollection<TunnelSpec> _tunnels;

    private void AddTunnel_Click(object sender, RoutedEventArgs e)
    {
        var t = TunnelDialog.Edit(this, new TunnelSpec(), HostBox.Text.Trim(), "Nuevo túnel");
        if (t != null) { _tunnels.Add(t); TunnelList.SelectedItem = t; }
    }

    private void EditTunnel_Click(object sender, RoutedEventArgs e)
    {
        if (TunnelList.SelectedItem is not TunnelSpec sel) return;
        var t = TunnelDialog.Edit(this, sel, HostBox.Text.Trim(), "Editar túnel");
        if (t == null) return;
        _tunnels[_tunnels.IndexOf(sel)] = t;
        TunnelList.SelectedItem = t;
    }

    private void RemoveTunnel_Click(object sender, RoutedEventArgs e)
    {
        if (TunnelList.SelectedItem is TunnelSpec sel) _tunnels.Remove(sel);
    }

    /// <summary>Edita una copia de la sesión. Si se acepta, devuelve la copia con los cambios.</summary>
    /// <param name="knownPassword">Contraseña ya usada (p. ej. en una conexión rápida) para ofrecer guardarla.</param>
    public static SessionNode? Edit(Window owner, SessionNode session, string title, string? knownPassword = null)
    {
        var d = new SessionDialog(session) { Owner = owner, Title = title };
        if (knownPassword != null) d.PasswordBox.Password = knownPassword; // se guarda sólo si se tilda
        return d.ShowDialog() == true ? d.Result : null;
    }

    private SessionNode? Result { get; set; }

    private void HostBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        // El nombre acompaña al host sólo mientras el usuario no le haya puesto uno propio.
        if (NameBox.Text.Length == 0 || NameBox.Text == _lastHost) NameBox.Text = HostBox.Text;
        _lastHost = HostBox.Text;
    }

    private void UpdateUserHint()
        => UserHint.Visibility = UserBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Auth_Changed(object sender, RoutedEventArgs e) => UpdateAuthPanels();

    private void UpdateAuthPanels()
    {
        if (PasswordPanel == null || KeyPanel == null) return; // durante InitializeComponent
        var key = AuthKey.IsChecked == true;
        PasswordPanel.Visibility = key ? Visibility.Collapsed : Visibility.Visible;
        KeyPanel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var dlg = new OpenFileDialog
        {
            Title = "Clave privada",
            Filter = "Claves privadas|id_*;*.pem;*.key;*.ppk|Todos los archivos|*.*",
            InitialDirectory = Directory.Exists(sshDir) ? sshDir : null,
        };
        if (dlg.ShowDialog(this) == true) KeyFileBox.Text = dlg.FileName;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        var user = UserBox.Text.Trim();
        if (host.Length == 0) { Warn("Falta el host.", HostBox); return; }
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            Warn("El puerto tiene que ser un número entre 1 y 65535.", PortBox);
            return;
        }
        var useKey = AuthKey.IsChecked == true;
        if (useKey && string.IsNullOrWhiteSpace(KeyFileBox.Text)) { Warn("Elegí el archivo de la clave privada.", KeyFileBox); return; }

        var r = _source.CloneSession();
        r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? host : NameBox.Text.Trim();
        r.Host = host;
        r.Port = port;
        r.Username = user;
        r.Auth = useKey ? SshAuth.PrivateKey : SshAuth.Password;
        r.KeyFile = useKey ? KeyFileBox.Text.Trim() : null;
        r.Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim();
        r.JumpId = JumpOptions.Selected(JumpCombo);
        r.Tunnels = _tunnels.Count > 0 ? _tunnels.Select(t => t.Clone()).ToList() : null;

        // Contraseña: vacía + "guardar" = conservar la existente.
        if (SavePassword.IsChecked == true)
        {
            if (PasswordBox.Password.Length > 0) r.ProtectedPassword = Secret.Protect(PasswordBox.Password);
        }
        else r.ProtectedPassword = null;

        if (useKey && SavePassphrase.IsChecked == true)
        {
            if (PassphraseBox.Password.Length > 0) r.ProtectedPassphrase = Secret.Protect(PassphraseBox.Password);
        }
        else r.ProtectedPassphrase = null;

        Result = r;
        DialogResult = true;
    }

    private void Warn(string text, System.Windows.Controls.Control focus)
    {
        MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        focus.Focus();
    }
}

/// <summary>Convierte un ancho en un margen izquierdo (para alinear checkboxes con los campos).</summary>
public sealed class LeftMargin : IValueConverter
{
    public static LeftMargin Instance { get; } = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => new Thickness(value is double w ? w : 0, 6, 0, 0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
