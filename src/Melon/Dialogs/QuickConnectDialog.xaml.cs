using System.Text.RegularExpressions;
using System.Windows;
using Melon.Models;
using Microsoft.Win32;

namespace Melon.Dialogs;

public partial class QuickConnectDialog : Window
{
    private static readonly Regex Destination = new(
        @"^\s*(?:ssh\s+)?(?:(?<user>[^@\s]+)@)?(?<host>\[[^\]]+\]|[^:\s@]+)(?::(?<port>\d{1,5}))?\s*$",
        RegexOptions.Compiled);

    private SessionNode? _result;

    private QuickConnectDialog(string folderName, string? text)
    {
        InitializeComponent();
        DestBox.Text = text?.Trim() ?? "";
        DestHint.Visibility = DestBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveBox.Content = $"Guardar también en Sesiones ({folderName})";
        DestBox.TextChanged += (_, _) =>
            DestHint.Visibility = DestBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => { DestBox.Focus(); DestBox.CaretIndex = DestBox.Text.Length; };
    }

    /// <summary>Devuelve una sesión (sin guardar) y si el usuario pidió guardarla.</summary>
    public static (SessionNode session, bool save)? Ask(Window owner, string folderName, string? text = null)
    {
        var d = new QuickConnectDialog(folderName, text) { Owner = owner };
        return d.ShowDialog() == true && d._result != null ? (d._result, d.SaveBox.IsChecked == true) : null;
    }

    /// <summary>Interpreta "usuario@host:puerto" (también "ssh usuario@host" y "[ipv6]:puerto").</summary>
    public static bool TryParse(string text, out string user, out string host, out int port)
    {
        user = host = "";
        port = 22;
        var m = Destination.Match(text);
        if (!m.Success) return false;
        user = m.Groups["user"].Value;
        host = m.Groups["host"].Value.Trim('[', ']');
        if (m.Groups["port"].Success && (!int.TryParse(m.Groups["port"].Value, out port) || port is < 1 or > 65535))
            return false;
        return host.Length > 0;
    }

    private static readonly Regex RdpPrefix = new(@"^\s*(?:rdp://|rdp\s+|mstsc\s+(?:/v:)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TelnetPrefix = new(@"^\s*(?:telnet://|telnet\s+)",RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VncPrefix = new(@"^\s*(?:vnc://|vnc\s+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Destino del campo de conexión rápida: lo mismo que <see cref="TryParse"/> (SSH), o Escritorio remoto
    /// si empieza con "rdp " / "rdp://" / "mstsc /v:" (puerto 3389 por defecto).
    /// </summary>
    public static bool TryParseTarget(string text, out NodeKind kind, out string user, out string host, out int port)
    {
        kind = NodeKind.Ssh;
        var m = RdpPrefix.Match(text);
        if (m.Success)
        {
            kind = NodeKind.Rdp;
            text = text[m.Length..];
        }
        else if (TelnetPrefix.Match(text) is { Success: true } tm)
        {
            kind = NodeKind.Telnet;
            text = text[tm.Length..];
        }
        bool vncUri = false;
        if (VncPrefix.Match(text) is { Success: true } vm)
        {
            kind = NodeKind.Vnc;
            vncUri = vm.Value.Contains("://");
            text = text[vm.Length..].TrimEnd('/');
        }
        if (!TryParse(text, out user, out host, out port)) return false;
        var explicitPort = Destination.Match(text).Groups["port"].Success;
        if (kind != NodeKind.Ssh && !explicitPort) port = SessionNode.DefaultPortOf(kind);
        // "vnc equipo:1" es la pantalla 1 (puerto 5901), como en los visores VNC; en vnc:// va el puerto.
        else if (kind == NodeKind.Vnc && !vncUri && port < 100) port = 5900 + port;
        return true;
    }

    private void Auth_Changed(object sender, RoutedEventArgs e)
    {
        if (KeyRow == null) return;
        var key = AuthKey.IsChecked == true;
        KeyRow.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        if (key && KeyFileBox.Text.Length == 0)
        {
            var def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519");
            if (File.Exists(def)) KeyFileBox.Text = def;
        }
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var dlg = new OpenFileDialog
        {
            Title = "Clave privada",
            Filter = "Claves privadas|id_*;*.pem;*.key|Todos los archivos|*.*",
            InitialDirectory = Directory.Exists(sshDir) ? sshDir : null,
        };
        if (dlg.ShowDialog(this) == true) KeyFileBox.Text = dlg.FileName;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParse(DestBox.Text, out var user, out var host, out var port))
        {
            MessageBox.Show(this, "Escribí el destino como usuario@host, host o usuario@host:puerto.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            DestBox.Focus();
            return;
        }
        var useKey = AuthKey.IsChecked == true;
        if (useKey && !File.Exists(KeyFileBox.Text.Trim()))
        {
            MessageBox.Show(this, "No se encuentra el archivo de la clave privada.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
            KeyFileBox.Focus();
            return;
        }

        var name = port == 22 ? host : $"{host}:{port}";
        _result = new SessionNode
        {
            Kind = NodeKind.Ssh,
            Name = string.IsNullOrEmpty(user) ? name : $"{user}@{name}",
            Host = host,
            Port = port,
            Username = user,
            Auth = useKey ? SshAuth.PrivateKey : SshAuth.Password,
            KeyFile = useKey ? KeyFileBox.Text.Trim() : null,
        };
        DialogResult = true;
    }
}
