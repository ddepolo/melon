using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Melon.Services;
using Melon.Terminal;
using Melon.Update;
using Microsoft.Win32;

namespace Melon.Dialogs;

/// <summary>Opciones de Melon. Cada cambio se guarda y se aplica al momento.</summary>
public partial class OptionsDialog : Window
{
    private static AppSettings S => AppSettings.Current;
    private readonly HistoryStore _history;
    private readonly Action _clearHistory;
    private bool _loading = true;

    private static readonly Dictionary<string, string> Themes = new()
    {
        ["melon"] = "Melon (oscuro)", ["clasico"] = "Clásico (negro)", ["solarized"] = "Solarized oscuro",
        ["monokai"] = "Monokai", ["claro"] = "Claro",
    };
    private static readonly Dictionary<string, string> Cursors = new() { ["block"] = "Bloque", ["bar"] = "Barra", ["underline"] = "Subrayado" };
    private static readonly Dictionary<int, string> KeepAlives = new() { [0] = "Nunca", [15] = "Cada 15 s", [30] = "Cada 30 s", [60] = "Cada 1 min", [120] = "Cada 2 min" };
    private static readonly Dictionary<int, string> Timeouts = new() { [10] = "10 s", [15] = "15 s", [30] = "30 s", [60] = "1 min" };
    private static readonly Dictionary<int, string> LockIdle = new() { [0] = "Nunca", [5] = "5 minutos", [15] = "15 minutos", [30] = "30 minutos", [60] = "1 hora" };

    /// <summary>Fuentes de ancho fijo conocidas; se muestran las instaladas.</summary>
    private static readonly string[] MonoFonts =
    [
        "Cascadia Mono", "Cascadia Code", "Consolas", "JetBrains Mono", "Fira Code", "Fira Mono", "Source Code Pro",
        "Hack", "DejaVu Sans Mono", "Ubuntu Mono", "Roboto Mono", "IBM Plex Mono", "Lucida Console", "Courier New",
    ];

    private OptionsDialog(HistoryStore history, Action clearHistory)
    {
        InitializeComponent();
        _history = history;
        _clearHistory = clearHistory;
        Load();
        WireEvents();
        _loading = false;
        UpdatePreview();
    }

