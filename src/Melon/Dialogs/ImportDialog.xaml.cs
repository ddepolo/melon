using System.Windows;
using Melon.Import;
using Melon.Models;
using Microsoft.Win32;

namespace Melon.Dialogs;

/// <summary>Importar sesiones de MobaXterm, PuTTY o mRemoteNG, con vista previa.</summary>
public partial class ImportDialog : Window
{
    private readonly Func<SessionNode, bool> _exists;
    private ImportResult? _result;
    private int _passwords;

    /// <summary>Archivo elegido por origen (MobaXterm y mRemoteNG leen un archivo; PuTTY, el registro).</summary>
    private string _mobaFile, _mremoteFile;
    /// <summary>Contraseña maestra de mRemoteNG ya ingresada para <see cref="_mremoteFile"/> (sólo en memoria).</summary>
    private string? _master;

    public sealed record Choice(ImportResult Result, string? Folder, bool SkipDuplicates);

    private Choice? _choice;

    private ImportDialog(Func<SessionNode, bool> exists)
    {
        InitializeComponent();
        _exists = exists;
        _mobaFile = MobaXtermImport.DefaultFiles().FirstOrDefault() ?? "";
        _mremoteFile = MRemoteNgImport.DefaultFiles().FirstOrDefault() ?? "";
        if (_mobaFile.Length == 0)
        {
            if (PuttyImport.Count() > 0) FromPutty.IsChecked = true;
            else if (_mremoteFile.Length > 0) FromMremote.IsChecked = true;
        }
        // mRemoteNG puede pedir la contraseña maestra: mejor con la ventana ya abierta.
        Loaded += (_, _) => Load();
    }

    /// <param name="exists">true si ya hay una sesión igual (para "omitir las que ya tengo").</param>
    public static Choice? Ask(Window owner, Func<SessionNode, bool> exists)
    {
        var d = new ImportDialog(exists) { Owner = owner };
        return d.ShowDialog() == true ? d._choice : null;
    }

    private bool IsMoba => FromMoba.IsChecked == true;
    private bool IsMremote => FromMremote.IsChecked == true;
    private bool IsPutty => FromPutty.IsChecked == true;

