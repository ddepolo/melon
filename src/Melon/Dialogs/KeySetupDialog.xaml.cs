using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Melon.Models;
using Melon.Ssh;
using Renci.SshNet.Common;

namespace Melon.Dialogs;

/// <summary>
/// Asistente «Configurar acceso con clave»: elige o crea la clave de esta PC, la instala en el servidor
/// con las credenciales de la sesión conectada, prueba entrar con ella y recién ahí devuelve el resultado
/// para cambiar la sesión. Si algo falla, la sesión queda como estaba.
/// </summary>
public partial class KeySetupDialog : Window
{
    /// <summary>Qué cambiar en la sesión.</summary>
    public sealed record Outcome(string KeyPath, string? Passphrase, bool SavePassphrase, bool RemovePassword);

    private readonly SshConnectParams _params;
    private readonly Func<HostKeyEventArgs, bool> _verify;
    private readonly string _newPath;
    private Outcome? _outcome;
    private bool _busy, _done;

    private static readonly Brush OkBrush = Frozen(Color.FromRgb(0x7C, 0xC3, 0x6E));
    private static readonly Brush BadBrush = Frozen(Color.FromRgb(0xF1, 0x4C, 0x4C));
    private static readonly Brush WarnBrush = Frozen(Color.FromRgb(0xE5, 0xC0, 0x7B));
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private KeySetupDialog(SessionNode node, SshConnectParams connected, Func<HostKeyEventArgs, bool> verify)
    {
        InitializeComponent();
        _params = connected;
        _verify = verify;
        Heading.Text = $"Acceso con clave para «{node.Name}»";
        _newPath = KeySetup.NewKeyPath();
        // TextBlock y no texto suelto: en el contenido de un botón, "_" marca un atajo de teclado y desaparece
        CreateNew.Content = new System.Windows.Controls.TextBlock { Text = $"Crear una clave nueva (ED25519): {_newPath}", TextWrapping = TextWrapping.Wrap };

        var keys = KeySetup.FindKeys();
        KeyCombo.ItemsSource = keys;
        KeyCombo.SelectedItem = keys.FirstOrDefault(k => string.Equals(k.Path, node.KeyFile, StringComparison.OrdinalIgnoreCase)) ?? keys.FirstOrDefault();
        if (KeySetup.KeygenPath == null)
        {
            CreateNew.IsEnabled = false;
            NoKeygen.Visibility = Visibility.Visible;
        }
        if (keys.Count == 0) ExistingRow.Visibility = Visibility.Collapsed;
        if (keys.Count > 0) UseExisting.IsChecked = true;
        else if (CreateNew.IsEnabled) CreateNew.IsChecked = true;
        UpdateUi();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
    }

    /// <param name="connected">Credenciales con las que está conectada la pestaña (sólo en memoria).</param>
    public static Outcome? Run(Window owner, SessionNode node, SshConnectParams connected, Func<HostKeyEventArgs, bool> verify)
    {
        var d = new KeySetupDialog(node, connected, verify) { Owner = owner };
        return d.ShowDialog() == true ? d._outcome : null;
    }

    private bool Creating => CreateNew.IsChecked == true;
    private LocalKey? Existing => UseExisting.IsChecked == true ? KeyCombo.SelectedItem as LocalKey : null;

    private void Key_Changed(object sender, RoutedEventArgs e) { if (IsInitialized) UpdateUi(); }
    private void Pass_Changed(object sender, RoutedEventArgs e) { if (IsInitialized) UpdateUi(); }

    private void Limit_Changed(object sender, RoutedEventArgs e)
    {
        var on = LimitIp.IsChecked == true;
        IpBox.IsEnabled = DetectIp.IsEnabled = on;
        if (on && IpBox.Text.Length == 0) DetectIp_Click(sender, e);
    }

    private void UpdateUi()
    {
        if (PassGrid == null) return;
        bool creating = Creating;
        var key = Existing;
        bool askPass = creating || key?.Encrypted == true;
        PassGrid.Visibility = askPass ? Visibility.Visible : Visibility.Collapsed;
        PassLabel.Content = creating ? "Passphrase" : "Passphrase de la clave";
        Pass2.Visibility = Pass2Label.Visibility = creating ? Visibility.Visible : Visibility.Collapsed;
        PassHint.Visibility = creating ? Visibility.Visible : Visibility.Collapsed;
        KeyHint.Text = key == null ? "" : key.Encrypted ? "Tiene passphrase: escribila abajo para usarla."
            : "No tiene passphrase. Si querés una, creá una clave nueva (o agregásela con: ssh-keygen -p -f " + key.Path + ").";
        KeyHint.Visibility = UseExisting.IsChecked == true && key != null ? Visibility.Visible : Visibility.Collapsed;
        SaveRow.Visibility = askPass && Pass1.Password.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RunButton.IsEnabled = !_busy && (creating || key != null);
    }

