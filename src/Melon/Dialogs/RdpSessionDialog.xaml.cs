using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Melon.Models;
using Melon.Services;

namespace Melon.Dialogs;

/// <summary>Alta y edición de una sesión de Escritorio remoto (RDP).</summary>
public partial class RdpSessionDialog : Window
{
    private readonly SessionNode _source;
    private string _lastHost = "";

    private RdpSessionDialog(SessionNode source)
    {
        InitializeComponent();
        _source = source;
        var o = source.Rdp ?? new RdpOptions();

        HostBox.Text = source.Host;
        _lastHost = source.Host;
        NameBox.Text = source.Name;
        PortBox.Text = source.Port.ToString(CultureInfo.InvariantCulture);
        UserBox.Text = source.Username;
        NotesBox.Text = source.Notes ?? "";
        SavePassword.IsChecked = source.ProtectedPassword != null;
        SavedHint.Visibility = source.ProtectedPassword != null ? Visibility.Visible : Visibility.Collapsed;

        Select(DisplayCombo, o.Display.ToString());
        WidthBox.Text = o.Width.ToString(CultureInfo.InvariantCulture);
        HeightBox.Text = o.Height.ToString(CultureInfo.InvariantCulture);
        ClipboardCheck.IsChecked = o.Clipboard;
        DrivesCheck.IsChecked = o.Drives;
        PrintersCheck.IsChecked = o.Printers;
        Select(AudioCombo, o.Audio.ToString());
        AdminCheck.IsChecked = o.Admin;
        JumpOptions.Fill(JumpCombo, source);

        UserBox.TextChanged += (_, _) => UpdateUserHint();
        UpdateUserHint();
        Loaded += (_, _) => (string.IsNullOrEmpty(source.Host) ? HostBox : NameBox).Focus();
    }

    /// <summary>Edita una copia de la sesión. Si se acepta, devuelve la copia con los cambios.</summary>
    public static SessionNode? Edit(Window owner, SessionNode session, string title, string? knownPassword = null)
    {
        var d = new RdpSessionDialog(session) { Owner = owner, Title = title };
        if (knownPassword != null) d.PasswordBox.Password = knownPassword; // se guarda sólo si se tilda
        return d.ShowDialog() == true ? d.Result : null;
    }

    private SessionNode? Result { get; set; }

    private static void Select(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem i in combo.Items) i.IsSelected = (string)i.Tag == tag;
        if (combo.SelectedIndex < 0) combo.SelectedIndex = 0;
    }

    private static T Selected<T>(ComboBox combo) where T : struct, Enum
        => Enum.Parse<T>((string)((ComboBoxItem)combo.SelectedItem).Tag);

    private void DisplayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FixedPanel == null) return; // durante InitializeComponent
        FixedPanel.Visibility = Selected<RdpDisplay>(DisplayCombo) == RdpDisplay.Fixed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HostBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // El nombre acompaña al equipo sólo mientras el usuario no le haya puesto uno propio.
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
            Warn("El puerto tiene que ser un número entre 1 y 65535.", PortBox);
            return;
        }
        var display = Selected<RdpDisplay>(DisplayCombo);
        int w = 0, h = 0;
        if (display == RdpDisplay.Fixed &&
            (!int.TryParse(WidthBox.Text.Trim(), out w) || !int.TryParse(HeightBox.Text.Trim(), out h) ||
             w is < 200 or > 8192 || h is < 200 or > 8192))
        {
            Warn("El tamaño fijo tiene que ser de 200 a 8192 píxeles de ancho y de alto.", WidthBox);
            return;
        }

        var r = _source.CloneSession();
        r.Kind = NodeKind.Rdp;
        r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? host : NameBox.Text.Trim();
        r.Host = host;
        r.Port = port;
        r.Username = UserBox.Text.Trim();
        r.Auth = SshAuth.Password;
        r.KeyFile = null;
        r.ProtectedPassphrase = null;
        r.Tunnels = null;
        r.Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim();
        r.JumpId = JumpOptions.Selected(JumpCombo);
        var o = r.Rdp ?? new RdpOptions();
        o.Display = display;
        if (display == RdpDisplay.Fixed) { o.Width = w; o.Height = h; }
        o.Clipboard = ClipboardCheck.IsChecked == true;
        o.Drives = DrivesCheck.IsChecked == true;
        o.Printers = PrintersCheck.IsChecked == true;
        o.Audio = Selected<RdpAudio>(AudioCombo);
        o.Admin = AdminCheck.IsChecked == true;
        r.Rdp = o;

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
