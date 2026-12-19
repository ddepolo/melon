using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using Melon.Models;
using Melon.Terminal;
using Microsoft.Win32;

namespace Melon.Dialogs;

/// <summary>Editar una sesión de terminal local, Telnet o puerto serie.</summary>
public partial class TermSessionDialog : Window
{
    private readonly SessionNode _source;
    private SessionNode? _result;

    private sealed record Choice<T>(T Value, string Text) { public override string ToString() => Text; }

    private TermSessionDialog(SessionNode source)
    {
        InitializeComponent();
        _source = source;
        var o = source.Term ?? new TermOptions();
        NameBox.Text = source.Name;
        NotesBox.Text = source.Notes ?? "";
        LocalPanel.Visibility = source.Kind == NodeKind.Local ? Visibility.Visible : Visibility.Collapsed;
        TelnetPanel.Visibility = source.Kind == NodeKind.Telnet ? Visibility.Visible : Visibility.Collapsed;
        SerialPanel.Visibility = source.Kind == NodeKind.Serial ? Visibility.Visible : Visibility.Collapsed;
        LinePanel.Visibility = source.Kind == NodeKind.Local ? Visibility.Collapsed : Visibility.Visible;
        TelnetWarn.Visibility = source.Kind == NodeKind.Telnet ? Visibility.Visible : Visibility.Collapsed;

        // terminal local
        var shells = ConPtyBackend.AvailableShells().ToList();
        if (!shells.Contains(o.Shell)) shells.Insert(0, o.Shell);
        ShellCombo.ItemsSource = shells.Select(s => new Choice<string>(s, TermOptions.ShellName(s))).ToList();
        ShellCombo.SelectedIndex = shells.IndexOf(o.Shell);
        CommandBox.Text = o.Command ?? "";
        DirBox.Text = o.WorkingDir ?? "";

        // Telnet
        HostBox.Text = source.Kind == NodeKind.Telnet ? source.Host : "";
        PortBox.Text = (source.Port > 0 ? source.Port : 23).ToString();

        // serie
        var ports = SerialPort.GetPortNames().Order().ToList();
        if (source.Kind == NodeKind.Serial && source.Host.Length > 0 && !ports.Contains(source.Host)) ports.Insert(0, source.Host);
        ComCombo.ItemsSource = ports;
        ComCombo.Text = source.Kind == NodeKind.Serial ? source.Host : ports.FirstOrDefault() ?? "COM1";
        BaudCombo.ItemsSource = new[] { 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200, 230400 };
        BaudCombo.Text = o.BaudRate.ToString();
        DataBitsCombo.ItemsSource = new[] { 5, 6, 7, 8 };
        DataBitsCombo.SelectedItem = o.DataBits;
        ParityCombo.ItemsSource = new[]
        {
            new Choice<SerialParity>(SerialParity.None, "sin paridad"), new Choice<SerialParity>(SerialParity.Even, "par"),
            new Choice<SerialParity>(SerialParity.Odd, "impar"), new Choice<SerialParity>(SerialParity.Mark, "marca"),
            new Choice<SerialParity>(SerialParity.Space, "espacio"),
        };
        ParityCombo.SelectedItem = ((IEnumerable<Choice<SerialParity>>)ParityCombo.ItemsSource).First(c => c.Value == o.Parity);
        StopBitsCombo.ItemsSource = new[]
        {
            new Choice<SerialStopBits>(SerialStopBits.One, "1"), new Choice<SerialStopBits>(SerialStopBits.OnePointFive, "1,5"),
            new Choice<SerialStopBits>(SerialStopBits.Two, "2"),
        };
        StopBitsCombo.SelectedItem = ((IEnumerable<Choice<SerialStopBits>>)StopBitsCombo.ItemsSource).First(c => c.Value == o.StopBits);
        FlowCombo.ItemsSource = new[]
        {
            new Choice<SerialFlow>(SerialFlow.None, "Ninguno"), new Choice<SerialFlow>(SerialFlow.XOnXOff, "XON/XOFF (software)"),
            new Choice<SerialFlow>(SerialFlow.RtsCts, "RTS/CTS (hardware)"),
        };
        FlowCombo.SelectedItem = ((IEnumerable<Choice<SerialFlow>>)FlowCombo.ItemsSource).First(c => c.Value == o.Flow);

        // Telnet y serie
        EnterCombo.ItemsSource = new[] { new Choice<string>("\r", "CR"), new Choice<string>("\r\n", "CR LF") };
        var enter = o.EnterSends ?? (source.Kind == NodeKind.Telnet ? "\r\n" : "\r");
        EnterCombo.SelectedIndex = enter == "\r\n" ? 1 : 0;
        LocalEchoBox.IsChecked = o.LocalEcho;

        UpdateLocal();
        Loaded += (_, _) => (source.Kind == NodeKind.Telnet && HostBox.Text.Length == 0 ? HostBox : (Control)NameBox).Focus();
    }

