using System.Windows;

namespace Melon.Dialogs;

public partial class PasswordDialog : Window
{
    private PasswordDialog() => InitializeComponent();

    /// <summary>Pide una contraseña. Devuelve null si se cancela.</summary>
    public static string? Ask(Window? owner, string title, string prompt, out bool save, bool allowSave = true)
    {
        var d = new PasswordDialog { Title = title };
        if (!allowSave) d.SaveBox.Visibility = Visibility.Collapsed;
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.PromptText.Text = prompt;
        d.Loaded += (_, _) => d.Pwd.Focus();
        var ok = d.ShowDialog() == true;
        save = ok && d.SaveBox.IsChecked == true;
        return ok ? d.Pwd.Password : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