    private async void DetectIp_Click(object sender, RoutedEventArgs e)
    {
        DetectIp.IsEnabled = false;
        try
        {
            var ip = await KeySetup.RemoteSeenIpAsync(_params, _verify);
            if (ip != null) IpBox.Text = ip;
            else if (sender == DetectIp) MessageBox.Show(this, "No se pudo averiguar con qué IP te ve el servidor. Escribila a mano.", Title);
        }
        finally { DetectIp.IsEnabled = LimitIp.IsChecked == true; }
    }

    // ------------------------------------------------------------ pasos

    private void Step(string text, Brush? color = null, string mark = "•")
    {
        StepsBox.Visibility = Visibility.Visible;
        if (Steps.Inlines.Count > 0) Steps.Inlines.Add(new LineBreak());
        Steps.Inlines.Add(new Run(mark + " ") { Foreground = color ?? Brushes.Gray });
        Steps.Inlines.Add(new Run(text));
    }

    private void Ok(string text) => Step(text, OkBrush, "✓");
    private void Bad(string text) => Step(text, BadBrush, "✗");
    private void Warn(string text) => Step(text, WarnBrush, "!");

    private void Inputs(bool enabled)
    {
        foreach (UIElement el in new UIElement[] { UseExisting, KeyCombo, CreateNew, PassGrid, SaveRow, LimitIp, IpBox, DetectIp, RemovePassword })
            el.IsEnabled = enabled;
        if (enabled) { IpBox.IsEnabled = DetectIp.IsEnabled = LimitIp.IsChecked == true; CreateNew.IsEnabled = KeySetup.KeygenPath != null; }
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_done) { DialogResult = true; return; }

        // validar antes de tocar nada
        bool creating = Creating;
        var key = Existing;
        string? pass = Pass1.Password.Length > 0 ? Pass1.Password : null;
        if (creating && Pass1.Password != Pass2.Password) { Warn2("Las dos passphrases no coinciden."); Pass2.Focus(); return; }
        if (!creating && key == null) return;
        if (!creating && key!.Encrypted && !KeySetup.CheckPassphrase(key.Path, pass)) { Warn2("La passphrase no abre esa clave."); Pass1.Focus(); return; }
        if (!creating && !key!.Encrypted) pass = null;
        string? from = null;
        if (LimitIp.IsChecked == true)
        {
            from = IpBox.Text.Trim();
            if (from.Length == 0 || !KeySetup.IsValidFrom(from)) { Warn2("Escribí una IP válida (o varias separadas por coma)."); IpBox.Focus(); return; }
        }

        _busy = true;
        Inputs(false);
        RunButton.IsEnabled = false;
        Steps.Inlines.Clear();
        try
        {
            string path;
            if (creating)
            {
                Step("Creando la clave…");
                await KeySetup.GenerateAsync(_newPath, pass ?? "", $"{Environment.UserName}@{Environment.MachineName} (Melon)");
                path = _newPath;
                Ok($"Clave creada: {path}");
            }
            else path = key!.Path;

            var line = KeySetup.PublicKeyLine(path, pass);
            Step("Instalando la clave en el servidor…");
            var r = await KeySetup.InstallAsync(_params, _verify, line, from);
            Ok(r.AlreadyThere ? "La clave ya estaba instalada en el servidor (no se agregó de nuevo)." : "Clave agregada a ~/.ssh/authorized_keys" + (from != null ? $" (sólo desde {from})." : "."));
            if (r.Warning != null) Warn(r.Warning);

            Step("Probando entrar sólo con la clave…");
            var error = await KeySetup.TestLoginAsync(_params, _verify, path, pass);
            if (error != null)
            {
                Bad("No entró con la clave: " + error);
                Step("La sesión queda como estaba (con contraseña).");
                return;
            }
            Ok("Entra con la clave.");
            _outcome = new Outcome(path, pass, pass != null && SavePass.IsChecked == true, RemovePassword.IsChecked == true);
            _done = true;
            Step("Al tocar «Listo», la sesión pasa a usar la clave.");
            RunButton.Content = "Listo";
            CloseButton.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Bad(ex.Message);
            Step("La sesión queda como estaba.");
        }
        finally
        {
            _busy = false;
            if (!_done) Inputs(true);
            RunButton.IsEnabled = true;
            if (!_done) UpdateUi();
        }
    }

    private void Warn2(string text) => MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Information);
}