    /// <summary>Edita una copia de la sesión. Si se acepta, devuelve la copia con los cambios.</summary>
    public static SessionNode? Edit(Window owner, SessionNode session, string title)
    {
        var d = new TermSessionDialog(session) { Owner = owner, Title = title };
        return d.ShowDialog() == true ? d._result : null;
    }

    private string Shell => (ShellCombo.SelectedItem as Choice<string>)?.Value ?? "powershell";

    private void ShellCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLocal();

    private void UpdateLocal()
    {
        if (CommandBox == null) return;
        var shell = Shell;
        bool needsCommand = shell is "custom" or "wsl";
        CommandBox.Visibility = CommandLabel.Visibility = needsCommand ? Visibility.Visible : Visibility.Collapsed;
        CommandLabel.Content = shell == "wsl" ? "Opciones" : "Comando";
        LocalHint.Text = shell switch
        {
            "wsl" => "Opcional: «-d Ubuntu» para elegir la distribución, o vacío para la predeterminada.",
            "custom" => "Cualquier programa de consola, por ejemplo «python» o «C:\\Herramientas\\cli.exe --interactivo».",
            _ => "",
        };
        LocalHint.Visibility = LocalHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Carpeta inicial" };
        if (Directory.Exists(DirBox.Text)) dlg.InitialDirectory = DirBox.Text;
        if (dlg.ShowDialog(this) == true) DirBox.Text = dlg.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var r = _source.CloneSession();
        r.Id = _source.Id;
        var o = r.Term ??= new TermOptions();
        r.Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim();
        string defaultName;
        switch (r.Kind)
        {
            case NodeKind.Local:
                o.Shell = Shell;
                o.Command = string.IsNullOrWhiteSpace(CommandBox.Text) ? null : CommandBox.Text.Trim();
                o.WorkingDir = string.IsNullOrWhiteSpace(DirBox.Text) ? null : DirBox.Text.Trim();
                if (o.Shell == "custom" && o.Command == null) { Warn("Escribí el comando a ejecutar.", CommandBox); return; }
                if (o.WorkingDir != null && !Directory.Exists(o.WorkingDir)) { Warn("La carpeta inicial no existe.", DirBox); return; }
                r.Host = "";
                defaultName = TermOptions.ShellName(o.Shell);
                break;
            case NodeKind.Telnet:
                r.Host = HostBox.Text.Trim();
                if (r.Host.Length == 0) { Warn("Escribí el equipo (nombre o IP).", HostBox); return; }
                if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535) { Warn("El puerto tiene que ser un número entre 1 y 65535.", PortBox); return; }
                r.Port = port;
                defaultName = r.Host;
                break;
            default:
                r.Host = ComCombo.Text.Trim().ToUpperInvariant();
                if (!System.Text.RegularExpressions.Regex.IsMatch(r.Host, @"^COM\d+$")) { Warn("El puerto es COM y un número, por ejemplo COM3.", ComCombo); return; }
                if (!int.TryParse(BaudCombo.Text, out var baud) || baud is < 50 or > 4_000_000) { Warn("La velocidad tiene que ser un número de baudios, por ejemplo 9600.", BaudCombo); return; }
                o.BaudRate = baud;
                o.DataBits = DataBitsCombo.SelectedItem is int db ? db : 8;
                o.Parity = (ParityCombo.SelectedItem as Choice<SerialParity>)?.Value ?? SerialParity.None;
                o.StopBits = (StopBitsCombo.SelectedItem as Choice<SerialStopBits>)?.Value ?? SerialStopBits.One;
                o.Flow = (FlowCombo.SelectedItem as Choice<SerialFlow>)?.Value ?? SerialFlow.None;
                defaultName = $"{r.Host} ({baud})";
                break;
        }
        if (r.Kind != NodeKind.Local)
        {
            o.EnterSends = (EnterCombo.SelectedItem as Choice<string>)?.Value;
            o.LocalEcho = LocalEchoBox.IsChecked == true;
        }
        r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? defaultName : NameBox.Text.Trim();
        _result = r;
        DialogResult = true;
    }

    private void Warn(string text, Control focus)
    {
        MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        focus.Focus();
    }
}