    private void Source_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Load();
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) UpdateSummary();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = IsMremote
            ? new OpenFileDialog { Title = "Archivo de mRemoteNG", Filter = "Conexiones de mRemoteNG|*.xml|Todos los archivos|*.*" }
            : new OpenFileDialog { Title = "Archivo de MobaXterm", Filter = "Sesiones de MobaXterm|*.mxtsessions;MobaXterm*.ini|Todos los archivos|*.*" };
        if (FileBox.Text.Length > 0) dlg.InitialDirectory = Path.GetDirectoryName(FileBox.Text);
        if (dlg.ShowDialog(this) != true) return;
        if (IsMremote) { _mremoteFile = dlg.FileName; _master = null; }
        else _mobaFile = dlg.FileName;
        Load();
    }

    private void Load()
    {
        MobaRow.Visibility = IsPutty ? Visibility.Collapsed : Visibility.Visible;
        PuttyRow.Visibility = IsPutty ? Visibility.Visible : Visibility.Collapsed;
        FileBox.Text = IsMremote ? _mremoteFile : IsMoba ? _mobaFile : "";
        FileHint.Text = IsMremote
            ? "Archivo de mRemoteNG: confCons.xml (en %AppData%\\mRemoteNG), o uno exportado desde mRemoteNG (Archivo → Exportar)."
            : "Archivo de MobaXterm: MobaXterm.ini, o un .mxtsessions exportado desde MobaXterm (Sesiones → Exportar).";
        FolderBox.Text = IsMremote ? "mRemoteNG" : IsMoba ? "MobaXterm" : "PuTTY";
        _result = null;
        _passwords = 0;
        string? empty = null;
        try
        {
            if (IsMremote)
            {
                if (_mremoteFile.Length == 0) empty = "No encontré confCons.xml en esta PC. Elegí el archivo con \"…\".";
                else empty = LoadMremote();
            }
            else if (IsMoba)
            {
                if (_mobaFile.Length == 0) empty = "No encontré MobaXterm.ini en esta PC. Elegí el archivo con \"…\" (o exportá las sesiones desde MobaXterm).";
                else _result = MobaXtermImport.Read(_mobaFile);
            }
            else _result = PuttyImport.Read();
        }
        catch (Exception ex) { empty = "No se pudo leer: " + ex.Message; }

        if (_result != null && _result.Sessions == 0)
            empty = IsPutty ? "No hay sesiones SSH guardadas en PuTTY." : "El archivo no tiene sesiones SSH ni de Escritorio remoto.";
        Preview.ItemsSource = _result?.Root.Children;
        EmptyText.Text = empty ?? "";
        EmptyText.Visibility = empty == null ? Visibility.Collapsed : Visibility.Visible;
        PasswordNote.Text = IsMremote
            ? "Las contraseñas guardadas en mRemoteNG se importan y quedan guardadas en Melon, cifradas como las que guardás vos."
            : IsMoba
                ? "Las contraseñas no se importan (MobaXterm las guarda cifradas con su propia clave): Melon te las pide al conectar y podés guardarlas."
                : "PuTTY no guarda contraseñas: Melon te las pide al conectar y podés guardarlas.";
        UpdateSummary();
    }

    /// <summary>
    /// Lee mRemoteNG; si el archivo tiene contraseña maestra propia, la pide (y la vuelve a pedir si no es).
    /// Devuelve el texto para la vista previa vacía si no se pudo leer.
    /// </summary>
    private string? LoadMremote()
    {
        while (true)
        {
            try
            {
                var r = MRemoteNgImport.Read(_mremoteFile, _master);
                _result = r.Sessions;
                _passwords = r.Passwords;
                return null;
            }
            catch (MasterPasswordException ex)
            {
                var prompt = ex.Wrong
                    ? "La contraseña maestra no es correcta. Probá de nuevo:"
                    : "Este archivo de mRemoteNG tiene contraseña maestra. Ingresala para leer las conexiones:";
                var pass = PasswordDialog.Ask(this, "Contraseña maestra de mRemoteNG", prompt, out _, allowSave: false);
                if (pass == null)
                {
                    _master = null;
                    return "Hace falta la contraseña maestra de mRemoteNG para leer este archivo. Elegilo de nuevo con \"…\" para ingresarla.";
                }
                _master = pass;
            }
        }
    }

    private void UpdateSummary()
    {
        ImportButton.IsEnabled = _result is { Sessions: > 0 };
        if (_result == null || _result.Sessions == 0) { Summary.Text = ""; return; }
        var sessions = _result.Root.Descendants().Where(n => !n.IsFolder).ToList();
        var folders = _result.Root.Descendants().Count(n => n.IsFolder);
        var dup = sessions.Count(_exists);
        int rdp = sessions.Count(n => n.IsRdp), vnc = sessions.Count(n => n.IsVnc), ssh = sessions.Count - rdp - vnc;
        var parts = new List<string>();
        if (ssh > 0) parts.Add($"{ssh} sesión(es) SSH");
        if (rdp > 0) parts.Add($"{rdp} escritorio(s) remoto(s)");
        if (vnc > 0) parts.Add($"{vnc} VNC");
        var what = parts.Count <= 1 ? string.Concat(parts) : string.Join(", ", parts[..^1]) + " y " + parts[^1];
        var text = what + (folders > 0 ? $" en {folders} carpeta(s)" : "") + ".";
        if (_passwords > 0) text += $" {_passwords} con contraseña guardada.";
        if (dup > 0) text += SkipDuplicates.IsChecked == true ? $" {dup} ya la(s) tenés: se omiten." : $" {dup} ya la(s) tenés: se van a duplicar.";
        if (_result.Skipped.Count > 0)
            text += " No se importan: " + string.Join(", ", _result.Skipped.Select(kv => $"{kv.Value} {kv.Key}")) + ".";
        Summary.Text = text;
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var folder = IntoFolder.IsChecked == true && !string.IsNullOrWhiteSpace(FolderBox.Text) ? FolderBox.Text.Trim() : null;
        _choice = new Choice(_result, folder, SkipDuplicates.IsChecked == true);
        DialogResult = true;
    }
}
