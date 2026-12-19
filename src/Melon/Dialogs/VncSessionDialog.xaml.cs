using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Melon.Models;
using Melon.Services;

namespace Melon.Dialogs;

/// <summary>Alta y edición de una sesión VNC.</summary>
public partial class VncSessionDialog : Window
{
    private readonly SessionNode _source;
    private string _lastHost = "";

    private VncSessionDialog(SessionNode source)
    {
        InitializeComponent();
        _source = source;
        var o = source.Vnc ?? new VncOptions();

        HostBox.Text = source.Host;
        _lastHost = source.Host;
        NameBox.Text = source.Name;
        PortBox.Text = source.Port.ToString(CultureInfo.InvariantCulture);
        UserBox.Text = source.Username;
        NotesBox.Text = source.Notes ?? "";
        SavePassword.IsChecked = source.ProtectedPassword != null;
        SavedHint.Visibility = source.ProtectedPassword != null ? Visibility.Visible : Visibility.Collapsed;

        Select(ScaleCombo, o.Scale.ToString());
        Select(QualityCombo, o.Quality >= 8 ? "9" : o.Quality <= 3 ? "2" : "6");
        ClipboardCheck.IsChecked = o.Clipboard;
        SharedCheck.IsChecked = o.Shared;
        ViewOnlyCheck.IsChecked = o.ViewOnly;
        JumpOptions.Fill(JumpCombo, source);

        UserBox.TextChanged += (_, _) => UpdateUserHint();
        UpdateUserHint();
        Loaded += (_, _) => (string.IsNullOrEmpty(source.Host) ? HostBox : NameBox).Focus();
    }

    /// <summary>Edita una copia de la sesión. Si se acepta, devuelve la copia con los cambios.</summary>
    public static SessionNode? Edit(Window owner, SessionNode session, string title, string? knownPassword = null)
    {
        var d = new VncSessionDialog(session) { Title = title };
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (knownPassword != null) d.PasswordBox.Password = knownPassword; // se guarda sólo si se tilda
        return d.ShowDialog() == true ? d.Result : null;
    }

    private SessionNode? Result { get; set; }

    private static void Select(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem i in combo.Items) i.IsSelected = (string)i.Tag == tag;
        if (combo.SelectedIndex < 0) combo.SelectedIndex = 0;
    }

    private static string TagOf(ComboBox combo) => (string)((ComboBoxItem)combo.SelectedItem).Tag;

    private void HostBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NameBox.Text.Length == 0 || NameBox.Text == _lastHost) NameBox.Text = HostBox.Text;
        _lastHost = HostBox.Text;
    }

    private void UpdateUserHint()
        => UserHint.Visibility = UserBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0) { Warn("Falta el equipo (nombre o IP).", HostBox); return; }
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            Warn("El puerto tiene que ser un número entre 1 y 65535 (5900 es la pantalla :0).", PortBox);
            return;
        }

        var r = _source.CloneSession();
        r.Kind = NodeKind.Vnc;
        r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? host : NameBox.Text.Trim();
        r.Host = host;
        r.Port = port;
        r.Username = UserBox.Text.Trim();
        r.Auth = SshAuth.Password;
        r.KeyFile = null;
        r.ProtectedPassphrase = null;
        r.Tunnels = null;
        r.Rdp = null;
        r.Term = null;
        r.Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim();
        r.JumpId = JumpOptions.Selected(JumpCombo);
        var o = r.Vnc ?? new VncOptions();
        o.Scale = Enum.Parse<VncScale>(TagOf(ScaleCombo));
        o.Quality = int.Parse(TagOf(QualityCombo), CultureInfo.InvariantCulture);
        o.Compression = o.Quality <= 3 ? 6 : 2;
        o.Clipboard = ClipboardCheck.IsChecked == true;
        o.Shared = SharedCheck.IsChecked == true;
        o.ViewOnly = ViewOnlyCheck.IsChecked == true;
        r.Vnc = o;

        // Contraseña: vacía + "guardar" = conservar la existente.
        if (SavePassword.IsChecked == true)
        {
            if (PasswordBox.Password.Length > 0) r.ProtectedPassword = Secret.Protect(PasswordBox.Password);
        }
        else r.ProtectedPassword = null;

        Result = r;
        DialogResult = true;
    }

    private void Warn(string text, Control focus)
    {
        MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        focus.Focus();
    }
}
