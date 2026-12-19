using System.Windows;

namespace Melon.Dialogs;

public partial class InputDialog : Window
{
    private InputDialog() => InitializeComponent();

    public static string? Ask(Window owner, string title, string prompt, string initial = "")
    {
        var d = new InputDialog { Title = title, Owner = owner };
        d.PromptText.Text = prompt;
        d.Input.Text = initial;
        d.Loaded += (_, _) => { d.Input.Focus(); d.Input.SelectAll(); };
        return d.ShowDialog() == true && !string.IsNullOrWhiteSpace(d.Input.Text) ? d.Input.Text.Trim() : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
