using System.Windows;
using System.Windows.Controls;
using Melon.Models;

namespace Melon.Dialogs;

public partial class TunnelDialog : Window
{
    private readonly TunnelSpec _source;
    private bool _ready;

    private TunnelDialog(TunnelSpec source, string sessionHost)
    {
        InitializeComponent();
        _source = source;
        _host = sessionHost;

        NameBox.Text = source.Name ?? "";
        KindLocal.IsChecked = source.Kind == TunnelKind.Local;
        KindRemote.IsChecked = source.Kind == TunnelKind.Remote;
        KindDynamic.IsChecked = source.Kind == TunnelKind.Dynamic;
        BindPortBox.Text = source.BindPort > 0 ? source.BindPort.ToString() : "";
        OpenBind.IsChecked = source.BindHost is "0.0.0.0" or "*";
        DestHostBox.Text = source.DestHost;
        DestPortBox.Text = source.DestPort > 0 ? source.DestPort.ToString() : "";
        foreach (ComboBoxItem i in StartCombo.Items) i.IsSelected = (string)i.Tag == source.Start.ToString();

        NameBox.TextChanged += (_, _) => NameHint.Visibility = NameBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NameHint.Visibility = NameBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => BindPortBox.Focus();
        _ready = true;
        Update();
    }

    private string _host;

    /// <summary>Edita una copia del túnel. Devuelve la copia con los cambios, o null si se canceló.</summary>
    public static TunnelSpec? Edit(Window owner, TunnelSpec spec, string sessionHost, string title = "Túnel")
    {
        var d = new TunnelDialog(spec, sessionHost) { Owner = owner, Title = title };
        return d.ShowDialog() == true ? d._result : null;
    }

    /// <summary>Túnel nuevo eligiendo también la sesión (desde la ventana de túneles).</summary>
    public static (SessionNode session, TunnelSpec spec)? Create(Window owner, IReadOnlyList<SessionNode> sessions, SessionNode? preselect)
    {
        var d = new TunnelDialog(new TunnelSpec(), preselect?.Host ?? "") { Owner = owner, Title = "Nuevo túnel" };
        d.SessionLabel.Visibility = d.SessionCombo.Visibility = Visibility.Visible;
        d.SessionCombo.ItemsSource = sessions;
        d.SessionCombo.SelectedItem = preselect ?? sessions.FirstOrDefault();
        d.SessionCombo.SelectionChanged += (_, _) =>
        {
            d._host = (d.SessionCombo.SelectedItem as SessionNode)?.Host ?? "";
            d.Update();
        };
        if (d.ShowDialog() != true || d.SessionCombo.SelectedItem is not SessionNode s) return null;
        return (s, d._result!);
    }

    private TunnelSpec? _result;

    private TunnelKind Kind => KindRemote.IsChecked == true ? TunnelKind.Remote
        : KindDynamic.IsChecked == true ? TunnelKind.Dynamic : TunnelKind.Local;

    private void Changed(object sender, RoutedEventArgs e) => Update();

    private void Update()
    {
        if (!_ready) return;
        var kind = Kind;
        var server = string.IsNullOrWhiteSpace(_host) ? "el servidor" : _host;
        DestLabel.Visibility = DestPanel.Visibility = kind == TunnelKind.Dynamic ? Visibility.Collapsed : Visibility.Visible;
        switch (kind)
        {
            case TunnelKind.Local:
                KindHelp.Text = $"Abre un puerto en esta PC que lleva a un servicio al que llega {server}: una base de datos, " +
                                "un panel web interno u otra máquina de su red.";
                BindLabel.Content = "Puerto en esta PC";
                DestLabel.Content = "Destino";
                DestHostBox.ToolTip = $"Visto desde {server}: localhost es el propio servidor";
                OpenBind.Content = "Permitir que otras PCs de mi red usen el túnel";
                OpenBind.ToolTip = "Escucha en todas las interfaces de esta PC (0.0.0.0), no sólo en localhost.";
                break;
            case TunnelKind.Remote:
                KindHelp.Text = $"Abre un puerto en {server} que lleva a algo de esta PC o de tu red " +
                                "(p. ej. mostrar en el servidor un servicio que corre en tu máquina).";
                BindLabel.Content = "Puerto en el servidor";
                DestLabel.Content = "Destino";
                DestHostBox.ToolTip = "Visto desde esta PC: localhost es esta PC";
                OpenBind.Content = "Que otras máquinas lleguen a ese puerto del servidor";
                OpenBind.ToolTip = "Escucha en todas las interfaces del servidor. Requiere GatewayPorts en su sshd_config.";
                break;
            default:
                KindHelp.Text = $"Abre un proxy SOCKS en esta PC: lo que lo use (navegador, cliente de base de datos) " +
                                $"sale a la red a través de {server}.";
                BindLabel.Content = "Puerto en esta PC";
                OpenBind.Content = "Permitir que otras PCs de mi red usen el proxy";
                OpenBind.ToolTip = "Escucha en todas las interfaces de esta PC (0.0.0.0), no sólo en localhost.";
                break;
        }

        int.TryParse(BindPortBox.Text.Trim(), out var bp);
        int.TryParse(DestPortBox.Text.Trim(), out var dp);
        var bindText = bp > 0 ? bp.ToString() : "…";
        var dest = $"{(DestHostBox.Text.Trim() is { Length: > 0 } h ? h : "…")}:{(dp > 0 ? dp.ToString() : "…")}";
        var open = OpenBind.IsChecked == true;
        SummaryText.Text = kind switch
        {
            TunnelKind.Local => $"Conectate a localhost:{bindText}{(open ? " (o a la IP de esta PC)" : "")} y llegás a {dest} visto desde {server}.",
            TunnelKind.Remote => $"En {server}, conectarse a localhost:{bindText} lleva a {dest} visto desde esta PC.",
            _ => $"Configurá el programa con proxy SOCKS5 en localhost:{bindText}{(open ? " (o la IP de esta PC)" : "")}; sale por {server}.",
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var kind = Kind;
        if (!int.TryParse(BindPortBox.Text.Trim(), out var bp) || bp is < 1 or > 65535)
        {
            Warn("El puerto de escucha tiene que ser un número entre 1 y 65535.", BindPortBox);
            return;
        }
        int dp = 0;
        var destHost = DestHostBox.Text.Trim();
        if (kind != TunnelKind.Dynamic)
        {
            if (destHost.Length == 0) { Warn("Falta el host de destino.", DestHostBox); return; }
            if (!int.TryParse(DestPortBox.Text.Trim(), out dp) || dp is < 1 or > 65535)
            {
                Warn("El puerto de destino tiene que ser un número entre 1 y 65535.", DestPortBox);
                return;
            }
        }
        if (SessionCombo.Visibility == Visibility.Visible && SessionCombo.SelectedItem == null)
        {
            Warn("Elegí la sesión por la que pasa el túnel.", SessionCombo);
            return;
        }

        var r = _source.Clone();
        r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? null : NameBox.Text.Trim();
        r.Kind = kind;
        r.BindPort = bp;
        r.BindHost = OpenBind.IsChecked == true ? "0.0.0.0" : kind == TunnelKind.Remote ? "localhost" : "127.0.0.1";
        r.DestHost = kind == TunnelKind.Dynamic ? "" : destHost;
        r.DestPort = dp;
        r.Start = Enum.Parse<TunnelStart>((string)((ComboBoxItem)StartCombo.SelectedItem).Tag);
        _result = r;
        DialogResult = true;
    }

    private void Warn(string text, Control focus)
    {
        MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        focus.Focus();
    }
}