    public static void Show(Window owner, HistoryStore history, Action clearHistory)
        => new OptionsDialog(history, clearHistory) { Owner = owner }.ShowDialog();

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Se dispara durante InitializeComponent (primer ítem seleccionado), antes de que existan los paneles.
        if (General == null || Nav.SelectedItem is not ListBoxItem { Tag: string tag }) return;
        foreach (var p in new FrameworkElement[] { General, Terminal, Files, Connection, Updates, Data })
            p.Visibility = p.Name == tag ? Visibility.Visible : Visibility.Collapsed;
    }

    // ================================================================ cargar

    private void Load()
    {
        // General
        StartWithWindows.IsChecked = Services.StartWithWindows.IsEnabled;
        StartWithWindows.IsEnabled = Updater.IsInstalled;
        StartWithWindowsHint.Text = Updater.IsInstalled
            ? "Se abre al iniciar sesión en Windows."
            : "Disponible en la versión instalada (abajo a la derecha: Melon x.y.z → Instalar en esta PC).";
        StartMinimized.IsChecked = S.StartMinimized;
        CloseToTray.IsChecked = S.CloseToTray;
        MinimizeToTray.IsChecked = S.MinimizeToTray;
        ConfirmClose.IsChecked = S.ConfirmCloseWithConnections;
        LockEnabled.IsChecked = S.LockEnabled;
        LockHello.IsChecked = S.LockUseHello;
        LockOnHide.IsChecked = S.LockOnHide;
        LockIdleBox.ItemsSource = LockIdle;
        LockIdleBox.SelectedValue = LockIdle.ContainsKey(S.LockIdleMinutes) ? S.LockIdleMinutes : 15;
        UpdateLockUi();
        _ = ShowHelloAvailabilityAsync();

        // Terminal
        var installed = Fonts.SystemFontFamilies.Select(f => f.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        FontBox.ItemsSource = MonoFonts.Where(installed.Contains).ToList();
        FontBox.Text = S.TermFont;
        SizeBox.ItemsSource = Enumerable.Range(8, 25).ToList();
        SizeBox.SelectedItem = S.TermFontSize;
        ThemeBox.ItemsSource = Themes;
        ThemeBox.SelectedValue = Themes.ContainsKey(S.TermTheme) ? S.TermTheme : "melon";
        CursorBox.ItemsSource = Cursors;
        CursorBox.SelectedValue = Cursors.ContainsKey(S.TermCursorStyle) ? S.TermCursorStyle : "block";
        CursorBlink.IsChecked = S.TermCursorBlink;
        var scroll = new List<int> { 1000, 5000, 10000, 20000, 50000, 100000 };
        if (!scroll.Contains(S.TermScrollback)) scroll.Add(S.TermScrollback);
        ScrollbackBox.ItemsSource = scroll.OrderBy(x => x).ToList();
        ScrollbackBox.SelectedItem = S.TermScrollback;
        CopyOnSelect.IsChecked = S.TermCopyOnSelect;
        RightClickPaste.IsChecked = S.TermRightClickPaste;
        HlEnabled.IsChecked = S.TermHighlight;
        ShowHighlightRules();
        LogAll.IsChecked = S.LogAllSessions;
        LogFolderBox.Text = S.ResolveLogFolder();

        // Archivos
        ShowEditor();
        ShowDownloads();
        FilesPanelOpen.IsChecked = S.FilesPanelOpen;
        ShowHidden.IsChecked = S.ShowHiddenFiles;
        FollowTerminal.IsChecked = S.FollowTerminal;

        // Conexión
        KeepAliveBox.ItemsSource = KeepAlives;
        KeepAliveBox.SelectedValue = KeepAlives.ContainsKey(S.KeepAliveSeconds) ? S.KeepAliveSeconds : 30;
        TimeoutBox.ItemsSource = Timeouts;
        TimeoutBox.SelectedValue = Timeouts.ContainsKey(S.ConnectTimeoutSeconds) ? S.ConnectTimeoutSeconds : 15;

        // Actualizaciones
        VersionText.Text = $"Melon {Updater.Current.ToString(3)}" + (Updater.IsDevBuild ? " (desarrollo)" : Updater.IsInstalled ? "" : " (sin instalar)");
        AutoUpdates.IsChecked = S.AutoCheckUpdates;

        // Datos
        DataDirBox.Text = AppPaths.DataDir;
        LoadHosts();
        HistoryText.Text = $"{_history.Entries.Count} conexión(es) en el historial";
    }

    private void ShowEditor() => EditorBox.Text = string.IsNullOrEmpty(S.EditorPath)
        ? $"Automático ({AppSettings.EditorDisplayName(S.ResolveEditor())})"
        : S.EditorPath;

    private void ShowDownloads() => DownloadBox.Text = string.IsNullOrEmpty(S.DownloadFolder)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        : S.DownloadFolder;

    private sealed record HostRow(string Key, string Host, string Type, string Fingerprint, string Added);

    private void LoadHosts()
    {
        HostsList.ItemsSource = KnownHosts.Instance.Snapshot()
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new HostRow(kv.Key, kv.Key, kv.Value.KeyType,
                kv.Value.Fingerprint.Length > 24 ? kv.Value.Fingerprint[..24] + "…" : kv.Value.Fingerprint,
                kv.Value.Added == default ? "" : kv.Value.Added.ToLocalTime().ToString("dd/MM/yyyy")))
            .ToList();
    }

    // ============================================================== guardar

    private void WireEvents()
    {
        void Check(CheckBox c, Action<bool> set) { c.Checked += (_, _) => Apply(() => set(true)); c.Unchecked += (_, _) => Apply(() => set(false)); }
        Check(StartMinimized, v => S.StartMinimized = v);
        Check(CloseToTray, v => S.CloseToTray = v);
        Check(MinimizeToTray, v => S.MinimizeToTray = v);
        Check(ConfirmClose, v => S.ConfirmCloseWithConnections = v);
        Check(LockOnHide, v => S.LockOnHide = v);
        LockIdleBox.SelectionChanged += (_, _) => { if (LockIdleBox.SelectedValue is int m) Apply(() => S.LockIdleMinutes = m); };
        Check(CursorBlink, v => S.TermCursorBlink = v);
        Check(CopyOnSelect, v => S.TermCopyOnSelect = v);
        Check(RightClickPaste, v => S.TermRightClickPaste = v);
        Check(HlEnabled, v => S.TermHighlight = v);
        Check(LogAll, v => S.LogAllSessions = v);
        Check(FilesPanelOpen, v => S.FilesPanelOpen = v);
        Check(ShowHidden, v => S.ShowHiddenFiles = v);
        Check(FollowTerminal, v => S.FollowTerminal = v);
        Check(AutoUpdates, v => S.AutoCheckUpdates = v);

        SizeBox.SelectionChanged += (_, _) => { if (SizeBox.SelectedItem is int n) Apply(() => S.TermFontSize = n); };
        ThemeBox.SelectionChanged += (_, _) => { if (ThemeBox.SelectedValue is string t) Apply(() => S.TermTheme = t); };
        CursorBox.SelectionChanged += (_, _) => { if (CursorBox.SelectedValue is string c) Apply(() => S.TermCursorStyle = c); };
        ScrollbackBox.SelectionChanged += (_, _) => { if (ScrollbackBox.SelectedItem is int n) Apply(() => S.TermScrollback = n); };
        KeepAliveBox.SelectionChanged += (_, _) => { if (KeepAliveBox.SelectedValue is int n) Apply(() => S.KeepAliveSeconds = n); };
        TimeoutBox.SelectionChanged += (_, _) => { if (TimeoutBox.SelectedValue is int n) Apply(() => S.ConnectTimeoutSeconds = n); };
        // Fuente: se aplica al elegirla de la lista o al terminar de escribirla.
        FontBox.SelectionChanged += (_, _) => { if (FontBox.SelectedItem is string f) Apply(() => S.TermFont = f); };
        FontBox.LostKeyboardFocus += (_, _) => ApplyFontText();
        FontBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) ApplyFontText(); };
    }

    private void ApplyFontText()
    {
        var f = FontBox.Text.Trim();
        if (f.Length > 0 && f != S.TermFont) Apply(() => S.TermFont = f);
    }

    private void Apply(Action change)
    {
        if (_loading) return;
        change();
        S.Save();
        AppSettings.NotifyChanged();
        UpdatePreview();
    }

    // ------------------------------------------------- vista previa de la terminal

    private static readonly Dictionary<string, (string fg, string green, string blue, string yellow, string dim)> PreviewColors = new()
    {
        ["melon"] = ("#E6E6E6", "#7CC36E", "#569CD6", "#E5C07B", "#666666"),
        ["clasico"] = ("#C0C0C0", "#13A10E", "#3B78FF", "#C19C00", "#808080"),
        ["solarized"] = ("#93A1A1", "#859900", "#268BD2", "#B58900", "#586E75"),
        ["monokai"] = ("#F8F8F2", "#A6E22E", "#66D9EF", "#E6DB74", "#75715E"),
        ["claro"] = ("#383A42", "#50A14F", "#4078F2", "#C18401", "#A0A1A7"),
    };

    // ------------------------------------------------- resaltar palabras

    private void ShowHighlightRules()
    {
        HlList.Children.Clear();
        var rules = S.TermHighlightRules;
        if (rules.Count == 0)
            HlList.Children.Add(new TextBlock { Text = "Sin reglas. Usá «Agregar…» o «Restaurar las de fábrica».", Margin = new Thickness(6), Foreground = (Brush)FindResource("FgDim") });
        for (int i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var index = i;
            var row = new Grid { Margin = new Thickness(2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var on = new CheckBox { IsChecked = rule.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0), ToolTip = "Activada" };
            System.Windows.Automation.AutomationProperties.SetName(on, "Activar " + rule.Name);
            on.Checked += (_, _) => Apply(() => rule.Enabled = true);
            on.Unchecked += (_, _) => Apply(() => rule.Enabled = false);
            row.Children.Add(on);

            var swatch = new Border
            {
                Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                Background = HighlightRuleDialog.BrushOf(rule.Color),
            };
            Grid.SetColumn(swatch, 1);
            row.Children.Add(swatch);

            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            text.Inlines.Add(new System.Windows.Documents.Run(string.IsNullOrWhiteSpace(rule.Name) ? "(sin nombre)" : rule.Name));
            text.Inlines.Add(new System.Windows.Documents.Run("   " + (rule.IsRegex ? "expresión: " : "") + rule.Pattern.Replace('\n', ' '))
                { Foreground = (Brush)FindResource("FgDim"), FontSize = 12 });
            text.ToolTip = rule.Pattern;
            Grid.SetColumn(text, 2);
            row.Children.Add(text);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
            Button Small(string content, string tip, Action click, bool enabled = true)
            {
                var b = new Button { Content = content, ToolTip = tip, Margin = new Thickness(2, 0, 0, 0), Padding = new Thickness(6, 1, 6, 1), IsEnabled = enabled };
                System.Windows.Automation.AutomationProperties.SetName(b, tip + " " + rule.Name);
                b.Click += (_, _) => click();
                return b;
            }
            buttons.Children.Add(Small("↑", "Subir", () => MoveRule(index, -1), index > 0));
            buttons.Children.Add(Small("↓", "Bajar", () => MoveRule(index, +1), index < rules.Count - 1));
            buttons.Children.Add(Small("Editar…", "Editar", () =>
            {
                if (HighlightRuleDialog.Edit(this, rule) is { } changed) Apply(() => rules[index] = changed);
                ShowHighlightRules();
            }));
            buttons.Children.Add(Small("Quitar", "Quitar", () => { Apply(() => rules.RemoveAt(index)); ShowHighlightRules(); }));
            Grid.SetColumn(buttons, 3);
            row.Children.Add(buttons);
            HlList.Children.Add(row);
        }
    }

    private void MoveRule(int index, int delta)
    {
        var rules = S.TermHighlightRules;
        var to = index + delta;
        if (to < 0 || to >= rules.Count) return;
        Apply(() => (rules[index], rules[to]) = (rules[to], rules[index]));
        ShowHighlightRules();
    }

    private void HlAdd_Click(object sender, RoutedEventArgs e)
    {
        if (HighlightRuleDialog.Edit(this, null) is not { } rule) return;
        Apply(() => S.TermHighlightRules.Add(rule));
        ShowHighlightRules();
    }

    private void HlDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "¿Reemplazar tus reglas de resaltado por las de fábrica?", "Resaltar palabras",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Apply(() => S.TermHighlightRules = Models.HighlightRule.Defaults());
        ShowHighlightRules();
    }

    private void UpdatePreview()
    {
        var theme = PreviewColors.ContainsKey(S.TermTheme) ? S.TermTheme : "melon";
        var c = PreviewColors[theme];
        Preview.Background = new SolidColorBrush(TerminalView.ThemeBackground(theme));
        var font = new FontFamily($"{S.TermFont}, Cascadia Mono, Consolas");
        Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
        TextBlock Line(params (string text, string color)[] parts)
        {
            var tb = new TextBlock { FontFamily = font, FontSize = S.TermFontSize };
            foreach (var (text, color) in parts) tb.Inlines.Add(new System.Windows.Documents.Run(text) { Foreground = B(color) });
            return tb;
        }
        PreviewLines.Children.Clear();
        PreviewLines.Children.Add(Line(("usuario@servidor", c.green), (":", c.fg), ("~/www", c.blue), ("$ ", c.fg), ("ls -la", c.fg)));
        PreviewLines.Children.Add(Line(("drwxr-xr-x  ", c.dim), ("config  ", c.blue), ("index.php  ", c.fg), ("deploy.sh", c.green)));
        PreviewLines.Children.Add(Line(("# Vista previa: ", c.dim), (Themes.GetValueOrDefault(theme, ""), c.yellow)));
        // Línea de ejemplo con el resaltado de palabras aplicado.
        var sample = HighlightRuleDialog.Preview("nginx: connection refused · warning: disco al 91% · 192.0.2.10 ok",
            S.TermHighlight ? S.TermHighlightRules : [], theme == "claro", font, S.TermFontSize, B(c.fg));
        PreviewLines.Children.Add(sample);
    }

    // ================================================================ acciones

    private void StartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { Services.StartWithWindows.Set(StartWithWindows.IsChecked == true); }
        catch (Exception ex) { MessageBox.Show(this, "No se pudo cambiar: " + ex.Message, "Opciones"); }
    }

    private void ChooseEditor_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Elegí el editor",
            Filter = "Programas|*.exe|Todos los archivos|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        if (dlg.ShowDialog(this) != true) return;
        Apply(() => S.EditorPath = dlg.FileName);
        ShowEditor();
    }

    private void AutoEditor_Click(object sender, RoutedEventArgs e)
    {
        Apply(() => S.EditorPath = null);
        ShowEditor();
    }

    private void ChooseDownloads_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Carpeta de descargas", InitialDirectory = DownloadBox.Text };
        if (dlg.ShowDialog(this) != true) return;
        Apply(() => S.DownloadFolder = dlg.FolderName);
        ShowDownloads();
    }

    private void DefaultDownloads_Click(object sender, RoutedEventArgs e)
    {
        Apply(() => S.DownloadFolder = null);
        ShowDownloads();
    }

    // ------------------------------------------------------------ bloqueo

    private bool HasLockPassword => !string.IsNullOrEmpty(S.LockPasswordHash);

    private void UpdateLockUi()
    {
        LockOptions.IsEnabled = LockEnabled.IsChecked == true;
        LockPassStatus.Text = HasLockPassword ? "Clave maestra: definida" : "Clave maestra: no";
        LockPassSet.Content = HasLockPassword ? "Cambiar…" : "Definir…";
        LockPassClear.IsEnabled = HasLockPassword;
    }

    private async Task ShowHelloAvailabilityAsync()
    {
        LockHelloHint.Text = "Comprobando…";
        var ok = await AppLock.HelloAvailableAsync();
        LockHelloHint.Text = ok
            ? "Disponible en esta PC."
            : "No está configurado en esta PC (Configuración de Windows → Cuentas → Opciones de inicio de sesión). Usá una clave maestra.";
    }

    /// <summary>Pide una clave maestra nueva dos veces. Null si se cancela.</summary>
    private string? AskNewLockPassword()
    {
        while (true)
        {
            var p1 = PasswordDialog.Ask(this, "Clave maestra", "Clave maestra nueva (mínimo 6 caracteres):", out _, allowSave: false);
            if (p1 == null) return null;
            if (p1.Length < 6) { MessageBox.Show(this, "La clave maestra tiene que tener al menos 6 caracteres.", Title); continue; }
            var p2 = PasswordDialog.Ask(this, "Clave maestra", "Repetila:", out _, allowSave: false);
            if (p2 == null) return null;
            if (p1 == p2) return p1;
            MessageBox.Show(this, "No coinciden. Probá de nuevo.", Title);
        }
    }

    private async void LockEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = LockEnabled.IsChecked == true;
        if (on)
        {
            // hace falta al menos una forma de desbloquear que funcione en esta PC
            bool hello = S.LockUseHello && await AppLock.HelloAvailableAsync();
            if (!hello && !HasLockPassword)
            {
                MessageBox.Show(this, "Windows Hello no está disponible en esta PC: definí una clave maestra para poder desbloquear Melon.", Title);
                var p = AskNewLockPassword();
                if (p == null) { _loading = true; LockEnabled.IsChecked = false; _loading = false; UpdateLockUi(); return; }
                Apply(() => S.LockPasswordHash = AppLock.HashPassword(p));
            }
        }
        Apply(() => S.LockEnabled = on);
        UpdateLockUi();
    }

    private void LockHello_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = LockHello.IsChecked == true;
        if (!on && S.LockEnabled && !HasLockPassword)
        {
            MessageBox.Show(this, "Sin Windows Hello hace falta una clave maestra para desbloquear.", Title);
            var p = AskNewLockPassword();
            if (p == null) { _loading = true; LockHello.IsChecked = true; _loading = false; return; }
            Apply(() => S.LockPasswordHash = AppLock.HashPassword(p));
        }
        Apply(() => S.LockUseHello = on);
        UpdateLockUi();
    }

    private void LockPassSet_Click(object sender, RoutedEventArgs e)
    {
        var p = AskNewLockPassword();
        if (p == null) return;
        Apply(() => S.LockPasswordHash = AppLock.HashPassword(p));
        UpdateLockUi();
    }

    private void LockPassClear_Click(object sender, RoutedEventArgs e)
    {
        if (S.LockEnabled && !S.LockUseHello)
        {
            MessageBox.Show(this, "Es la única forma de desbloquear: activá Windows Hello o desactivá el bloqueo primero.", Title);
            return;
        }
        Apply(() => S.LockPasswordHash = null);
        UpdateLockUi();
    }

    private void ChooseLogFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Carpeta de registros", InitialDirectory = Directory.Exists(LogFolderBox.Text) ? LogFolderBox.Text : null };
        if (dlg.ShowDialog(this) != true) return;
        Apply(() => S.LogFolder = dlg.FolderName);
        LogFolderBox.Text = S.ResolveLogFolder();
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = S.ResolveLogFolder();
        try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "No se pudo abrir la carpeta: " + ex.Message, Title); }
    }

    private void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        // El diálogo de versión ya sabe buscar, descargar e instalar.
        if (Owner is MainWindow main) main.ShowVersionDialog(this);
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
        => Process.Start(new ProcessStartInfo(AppPaths.DataDir) { UseShellExecute = true });

    private void RemoveHost_Click(object sender, RoutedEventArgs e)
    {
        var sel = HostsList.SelectedItems.Cast<HostRow>().ToList();
        if (sel.Count == 0) return;
        if (MessageBox.Show(this, $"¿Quitar {(sel.Count == 1 ? "la clave de " + sel[0].Host : sel.Count + " claves")}?\n\n" +
                                  "En la próxima conexión Melon te va a mostrar la clave del servidor para que la aceptes de nuevo.",
                "Claves de host", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        foreach (var h in sel) KnownHosts.Instance.Remove(h.Key);
        LoadHosts();
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_history.Entries.Count == 0) return;
        if (MessageBox.Show(this, "¿Borrar el historial de conexiones? Las sesiones guardadas no se tocan.", "Historial",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _clearHistory();
        HistoryText.Text = "0 conexiones en el historial";
    }
}
