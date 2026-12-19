using System.IO;
using System.Windows;
using System.Windows.Controls;
using Melon.Models;
using Microsoft.Win32;

namespace Melon.Dialogs;

/// <summary>
/// La sesión usa una clave que no está en esta PC (lo normal en una sesión sincronizada: cada PC tiene
/// su propia clave y la clave nunca viaja). Ofrece entrar con contraseña o elegir otra clave.
/// La forma de entrar (contraseña o clave) queda guardada sólo en esta PC.
/// </summary>
public static class MissingKeyDialog
{
    public enum Choice { Cancel, Password, OtherKey }

    /// <summary>Resuelve la falta de clave cambiando la sesión en esta PC. false = cancelado.</summary>
    public static bool Resolve(Window? owner, SessionNode node)
    {
        var choice = Ask(owner, node, out var keyPath);
        switch (choice)
        {
            case Choice.Password:
                node.Auth = SshAuth.Password;
                node.KeyFile = null;
                node.ProtectedPassphrase = null;
                return true;
            case Choice.OtherKey:
                node.KeyFile = keyPath;
                node.ProtectedPassphrase = null;
                return true;
            default:
                return false;
        }
    }

    private static Choice Ask(Window? owner, SessionNode node, out string? keyPath)
    {
        keyPath = null;
        var result = Choice.Cancel;
        string? picked = null;
        var w = new Window { Title = "Falta la clave en esta PC" };
        if (Application.Current.TryFindResource("DialogWindow") is Style style) w.Style = style;
        if (owner is { IsLoaded: true }) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var panel = new StackPanel { Margin = new Thickness(18), Width = 420 };
        var file = string.IsNullOrEmpty(node.KeyFile) ? "(ninguna)" : node.KeyFile;
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"«{node.Name}» entra con una clave que no está en esta PC:\n{file}",
        });
        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
            FontSize = 12,
            Text = "Las claves no viajan con la sincronización: cada PC usa la suya. Podés entrar con la contraseña "
                 + "y después usar «Configurar acceso con clave…» para crear e instalar la clave de esta PC. "
                 + "Lo que elijas acá cambia la sesión sólo en esta PC.",
        };
        if (Application.Current.TryFindResource("FgDim") is System.Windows.Media.Brush dim) hint.Foreground = dim;
        panel.Children.Add(hint);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var pass = new Button { Content = "Entrar con contraseña", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        if (Application.Current.TryFindResource("PrimaryButton") is Style primary) pass.Style = primary;
        pass.Click += (_, _) => { result = Choice.Password; w.DialogResult = true; };
        var other = new Button { Content = "Elegir otra clave…", Margin = new Thickness(0, 0, 8, 0) };
        other.Click += (_, _) =>
        {
            var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            var dlg = new OpenFileDialog
            {
                Title = "Clave privada de esta PC",
                Filter = "Claves privadas|id_*;*.pem;*.key;*.ppk|Todos los archivos|*.*",
                InitialDirectory = Directory.Exists(sshDir) ? sshDir : null,
            };
            if (dlg.ShowDialog(w) != true) return;
            picked = dlg.FileName;
            result = Choice.OtherKey;
            w.DialogResult = true;
        };
        var cancel = new Button { Content = "Cancelar", IsCancel = true };
        buttons.Children.Add(pass);
        buttons.Children.Add(other);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        w.Content = panel;

        if (w.ShowDialog() != true) return Choice.Cancel;
        keyPath = picked;
        return result;
    }
}
