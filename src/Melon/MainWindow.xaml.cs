using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Melon.Dialogs;
using Melon.Models;
using Melon.Services;
using Melon.Terminal;

namespace Melon;

public partial class MainWindow : Window
{
    private readonly SessionStore _store = new();
    private readonly HistoryStore _history = new();
    private readonly ICollectionView _historyView;
    private string _filterQuery = "";
    private readonly ObservableCollection<SessionTab> _tabs = new();
    private readonly List<TerminalWindow> _detached = new();

    private SessionNode? _contextNode;
    private Point _dragStart;
    private SessionNode? _dragCandidate;
    private DragAdorner? _dragAdorner;
    private TreeViewItem? _dropHighlight;
    private SessionNode? _hoverFolder;
    private SessionNode? _rawDropTarget;
    private DateTime _hoverSince;

    public MainWindow()
    {
        InitializeComponent();
        // Ctrl+Shift+Espacio en cualquier terminal (también en ventanas aparte): menú de comandos guardados.
        Action<TerminalView> showCommands = view => CommandsDialog.ShowPopup(GetWindow(view) ?? this, view);
        TerminalView.CommandsRequested += showCommands;
        Closed += (_, _) => TerminalView.CommandsRequested -= showCommands;
        _store.Load();
        _history.Load();
        Tree.ItemsSource = _store.Root.Children;
        HistoryList.ItemsSource = _history.Entries;
        _historyView = CollectionViewSource.GetDefaultView(_history.Entries);
        _historyView.Filter = o => _filterQuery.Length == 0 || o is HistoryEntry h &&
            (Contains(h.Title, _filterQuery) || Contains(h.Endpoint, _filterQuery));
        _history.Entries.CollectionChanged += (_, _) => UpdateHistoryEmpty();
        TabStrip.ItemsSource = _tabs;
        _tabs.CollectionChanged += (_, _) => { RefreshEmptyPanes(); UpdateSplitButton(); };
        VersionButton.Content = $"Melon {Update.Updater.Current.ToString(3)}";
        UpdateEmptyHint();
        PreviewKeyDown += Window_PreviewKeyDown;
        Closing += Window_Closing;

        _sync = new Sync.SyncService(_store, Dispatcher);
        _sync.StatusChanged += UpdateSyncStatus;
        _sync.Applied += () =>
        {
            if (_filterQuery.Length > 0) ApplyFilter(Root, _filterQuery);
            UpdateEmptyHint();
        };
        UpdateSyncStatus();

        SessionStore.Main = _store;
        Tunnels.ActiveChanged += UpdateTunnelStatus;
        Tunnels.Attach(_store, Dispatcher, () => IsVisible ? this : null);
        UpdateTunnelStatus();

        Loaded += (_, _) =>
        {
            RunUnlocked(OpenFromCommandLine);
            _sync.Start();
            StartUpdateChecks();
            Tunnels.StartAuto(TunnelStart.WithApp);
        };
        InitLock();
    }

    // ================================================================= túneles

    private static Ssh.TunnelManager Tunnels => Ssh.TunnelManager.Instance;

    private void UpdateTunnelStatus()
    {
        var active = Tunnels.ActiveCount;
        var errors = Tunnels.Entries.Count(t => t.State == Ssh.TunnelState.Error);
        var starting = Tunnels.Entries.Count(t => t.State == Ssh.TunnelState.Starting);
        TunnelsButton.Content = active > 0 ? $"{active} túnel(es) activo(s)" : "Túneles";
        TunnelsButton.Tag = errors > 0 || starting > 0 ? "warn" : active > 0 ? "ok" : null;
        TunnelsButton.ToolTip = errors > 0 ? $"{errors} túnel(es) con error" : starting > 0 ? "Conectando túneles…" : "Túneles SSH: estado, iniciar y detener";
        _tray?.SetTunnels(active);
    }

    private void Tunnels_Click(object sender, RoutedEventArgs e) => ShowTunnels();

    private void ShowTunnels(SessionNode? select = null) => Dialogs.TunnelsWindow.ShowFor(this, Save, select);

    // ========================================================== actualizaciones

    private Update.UpdateInfo? _update;
    private DispatcherTimer? _updateTimer;
    private bool _closingForUpdate;

    private void StartUpdateChecks()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--updated", StringComparer.OrdinalIgnoreCase))
            StatusText.Text = $"Melon se actualizó a la versión {Update.Updater.Current.ToString(3)}.";
        else if (args.Contains("--update-failed", StringComparer.OrdinalIgnoreCase))
            MessageBox.Show(this, "No se pudo completar la actualización: algún programa estaba usando la carpeta de Melon. " +
                                  "Sigue la versión anterior; probá actualizar de nuevo.", "Actualización",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        if (!Update.Updater.IsInstalled || !AppSettings.Current.AutoCheckUpdates || Update.Updater.UpdatesUrl == null) return;
        // Primera búsqueda a los pocos segundos de abrir y después cada 6 horas (sin molestar si falla).
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            try { _update = await Update.Updater.CheckAsync(); } catch { return; }
            ShowUpdateState();
        };
        _updateTimer.Start();
    }

    private void ShowUpdateState()
    {
        VersionButton.Content = _update != null
            ? $"Actualizar a {_update.Version.ToString(3)}"
            : $"Melon {Update.Updater.Current.ToString(3)}";
        VersionButton.Tag = _update != null ? "update" : null;
    }

    private void Version_Click(object sender, RoutedEventArgs e) => ShowVersionDialog();

    public void ShowVersionDialog(Window? owner = null)
    {
        Dialogs.UpdateDialog.Show(owner ?? this, _update,
            () => AllTabs().Count(t => t.State == TabState.Connected),
            () => { _closingForUpdate = true; Application.Current.Shutdown(); });
    }

    // ========================================================== cuenta / sync

    private readonly Sync.SyncService _sync;

    private void UpdateSyncStatus()
    {
        AccountButton.Content = _sync.IsLoggedIn ? $"{_sync.Email} · {_sync.StatusText}" : "Cuenta: sincronizar entre PCs";
        AccountButton.Tag = _sync.State switch
        {
            Sync.SyncState.Idle or Sync.SyncState.Syncing => "ok",
            Sync.SyncState.Error or Sync.SyncState.NeedsLogin => "warn",
            _ => null,
        };
        AccountButton.ToolTip = _sync.LastError ?? "Cuenta y sincronización entre PCs";
    }

    private void Account_Click(object sender, RoutedEventArgs e) => Dialogs.AccountDialog.Show(this, _sync);

    /// <summary>Melon.exe --open "Nombre de sesión"  (útil para accesos directos).</summary>
    private void OpenFromCommandLine() => OpenFromArgs(Environment.GetCommandLineArgs().Skip(1).ToArray());

    // ================================================== bandeja e instancia única

    private TrayIcon? _tray;
    private bool _reallyExit;
    private bool _trayHintShown;

    /// <summary>Se abrió Melon otra vez (acceso directo, --open): mostrar esta ventana.</summary>
    public void ActivateFromOtherInstance(string[] args)
    {
        ShowFromTray();
        RunUnlocked(() => OpenFromArgs(args));
    }

    private void EnsureTray()
    {
        _tray ??= new TrayIcon(
            open: ShowFromTray,
            quickConnect: () => { ShowFromTray(); RunUnlocked(FocusQuickBox); },
            recent: () => _history.Entries.Select(h => (h.Title + "  ·  " + h.Endpoint, (Action)(() => { ShowFromTray(); RunUnlocked(() => ConnectFromHistory(h, false)); }))),
            options: () => { ShowFromTray(); RunUnlocked(ShowOptions); },
            exit: ExitApp,
            tunnels: () => RunUnlocked(() => ShowTunnels()),
            lockNow: () => { if (AppLock.Enabled) Lock(); });
        _tray.SetTunnels(Tunnels.ActiveCount);
        UpdateTray();
    }

    /// <summary>El ícono se ve si alguna opción de bandeja está activa o si la ventana está oculta.</summary>
    private void UpdateTray()
    {
        var s = AppSettings.Current;
        bool want = s.CloseToTray || s.MinimizeToTray || !IsVisible;
        if (want) { if (_tray == null) EnsureTray(); else _tray.Visible = true; }
        else if (_tray != null) _tray.Visible = false;
    }

    /// <summary>Ocultar en la bandeja (las conexiones siguen abiertas).</summary>
    public void HideToTray()
    {
        if (AppSettings.Current.LockOnHide) Lock();
        EnsureTray();
        _tray!.Visible = true;
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray.ShowBalloon("Melon sigue abierto", "Está acá, junto al reloj. Doble clic para abrirlo; clic derecho para salir.");
        }
    }

    public void ShowFromTray()
    {
        // Si arrancó con Windows quedó con ShowActivated = false; con la ventana maximizada, Show() falla
        // ("No se puede mostrar Window cuando ShowActivated es false y WindowState está establecido en Maximized").
        ShowActivated = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false; // traer adelante aunque otra app tenga el foco
        UpdateTray();
    }

    /// <summary>Salir de verdad (desde la bandeja).</summary>
    private void ExitApp()
    {
        _reallyExit = true;
        ShowFromTray();
        Close();
        if (IsVisible) _reallyExit = false; // canceló la confirmación
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && AppSettings.Current.MinimizeToTray) HideToTray();
    }

    private void OpenFromArgs(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals("--open", StringComparison.OrdinalIgnoreCase)) continue;
            var node = Root.Descendants().FirstOrDefault(n =>
                !n.IsFolder && n.Name.Equals(args[i + 1], StringComparison.CurrentCultureIgnoreCase));
            if (node != null) Open(node, newWindow: false);
            else MessageBox.Show(this, $"No existe la sesión \"{args[i + 1]}\".", "Melon");
        }
    }

    // =================================================================== árbol

    private SessionNode Root => _store.Root;

    private SessionNode FolderFor(SessionNode? node) =>
        node == null ? Root : node.IsFolder ? node : node.Parent ?? Root;

    private void Save()
    {
        try { _store.Save(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "No se pudieron guardar las sesiones:\n" + ex.Message, "Melon",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Editor que corresponde al tipo de sesión (SSH o Escritorio remoto).</summary>
    private SessionNode? EditSession(SessionNode node, string title, string? knownPassword = null)
        => node.IsRdp ? RdpSessionDialog.Edit(this, node, title, knownPassword)
         : node.IsVnc ? VncSessionDialog.Edit(this, node, title, knownPassword)
         : node.IsTerm ? TermSessionDialog.Edit(this, node, title)
         : SessionDialog.Edit(this, node, title, knownPassword);

    private void NewSession(SessionNode folder, NodeKind kind = NodeKind.Ssh)
    {
        var created = kind switch
        {
            NodeKind.Rdp => RdpSessionDialog.Edit(this, SessionNode.NewRdp(), "Nueva sesión de Escritorio remoto"),
            NodeKind.Vnc => VncSessionDialog.Edit(this, SessionNode.NewVnc(), "Nueva sesión VNC"),
            NodeKind.Local => TermSessionDialog.Edit(this, SessionNode.NewLocal(), "Nueva terminal local"),
            NodeKind.Telnet => TermSessionDialog.Edit(this, SessionNode.NewTelnet(), "Nueva sesión Telnet"),
            NodeKind.Serial => TermSessionDialog.Edit(this, SessionNode.NewSerial(), "Nueva sesión de puerto serie"),
            _ => SessionDialog.Edit(this, SessionNode.NewSsh(), "Nueva sesión SSH"),
        };
        if (created == null) return;
        SessionStore.InsertSorted(folder, created);
        folder.IsExpanded = true;
        created.IsSelected = true;
        Save();
    }

    private void NewFolder(SessionNode parent)
    {
        var name = InputDialog.Ask(this, "Nueva carpeta", "Nombre de la carpeta:");
        if (name == null) return;
        var folder = SessionNode.NewFolder(name);
        SessionStore.InsertSorted(parent, folder);
        parent.IsExpanded = true;
        folder.IsSelected = true;
        Save();
    }

    private void EditNode(SessionNode node)
    {
        if (node.IsFolder)
        {
            var name = InputDialog.Ask(this, "Renombrar carpeta", "Nombre de la carpeta:", node.Name);
            if (name == null) return;
            node.Name = name;
        }
        else
        {
            var edited = EditSession(node, "Editar sesión");
            if (edited == null) return;
            node.CopyConnectionFrom(edited);
        }
        SessionStore.Resort(node);
        node.IsSelected = true;
        Save();
    }

    private void DuplicateNode(SessionNode node)
    {
        var copy = node.CloneSession();
        copy.Tunnels = copy.Tunnels?.Select(t => t.Clone(newId: true)).ToList();
        copy.Name = node.Name + " (copia)";
        SessionStore.InsertSorted(FolderFor(node), copy);
        copy.IsSelected = true;
        Save();
    }

    private void DeleteNode(SessionNode node)
    {
        var parent = node.Parent ?? Root;
        string question;
        if (node.IsFolder)
        {
            int count = node.Descendants().Count(d => !d.IsFolder);
            question = count == 0
                ? $"¿Eliminar la carpeta \"{node.Name}\"?"
                : $"¿Eliminar la carpeta \"{node.Name}\" y sus {count} sesión(es)?";
        }
        else question = $"¿Eliminar la sesión \"{node.Name}\"?";

        if (MessageBox.Show(this, question, "Eliminar", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        parent.Children.Remove(node);
        Save();
    }

    private SessionNode? NodeFromSource(object source)
    {
        var item = FindAncestor<TreeViewItem>(source as DependencyObject);
        return item?.DataContext as SessionNode;
    }

    private void Tree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var node = NodeFromSource(e.OriginalSource);
        if (node is { IsFolder: false })
        {
            Open(node, newWindow: false);
            e.Handled = true;
        }
    }

    private void Tree_KeyDown(object sender, KeyEventArgs e)
    {
        if (Tree.SelectedItem is not SessionNode node) return;
        switch (e.Key)
        {
            case Key.Enter when !node.IsFolder:
                Open(node, newWindow: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                e.Handled = true;
                break;
            case Key.Delete:
                DeleteNode(node);
                e.Handled = true;
                break;
            case Key.F2:
                EditNode(node);
                e.Handled = true;
                break;
        }
    }

    private void Tree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        _contextNode = item?.DataContext as SessionNode;
        if (item != null)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void Tree_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = Tree.ContextMenu!;
        menu.Items.Clear();
        var node = _contextNode;

        if (node == null)
        {
            menu.Items.Add(Item("Nueva sesión SSH", () => NewSession(Root), ""));
            menu.Items.Add(Item("Nuevo escritorio remoto (RDP)", () => NewSession(Root, NodeKind.Rdp), ""));
            menu.Items.Add(Item("Nuevo VNC", () => NewSession(Root, NodeKind.Vnc), ""));
            AddTermKinds(menu, Root, "");
            menu.Items.Add(Item("Nueva carpeta", () => NewFolder(Root), ""));
        }
        else if (node.IsFolder)
        {
            menu.Items.Add(Item("Nueva sesión SSH aquí", () => NewSession(node), ""));
            menu.Items.Add(Item("Nuevo escritorio remoto aquí", () => NewSession(node, NodeKind.Rdp), ""));
            menu.Items.Add(Item("Nuevo VNC aquí", () => NewSession(node, NodeKind.Vnc), ""));
            AddTermKinds(menu, node, " aquí");
            menu.Items.Add(Item("Nueva subcarpeta", () => NewFolder(node), ""));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Renombrar", () => EditNode(node), "", "F2"));
            menu.Items.Add(ColorMenu(node));
            AddMoveUp(menu, node);
            menu.Items.Add(Item("Eliminar", () => DeleteNode(node), "", "Supr"));
        }
        else
        {
            menu.Items.Add(Item("Conectar", () => Open(node, false), "", "Enter"));
            menu.Items.Add(Item("Conectar en ventana nueva", () => Open(node, true), "", "Shift+Enter"));
            if (TabStrip.SelectedItem is SessionTab current)
            {
                menu.Items.Add(Item($"Abrir al lado de «{current.Title}»", () => OpenBeside(node, Orientation.Horizontal), ""));
                menu.Items.Add(Item($"Abrir debajo de «{current.Title}»", () => OpenBeside(node, Orientation.Vertical), ""));
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Editar…", () => EditNode(node), "", "F2"));
            if (node.IsSsh) menu.Items.Add(Item("Configurar acceso con clave…", () => SetupKeyFor(node), ""));
            menu.Items.Add(Item("Duplicar", () => DuplicateNode(node), ""));
            menu.Items.Add(ColorMenu(node));
            if (node.IsNetwork) menu.Items.Add(Item("Copiar usuario@host", () => Clipboard.SetText(node.Endpoint), ""));
            AddMoveUp(menu, node);
            menu.Items.Add(new Separator());
            var tunnels = Tunnels.ForSession(node).ToList();
            if (!node.IsSsh) { } // sólo las sesiones SSH tienen túneles (un escritorio remoto puede saltar por un SSH)
            else if (tunnels.Count == 0)
                menu.Items.Add(Item("Agregar túnel…", () => EditNode(node), ""));
            else
            {
                if (tunnels.Any(t => t.CanStart))
                    menu.Items.Add(Item($"Iniciar túneles ({tunnels.Count(t => t.CanStart)})",
                        () => { foreach (var t in tunnels.Where(t => t.CanStart)) _ = Tunnels.StartAsync(t); }, ""));
                if (tunnels.Any(t => t.IsRunning))
                    menu.Items.Add(Item($"Detener túneles ({tunnels.Count(t => t.IsRunning)})",
                        () => { foreach (var t in tunnels.Where(t => t.IsRunning)) Tunnels.Stop(t); }, ""));
                menu.Items.Add(Item("Ver túneles…", () => ShowTunnels(node), ""));
            }
            if (node.IsSsh) menu.Items.Add(new Separator());
            menu.Items.Add(Item("Eliminar", () => DeleteNode(node), "", "Supr"));
        }
    }

    /// <summary>Submenú "Color": para distinguir producción, pruebas… En una carpeta, vale para todo lo de adentro.</summary>
    private MenuItem ColorMenu(SessionNode node)
    {
        var sub = new MenuItem { Header = "Color" };
        if (node.ColorBrush is { } current)
            sub.Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Background = current };
        foreach (var (name, hex) in SessionNode.Palette)
        {
            var mi = Item(name, () => { node.Color = hex; Save(); });
            mi.Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Background = SessionNode.BrushOf(hex) };
            mi.IsCheckable = true;
            mi.IsChecked = string.Equals(node.Color, hex, StringComparison.OrdinalIgnoreCase);
            sub.Items.Add(mi);
        }
        sub.Items.Add(new Separator());
        var none = Item(node.Parent?.EffectiveColor != null && node.Parent != Root ? "Sin color propio (usar el de la carpeta)" : "Sin color",
            () => { node.Color = null; Save(); });
        none.IsEnabled = node.Color != null;
        sub.Items.Add(none);
        return sub;
    }

    private void AddMoveUp(ContextMenu menu, SessionNode node)
    {
        var parent = node.Parent;
        if (parent == null || parent == Root) return;
        var dest = parent.Parent ?? Root;
        var label = dest == Root ? "Subir a la raíz" : $"Subir a \"{dest.Name}\"";
        menu.Items.Add(Item(label, () => MoveNode(node, dest), ""));
    }

    /// <summary>Botón "+": elegir SSH o Escritorio remoto.</summary>
    private void NewSession_Click(object sender, RoutedEventArgs e)
    {
        var folder = FolderFor(Tree.SelectedItem as SessionNode);
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(Item("Sesión SSH", () => NewSession(folder), "", "Ctrl+N"));
        menu.Items.Add(Item("Escritorio remoto (RDP)", () => NewSession(folder, NodeKind.Rdp), ""));
        menu.Items.Add(Item("VNC", () => NewSession(folder, NodeKind.Vnc), ""));
        AddTermKinds(menu, folder, "", plain: true);
        menu.IsOpen = true;
    }
    /// <summary>Ítems para crear terminal local, Telnet y puerto serie (menús del árbol y del botón +).</summary>
    private void AddTermKinds(ContextMenu menu, SessionNode folder, string suffix, bool plain = false)
    {
        menu.Items.Add(Item(plain ? "Terminal local (PowerShell, CMD, WSL…)" : $"Nueva terminal local{suffix}", () => NewSession(folder, NodeKind.Local), "E7F8"));
        menu.Items.Add(Item(plain ? "Telnet" : $"Nueva sesión Telnet{suffix}", () => NewSession(folder, NodeKind.Telnet), "E968"));
        menu.Items.Add(Item(plain ? "Puerto serie (COM)" : $"Nuevo puerto serie{suffix}", () => NewSession(folder, NodeKind.Serial), "E88E"));
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e) => NewFolder(FolderFor(Tree.SelectedItem as SessionNode));

    // ---------- importar de MobaXterm / PuTTY / mRemoteNG

    private static string SessionKey(SessionNode n) =>
        $"{n.Username}@{n.Host}:{n.Port}".ToLowerInvariant();

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var existing = Root.Descendants().Where(n => !n.IsFolder).Select(SessionKey).ToHashSet();
        var choice = ImportDialog.Ask(this, n => existing.Contains(SessionKey(n)));
        if (choice == null) return;

        var created = new HashSet<SessionNode>();
        SessionNode NewF(SessionNode parent, string name) { var f = AddFolder(parent, name); created.Add(f); return f; }
        var target = Root;
        if (choice.Folder != null)
        {
            target = Root.Children.FirstOrDefault(c => c.IsFolder && c.Name.Equals(choice.Folder, StringComparison.CurrentCultureIgnoreCase))
                     ?? NewF(Root, choice.Folder);
        }
        int added = 0, skipped = 0;
        void Copy(SessionNode from, SessionNode to)
        {
            foreach (var c in from.Children.ToList())
            {
                if (c.IsFolder)
                {
                    var sub = to.Children.FirstOrDefault(x => x.IsFolder && x.Name.Equals(c.Name, StringComparison.CurrentCultureIgnoreCase))
                              ?? NewF(to, c.Name);
                    Copy(c, sub);
                }
                else if (choice.SkipDuplicates && existing.Contains(SessionKey(c))) skipped++; // sólo contra lo que ya había
                else
                {
                    from.Children.Remove(c);
                    SessionStore.InsertSorted(to, c);
                    added++;
                }
            }
        }
        Copy(choice.Result.Root, target);
        // carpetas creadas por la importación que quedaron vacías (por omitir duplicados)
        foreach (var f in created.OrderByDescending(n => n.Descendants().Count()).Reverse())
            if (!f.Descendants().Any(n => !n.IsFolder)) f.Parent?.Children.Remove(f);
        if (target.Parent != null || target == Root) target.IsExpanded = true;
        Save();
        if (_filterQuery.Length > 0) ApplyFilter(Root, _filterQuery);
        StatusText.Text = $"Importadas {added} sesión(es)" + (skipped > 0 ? $", {skipped} omitida(s) porque ya existían" : "") + ".";
    }

    private static SessionNode AddFolder(SessionNode parent, string name)
    {
        var f = SessionNode.NewFolder(name);
        f.IsExpanded = false;
        SessionStore.InsertSorted(parent, f);
        return f;
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
        => Process.Start(new ProcessStartInfo(AppPaths.DataDir) { UseShellExecute = true });

    // ---------- drag & drop para mover sesiones/carpetas

    private void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(Tree);
        _dragCandidate = NodeFromSource(e.OriginalSource);
    }

    private void Tree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null) return;
        var delta = e.GetPosition(Tree) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var node = _dragCandidate;
        _dragCandidate = null;

        var layer = AdornerLayer.GetAdornerLayer(Tree);
        if (layer != null)
        {
            _dragAdorner = node.IsFolder
                ? new DragAdorner(Tree, "", new SolidColorBrush(Color.FromRgb(0xE5, 0xC0, 0x7B)), node.Name)
                : new DragAdorner(Tree, "", (Brush)FindResource("Accent"), node.Name);
            layer.Add(_dragAdorner);
        }
        try
        {
            DragDrop.DoDragDrop(Tree, new DataObject(typeof(SessionNode), node), DragDropEffects.Move);
        }
        finally
        {
            if (_dragAdorner != null) layer?.Remove(_dragAdorner);
            _dragAdorner = null;
            SetDropHighlight(null, false);
        }
    }

    /// <summary>
    /// Calcula a qué carpeta iría el nodo arrastrado:
    /// - sobre el centro de una carpeta → adentro de esa carpeta;
    /// - sobre el borde superior/inferior de una carpeta, o sobre una sesión → al nivel de ese ítem;
    /// - sobre el espacio vacío → raíz.
    /// </summary>
    private SessionNode? DropTarget(DragEventArgs e, out SessionNode? dragged, out TreeViewItem? targetItem)
    {
        targetItem = null;
        dragged = e.Data.GetData(typeof(SessionNode)) as SessionNode;
        if (dragged == null) return null;

        SessionNode target = Root;
        var item = ItemAtY(e.GetPosition(Tree).Y, out var row);
        if (item?.DataContext is SessionNode over && row != null)
        {
            bool into = false;
            if (over.IsFolder)
            {
                double y = e.GetPosition(row).Y, h = Math.Max(row.ActualHeight, 1);
                into = y >= h * 0.25 && y <= h * 0.75;
            }
            if (into)
            {
                target = over;
                targetItem = item;
                // Abrir automáticamente una carpeta cerrada si se queda el mouse encima.
                if (_hoverFolder != over) { _hoverFolder = over; _hoverSince = DateTime.UtcNow; }
                else if (!over.IsExpanded && (DateTime.UtcNow - _hoverSince).TotalMilliseconds > 700) over.IsExpanded = true;
            }
            else
            {
                _hoverFolder = null;
                target = over.Parent ?? Root;
                targetItem = target == Root ? null : FindAncestor<TreeViewItem>(VisualTreeHelper.GetParent(item));
            }
        }
        else _hoverFolder = null;

        _rawDropTarget = target;
        if (target == dragged || target == dragged.Parent || dragged.IsAncestorOf(target)) return null;
        return target;
    }

    /// <summary>
    /// Ítem visible cuyo renglón está a la altura <paramref name="y"/> (coordenadas del árbol).
    /// Se busca por altura y no por el elemento bajo el mouse, porque entre renglones y a la
    /// derecha del texto no hay ningún ítem. Entre dos renglones gana el más cercano; debajo
    /// del último ítem devuelve null (= raíz).
    /// </summary>
    private TreeViewItem? ItemAtY(double y, out FrameworkElement? row)
    {
        TreeViewItem? best = null;
        FrameworkElement? bestRow = null;
        double bestDist = double.MaxValue, lastBottom = double.MinValue;
        foreach (var tvi in Containers(Tree))
        {
            if (!tvi.IsVisible) continue;
            var header = tvi.Template?.FindName("PART_Header", tvi) as FrameworkElement;
            if (header == null) continue;
            var r = FindAncestor<Border>(header) as FrameworkElement ?? header;
            double top = r.TranslatePoint(new Point(0, 0), Tree).Y, bottom = top + r.ActualHeight;
            lastBottom = Math.Max(lastBottom, bottom);
            double dist = y < top ? top - y : y > bottom ? y - bottom : 0;
            if (dist < bestDist) { bestDist = dist; best = tvi; bestRow = r; }
        }
        row = bestRow;
        if (best == null || y > lastBottom + 3) { row = null; return null; }
        return best;
    }

    private static IEnumerable<TreeViewItem> Containers(ItemsControl parent)
    {
        foreach (var obj in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(obj) is not TreeViewItem tvi) continue;
            yield return tvi;
            if (tvi.IsExpanded)
                foreach (var child in Containers(tvi)) yield return child;
        }
    }

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        var target = DropTarget(e, out var dragged, out var targetItem);
        bool ok = target != null;
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;

        SetDropHighlight(targetItem, ok && target == Root);
        if (!ok) SetDropHighlight(null, false);

        string text;
        if (ok) text = target == Root ? "→ raíz" : $"→ {target!.Name}";
        else if (dragged != null && _rawDropTarget == (dragged.Parent ?? Root)) text = "(ya está en esta carpeta)";
        else text = "no se puede soltar acá";
        _dragAdorner?.Update(e.GetPosition(Tree), text, ok);
    }

    private void Tree_DragLeave(object sender, DragEventArgs e)
    {
        // DragLeave también llega al pasar de un elemento interno a otro: sólo limpiar si se salió del árbol.
        var p = e.GetPosition(Tree);
        if (p.X < 0 || p.Y < 0 || p.X >= Tree.ActualWidth || p.Y >= Tree.ActualHeight)
            SetDropHighlight(null, false);
    }

    private void Tree_Drop(object sender, DragEventArgs e)
    {
        var target = DropTarget(e, out var dragged, out _);
        SetDropHighlight(null, false);
        if (target == null || dragged == null) return;
        MoveNode(dragged, target);
    }

    private void MoveNode(SessionNode node, SessionNode folder)
    {
        (node.Parent ?? Root).Children.Remove(node);
        SessionStore.InsertSorted(folder, node);
        folder.IsExpanded = true;
        node.IsSelected = true;
        Save();
    }

    private void SetDropHighlight(TreeViewItem? item, bool root)
    {
        if (_dropHighlight != item)
        {
            if (_dropHighlight != null)
            {
                _dropHighlight.ClearValue(TreeViewItem.BackgroundProperty);
                _dropHighlight.ClearValue(TreeViewItem.BorderBrushProperty);
                _dropHighlight.ClearValue(TreeViewItem.BorderThicknessProperty);
            }
            _dropHighlight = item;
            if (item != null)
            {
                item.Background = DropBrush;
                item.BorderBrush = (Brush)FindResource("Accent");
                item.BorderThickness = new Thickness(1);
            }
        }
        Tree.Background = root ? RootDropBrush : Brushes.Transparent;
    }

    private static readonly Brush DropBrush = FrozenBrush(Color.FromArgb(0x60, 0x7C, 0xC3, 0x6E));
    private static readonly Brush RootDropBrush = FrozenBrush(Color.FromArgb(0x22, 0x7C, 0xC3, 0x6E));

    private static Brush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    // ---------- filtro

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = FilterBox.Text.Trim();
        FilterHint.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter(Root, q);
        _filterQuery = q;
        _historyView.Refresh();
    }

    private static bool ApplyFilter(SessionNode node, string q)
    {
        bool any = false;
        foreach (var c in node.Children)
        {
            bool match;
            if (c.IsFolder)
            {
                bool childMatch = ApplyFilter(c, q);
                match = q.Length == 0 || childMatch || Contains(c.Name, q);
                if (q.Length > 0 && childMatch) c.IsExpanded = true;
                if (q.Length > 0 && !childMatch && Contains(c.Name, q))
                    foreach (var d in c.Descendants()) d.IsVisible = true; // carpeta coincide: mostrar todo
            }
            else
            {
                match = q.Length == 0 || Contains(c.Name, q) || Contains(c.Host, q) || Contains(c.Username, q);
            }
            c.IsVisible = match;
            any |= match;
        }
        return any;
    }

    private static bool Contains(string? s, string q) => s?.Contains(q, StringComparison.CurrentCultureIgnoreCase) == true;

    private void FilterBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { FilterBox.Clear(); Tree.Focus(); e.Handled = true; }
        else if (e.Key is Key.Down or Key.Enter && ShowHistory.IsChecked == true)
        {
            if (_historyView.Cast<HistoryEntry>().FirstOrDefault() is not { } h) return;
            if (e.Key == Key.Enter) ConnectFromHistory(h, false);
            else { HistoryList.SelectedItem = h; HistoryList.Focus(); }
            e.Handled = true;
        }
        else if (e.Key is Key.Down or Key.Enter)
        {
            // Primer resultado visible
            var first = Root.Descendants().FirstOrDefault(n => n.IsVisible && !n.IsFolder);
            if (first == null) return;
            if (e.Key == Key.Enter) Open(first, false);
            else { first.IsSelected = true; Tree.Focus(); }
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_locked) return; // bloqueado: sin atajos (sólo se escribe la clave)
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L)
        {
            if (AppLock.Enabled) Lock();
            else StatusText.Text = "Para bloquear Melon, activalo en Opciones → General.";
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            FilterBox.Focus();
            FilterBox.SelectAll();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N)
        {
            NewSession(FolderFor(Tree.SelectedItem as SessionNode));
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.K)
        {
            QuickConnect(QuickBox.Text);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.K)
        {
            FocusQuickBox();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.OemComma)
        {
            ShowOptions();
            e.Handled = true;
        }
    }

    // ================================================================ opciones

    private void Options_Click(object sender, RoutedEventArgs e) => ShowOptions();

    private void ShowOptions()
    {
        Dialogs.OptionsDialog.Show(this, _history, ClearHistory);
        UpdateTray();
    }

    private void ClearHistory() => _history.Clear();

    // ======================================================= conexión rápida

    private void QuickConnect_Click(object sender, RoutedEventArgs e) => QuickConnect(QuickBox.Text);

    /// <summary>Una sugerencia del campo de conexión rápida.</summary>
    public sealed record QuickSuggestion(string Glyph, Brush GlyphBrush, string Title, string Subtitle, Action<bool> Open);

    private static readonly Brush SshGlyphBrush = FrozenBrush(Color.FromRgb(0x7C, 0xC3, 0x6E));
    private static readonly Brush RdpGlyphBrush = FrozenBrush(Color.FromRgb(0x61, 0xAF, 0xEF));
    private static readonly Brush VncGlyphBrush = FrozenBrush(Color.FromRgb(0xD1, 0x9A, 0x66));
    private static readonly Brush DimGlyphBrush = FrozenBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

    /// <summary>Ctrl+K: lleva el foco al campo de conexión rápida.</summary>
    private void FocusQuickBox()
    {
        QuickBox.Focus();
        QuickBox.SelectAll();
    }

    private void QuickBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        QuickHint.Visibility = QuickBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateQuickSuggestions();
    }

    private void UpdateQuickSuggestions()
    {
        var q = QuickBox.Text.Trim();
        var items = new List<QuickSuggestion>();
        if (q.Length > 0)
        {
            // 1) lo escrito tal cual, si se entiende como destino. Va primero (Enter) sólo si parece una dirección
            //    (usuario@, host.dominio, :puerto, IP o "rdp …"); si es una palabra suelta, primero las sesiones que coinciden.
            QuickSuggestion? raw = null;
            bool looksLikeAddress = false;
            if (QuickConnectDialog.TryParseTarget(q, out var kind, out var user, out var host, out var port))
            {
                var rdp = kind is NodeKind.Rdp or NodeKind.Vnc;
                looksLikeAddress = kind != NodeKind.Ssh || q.IndexOfAny(['@', '.', ':']) >= 0;
                var shown = (user.Length > 0 ? user + "@" : "") + host + (port != SessionNode.New(kind).DefaultPort ? ":" + port : "");
                raw = new QuickSuggestion(rdp ? "" : "", kind == NodeKind.Vnc ? VncGlyphBrush : rdp ? RdpGlyphBrush : SshGlyphBrush,
                    (kind switch { NodeKind.Rdp => "Escritorio remoto a ", NodeKind.Telnet => "Telnet a ", NodeKind.Vnc => "VNC a ", _ => "Conectar a " }) + shown, "Sin guardar la sesión", w => QuickConnectTo(q, w));
                if (looksLikeAddress) items.Add(raw);
            }
            // 2) sesiones guardadas y 3) historial que coincidan
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool Match(params string?[] fields) => words.All(w => fields.Any(f => f?.Contains(w, StringComparison.CurrentCultureIgnoreCase) == true));
            foreach (var s in Root.Descendants().Where(n => !n.IsFolder && Match(n.Name, n.Host, n.Username, n.Parent?.Name)).Take(8))
            {
                var node = s;
                var path = node.Parent != null && node.Parent != Root ? node.Parent.Name + "  ·  " : "";
                items.Add(new QuickSuggestion(node.IsDesktop ? "" : "", node.IsVnc ? VncGlyphBrush : node.IsRdp ? RdpGlyphBrush : SshGlyphBrush,
                    node.Name, path + node.Endpoint, w => Open(node, w)));
            }
            foreach (var h in _history.Entries.Where(h => !h.IsSaved && Match(h.Host, h.Username, h.Name)).Take(5))
            {
                var entry = h;
                items.Add(new QuickSuggestion("", DimGlyphBrush, entry.Title, "Historial  ·  " + entry.Subtitle,
                    w => ConnectFromHistory(entry, w)));
            }
            if (raw != null && !looksLikeAddress) items.Add(raw);
        }
        QuickList.ItemsSource = items;
        QuickList.SelectedIndex = items.Count > 0 ? 0 : -1;
        QuickPopup.IsOpen = items.Count > 0 && QuickBox.IsKeyboardFocusWithin;
    }

    private void QuickBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var items = QuickList.ItemsSource as List<QuickSuggestion>;
        switch (e.Key)
        {
            case Key.Down when items is { Count: > 0 }:
                QuickList.SelectedIndex = Math.Min(QuickList.SelectedIndex + 1, items.Count - 1);
                QuickList.ScrollIntoView(QuickList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when items is { Count: > 0 }:
                QuickList.SelectedIndex = Math.Max(QuickList.SelectedIndex - 1, 0);
                QuickList.ScrollIntoView(QuickList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                e.Handled = true;
                var newWindow = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                if (QuickPopup.IsOpen && QuickList.SelectedItem is QuickSuggestion s) RunQuick(s, newWindow);
                else if (QuickBox.Text.Trim().Length > 0) QuickConnectTo(QuickBox.Text, newWindow);
                break;
            case Key.Escape:
                e.Handled = true;
                if (QuickPopup.IsOpen) QuickPopup.IsOpen = false;
                else { QuickBox.Clear(); (TabStrip.SelectedItem as SessionTab)?.Focus(); }
                break;
        }
    }

    private void QuickBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // el clic en una sugerencia no le saca el foco (la lista no es enfocable)
        if (!QuickList.IsMouseOver) QuickPopup.IsOpen = false;
    }

    private void QuickList_Click(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is QuickSuggestion s)
            RunQuick(s, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    private void RunQuick(QuickSuggestion s, bool newWindow)
    {
        QuickPopup.IsOpen = false;
        QuickBox.Clear();
        s.Open(newWindow);
    }

    /// <summary>Conecta a lo escrito (usuario@host, host:puerto, rdp host) sin guardar la sesión.</summary>
    private void QuickConnectTo(string text, bool newWindow)
    {
        if (!QuickConnectDialog.TryParseTarget(text, out var kind, out var user, out var host, out var port))
        {
            StatusText.Text = "Conexión rápida: escribí usuario@host, host:puerto, \"rdp host\" o \"vnc host\".";
            return;
        }
        QuickPopup.IsOpen = false;
        QuickBox.Clear();
        var session = SessionNode.New(kind);
        session.Host = host;
        session.Port = port;
        session.Username = user;
        var name = port == session.DefaultPort ? host : $"{host}:{port}";
        session.Name = user.Length == 0 ? name : $"{user}@{name}";
        Open(session, newWindow);
    }

    private void QuickConnect(string? text = null)
    {
        QuickPopup.IsOpen = false;
        var folder = FolderFor(Tree.SelectedItem as SessionNode);
        var r = QuickConnectDialog.Ask(this, folder == Root ? "raíz" : folder.Name, text);
        QuickBox.Clear();
        if (r == null) return;
        var (session, save) = r.Value;
        if (save)
        {
            SessionStore.InsertSorted(folder, session);
            folder.IsExpanded = true;
            session.IsSelected = true;
            Save();
        }
        Open(session, newWindow: false);
    }

    private bool IsInTree(SessionNode node)
    {
        for (var p = node; p != null; p = p.Parent)
            if (p == Root) return true;
        return false;
    }

    private SessionNode? FindSession(string? id)
        => id == null ? null : Root.Descendants().FirstOrDefault(n => n.Id == id && !n.IsFolder);

    /// <summary>Abre el diálogo de sesión con los datos dados y la guarda en la carpeta seleccionada.</summary>
    private SessionNode? SaveAsSession(SessionNode template, string? knownPassword)
    {
        var folder = FolderFor(Tree.SelectedItem as SessionNode);
        var saved = EditSession(template,
            folder == Root ? "Guardar como sesión" : $"Guardar como sesión en \"{folder.Name}\"", knownPassword);
        if (saved == null) return null;
        SessionStore.InsertSorted(folder, saved);
        folder.IsExpanded = true;
        saved.IsSelected = true;
        Save();
        return saved;
    }

    private void SaveTabAsSession(SessionTab tab)
    {
        var template = tab.Node.CloneSession();
        template.Username = tab.EffectiveUser ?? "";
        var saved = SaveAsSession(template, tab.SessionPassword);
        if (saved == null) return;
        tab.AdoptNode(saved);
        _history.LinkToSession(saved, template.Username);
        ShowSessions.IsChecked = true;
    }

    // ============================================================= historial

    private void RecordHistory(SessionTab tab, string user)
        => _history.Record(HistoryEntry.From(tab.Node, user, IsInTree(tab.Node)));

    private void PanelTab_Checked(object sender, RoutedEventArgs e)
    {
        if (Tree == null || HistoryList == null) return; // durante InitializeComponent
        bool history = ShowHistory.IsChecked == true;
        Tree.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        HistoryList.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        SessionButtons.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        if (history) foreach (var h in _history.Entries) h.Refresh(); // "hace N min" al día
        UpdateHistoryEmpty();
    }

    private void UpdateHistoryEmpty()
        => HistoryEmpty.Visibility = ShowHistory.IsChecked == true && _history.Entries.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;

    private void ConnectFromHistory(HistoryEntry entry, bool newWindow)
    {
        var session = FindSession(entry.SessionId) ?? entry.ToSession();
        Open(session, newWindow);
    }

    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is HistoryEntry h)
            ConnectFromHistory(h, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    private void HistoryList_KeyDown(object sender, KeyEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryEntry h) return;
        if (e.Key == Key.Enter) { ConnectFromHistory(h, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); e.Handled = true; }
        else if (e.Key == Key.Delete) { _history.Remove(h); e.Handled = true; }
    }

    private void HistoryList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = HistoryList.ContextMenu!;
        menu.Items.Clear();
        var h = FindAncestor<ListBoxItem>(Mouse.DirectlyOver as DependencyObject)?.DataContext as HistoryEntry
                ?? HistoryList.SelectedItem as HistoryEntry;
        if (h != null)
        {
            HistoryList.SelectedItem = h;
            var session = FindSession(h.SessionId);
            menu.Items.Add(Item("Conectar", () => ConnectFromHistory(h, false), "", "Enter"));
            menu.Items.Add(Item("Conectar en ventana nueva", () => ConnectFromHistory(h, true), "", "Shift+Enter"));
            menu.Items.Add(new Separator());
            if (session != null)
            {
                menu.Items.Add(Item("Mostrar en Sesiones", () =>
                {
                    for (var p = session.Parent; p != null; p = p.Parent) p.IsExpanded = true;
                    session.IsSelected = true;
                    ShowSessions.IsChecked = true;
                    Tree.Focus();
                }, ""));
            }
            else
            {
                menu.Items.Add(Item("Guardar como sesión…", () =>
                {
                    var saved = SaveAsSession(h.ToSession(), null);
                    if (saved == null) return;
                    h.SessionId = saved.Id;
                    h.Name = saved.Name;
                    h.Refresh();
                    _history.Save();
                }, ""));
            }
            menu.Items.Add(Item("Copiar usuario@host", () => Clipboard.SetText(h.Endpoint), ""));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Quitar del historial", () => _history.Remove(h), "", "Supr"));
        }
        if (_history.Entries.Count > 0)
        {
            menu.Items.Add(Item("Limpiar todo el historial…", () =>
            {
                if (MessageBox.Show(this, "¿Borrar todo el historial de conexiones?", "Historial",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    _history.Clear();
            }, ""));
        }
        if (menu.Items.Count == 0) e.Handled = true;
    }

    // ================================================================ pestañas

    private IEnumerable<SessionTab> AllTabs() => _tabs.Concat(_detached.Select(w => w.Tab));

    private string UniqueTitle(string name)
    {
        var used = AllTabs().Select(t => t.Title).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!used.Contains(name)) return name;
        for (int i = 2; ; i++)
            if (!used.Contains($"{name} ({i})")) return $"{name} ({i})";
    }

    private SessionTab Open(SessionNode node, bool newWindow)
    {
        SessionTab tab = node.IsRdp ? new Rdp.RdpTab(node, UniqueTitle(node.Name))
            : node.IsVnc ? new Vnc.VncTab(node, UniqueTitle(node.Name))
            : node.IsTerm ? new TermTab(node, UniqueTitle(node.Name))
            : new SshTab(node, UniqueTitle(node.Name));
        tab.IsSaved = () => IsInTree(tab.Node);
        tab.Connected += user =>
        {
            if (!tab.Node.IsTerm) RecordHistory(tab, user); // terminal local, Telnet y serie: sólo desde el árbol
            // túneles "al conectar la sesión": con las mismas credenciales (no se vuelven a pedir)
            if (tab is SshTab ssh && IsInTree(tab.Node)) Tunnels.StartAuto(TunnelStart.WithSession, tab.Node, ssh.ConnectParams);
        };
        tab.SessionChanged += Save;
        // la pestaña a la vista tiene un panel libre (botón «Dividir»): la sesión se abre ahí
        if (!newWindow && TabStrip.SelectedItem is SplitTab { EmptyPane: { } empty })
        {
            _ = FillEmptyAsync(empty, tab);
            return tab;
        }
        tab.PropertyChanged += Tab_PropertyChanged;
        if (newWindow) ShowInWindow(tab);
        else AddTab(tab);
        return tab;
    }

    private void AddTab(SessionTab tab)
    {
        tab.OwnerWindow = () => this;
        tab.Root.Visibility = Visibility.Collapsed;
        TerminalHost.Children.Add(tab.Root);
        _tabs.Add(tab);
        TabStrip.SelectedItem = tab;
        UpdateEmptyHint();
    }

    private void CloseTab(SessionTab tab)
    {
        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        TerminalHost.Children.Remove(tab.Root);
        tab.PropertyChanged -= Tab_PropertyChanged;
        tab.Dispose();
        if (_tabs.Count > 0) TabStrip.SelectedItem = _tabs[Math.Min(index, _tabs.Count - 1)];
        UpdateEmptyHint();
    }

    private void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = TabStrip.SelectedItem as SessionTab;
        foreach (var t in _tabs)
            t.Root.Visibility = t == selected ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus();
        UpdateFilesToggle();
        UpdateSplitButton();
        if (selected != null)
            Dispatcher.BeginInvoke(selected.Focus, DispatcherPriority.Input);
    }

    private void Tab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == TabStrip.SelectedItem) { UpdateStatus(); UpdateFilesToggle(); UpdateSplitButton(); }
    }

    // ---------- panel de archivos

    private void FilesToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (TabStrip.SelectedItem is not SessionTab { SupportsFiles: true } tab) return;
        bool want = FilesToggle.IsChecked == true;
        if (tab.FilesVisible == want) return; // cambio hecho desde código (UpdateFilesToggle)
        tab.FilesVisible = want;
        AppSettings.Current.FilesPanelOpen = tab.FilesVisible; // las pestañas nuevas abren igual
        AppSettings.Current.Save();
        UpdateFilesToggle();
    }

    private void UpdateFilesToggle()
    {
        var tab = TabStrip.SelectedItem as SessionTab;
        FilesToggle.Visibility = tab?.SupportsFiles == true ? Visibility.Visible : Visibility.Collapsed;
        FilesToggle.IsChecked = tab?.FilesVisible == true;
    }

    private void UpdateStatus()
        => StatusText.Text = (TabStrip.SelectedItem as SessionTab)?.StateText ?? "Listo";

    private void UpdateEmptyHint()
        => EmptyHint.Visibility = _tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SessionTab tab) CloseTab(tab);
    }

    private void TabItem_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && (sender as ListBoxItem)?.DataContext is SessionTab tab)
        {
            CloseTab(tab);
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Right && sender is ListBoxItem item)
        {
            item.IsSelected = true;
        }
    }

    private void TabStrip_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = TabStrip.ContextMenu!;
        menu.Items.Clear();
        if (TabStrip.SelectedItem is not SessionTab tab) { e.Handled = true; return; }
        var split = tab as SplitTab;
        // En una pestaña dividida, las acciones de conexión van al panel activo.
        var pane = split?.Leaf ?? tab;
        if (split != null)
            menu.Items.Add(new MenuItem { Header = $"Panel activo: {(pane is EmptyPaneTab ? "libre" : pane.Title)}", IsEnabled = false });

        if (pane is Rdp.RdpTab { CanFullScreen: true } rdp)
            menu.Items.Add(Item("Pantalla completa", rdp.EnterFullScreen, ""));
        if (pane is not EmptyPaneTab)
        {
            menu.Items.Add(Item("Reconectar", () => { pane.Disconnect(); _ = pane.ConnectAsync(); }, ""));
            menu.Items.Add(Item("Desconectar", pane.Disconnect, ""));
            menu.Items.Add(Item("Abrir otra vez", () => Open(pane.Node, false), ""));
            if (!IsInTree(pane.Node))
                menu.Items.Add(Item("Guardar como sesión…", () => SaveTabAsSession(pane), ""));
        }
        if (pane is SshTab ssh)
        {
            var key = Item("Configurar acceso con clave…", () => SetupKey(ssh), "");
            key.IsEnabled = ssh.State == TabState.Connected;
            menu.Items.Add(key);
        }
        if (pane is ILoggableTab logged)
        {
            var log = Item("Guardar la salida en un archivo", () => { if (logged.IsLogging) logged.StopLog(); else logged.StartLog(); });
            log.IsCheckable = true;
            log.IsChecked = logged.IsLogging;
            menu.Items.Add(log);
            if (pane is ITerminalTab hl && AppSettings.Current.TermHighlight)
            {
                var hlItem = Item("Resaltar palabras", () => hl.Highlight = !hl.Highlight);
                hlItem.IsCheckable = true;
                hlItem.IsChecked = hl.Highlight;
                menu.Items.Add(hlItem);
            }
            if (pane is ITerminalTab term)
            {
                var cmds = new MenuItem { Header = "Comandos guardados", InputGestureText = "Ctrl+Shift+Espacio" };
                foreach (var i in CommandsDialog.MenuItems(this, term.View)) cmds.Items.Add(i);
                menu.Items.Add(cmds);
            }
            if (logged.LogPath is { } path && File.Exists(path))
                menu.Items.Add(Item("Abrir el registro", () => OpenFile(path), ""));
        }

        // ---- dividir
        menu.Items.Add(new Separator());
        var others = _tabs.Where(t => t != tab).ToList();
        if (others.Count > 0)
        {
            menu.Items.Add(SplitMenu("Dividir al lado con", tab, others, Orientation.Horizontal));
            menu.Items.Add(SplitMenu("Dividir abajo con", tab, others, Orientation.Vertical));
        }
        else
            menu.Items.Add(new MenuItem { Header = "Dividir: abrí otra pestaña, o en Sesiones usá «Abrir al lado»", IsEnabled = false });
        if (split != null)
        {
            menu.Items.Add(Item(split.Orientation == Orientation.Horizontal ? "Poner uno arriba del otro" : "Poner lado a lado",
                split.ToggleOrientation, split.Orientation == Orientation.Horizontal ? "" : ""));
            menu.Items.Add(Item("Separar en pestañas", () => _ = UnsplitAsync(split), ""));
            menu.Items.Add(Item("Cerrar el panel activo", () => _ = ClosePaneAsync(split, pane), ""));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Mover a ventana nueva", () => _ = DetachAsync(tab), ""));
        menu.Items.Add(Item("Renombrar pestaña…", () =>
        {
            var name = InputDialog.Ask(this, "Renombrar pestaña", "Título:", tab.Title);
            if (name != null) tab.Title = name;
        }, ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Cerrar", () => CloseTab(tab), ""));
        menu.Items.Add(Item("Cerrar las demás", () =>
        {
            foreach (var other in _tabs.Where(t => t != tab).ToList()) CloseTab(other);
        }));
    }

    // ---------- acceso con clave

    /// <summary>Asistente de acceso con clave sobre una pestaña conectada (usa sus credenciales).</summary>
    private void SetupKey(SshTab tab)
    {
        if (tab.ConnectParams is not { } p)
        {
            MessageBox.Show(this, "Conectate primero a la sesión: el asistente usa esa conexión para instalar la clave.", "Acceso con clave");
            return;
        }
        var r = KeySetupDialog.Run(this, tab.Node, p, tab.TrustHostKey);
        if (r == null) return;
        var node = tab.Node;
        node.Auth = SshAuth.PrivateKey;
        node.KeyFile = r.KeyPath;
        node.ProtectedPassphrase = r.SavePassphrase && r.Passphrase != null ? Secret.Protect(r.Passphrase) : null;
        if (r.RemovePassword) node.ProtectedPassword = null;
        if (IsInTree(node)) Save();
        StatusText.Text = $"«{node.Name}» ahora entra con la clave {Path.GetFileName(r.KeyPath)}.";
    }

    /// <summary>Desde el árbol: usa la pestaña conectada de esa sesión, o la abre y lanza el asistente al conectar.</summary>
    private void SetupKeyFor(SessionNode node)
    {
        var open = AllTabs().SelectMany(SplitTab.LeavesOf).OfType<SshTab>()
            .FirstOrDefault(t => t.Node == node && t.State == TabState.Connected);
        if (open != null) { SetupKey(open); return; }
        var tab = (SshTab)Open(node, newWindow: false);
        void Once(string _)
        {
            tab.Connected -= Once;
            Dispatcher.BeginInvoke(() => SetupKey(tab), DispatcherPriority.Background);
        }
        tab.Connected += Once;
    }

    // ---------- pestañas divididas

    private MenuItem SplitMenu(string header, SessionTab tab, List<SessionTab> others, Orientation orientation)
    {
        var sub = new MenuItem
        {
            Header = header,
            Icon = new TextBlock
            {
                Text = orientation == Orientation.Horizontal ? "" : "",
                FontFamily = (FontFamily)Application.Current.Resources["Icons"], FontSize = 13,
            },
        };
        foreach (var o in others)
        {
            var other = o;
            sub.Items.Add(Item(other.Title, () => _ = SplitAsync(tab, other, orientation)));
        }
        return sub;
    }

    /// <summary>Junta dos pestañas de esta ventana en una dividida (en el lugar de <paramref name="first"/>).</summary>
    /// <param name="secondFirst">true = <paramref name="second"/> va a la izquierda (o arriba).</param>
    private Task<SplitTab?> SplitAsync(SessionTab first, SessionTab second, Orientation orientation, bool secondFirst = false)
        => OneAtATime(() => SplitCoreAsync(first, second, orientation, secondFirst));

    private async Task<SplitTab?> SplitCoreAsync(SessionTab first, SessionTab second, Orientation orientation, bool secondFirst)
    {
        if (first == second || !_tabs.Contains(first) || !_tabs.Contains(second)) return null;
        await first.PrepareMoveAsync();
        await second.PrepareMoveAsync();
        int index = _tabs.IndexOf(first);
        foreach (var t in new[] { first, second })
        {
            _tabs.Remove(t);
            TerminalHost.Children.Remove(t.Root);
            t.PropertyChanged -= Tab_PropertyChanged;
        }
        var split = secondFirst ? new SplitTab(second, first, orientation) : new SplitTab(first, second, orientation);
        first.CompleteMove();
        second.CompleteMove();
        split.PropertyChanged += Tab_PropertyChanged;
        InsertTab(split, Math.Min(index, _tabs.Count));
        return split;
    }

    /// <summary>Vuelve a poner los paneles como pestañas sueltas, sin cortar las conexiones.</summary>
    private Task UnsplitAsync(SplitTab split) => OneAtATime(() => UnsplitCoreAsync(split));

    private async Task UnsplitCoreAsync(SplitTab split)
    {
        if (!_tabs.Contains(split)) return;
        await split.PrepareMoveAsync();
        int index = _tabs.IndexOf(split);
        RemoveTabKeepAlive(split);
        split.Release();
        foreach (var p in new[] { split.First, split.Second })
        {
            if (p is EmptyPaneTab) { p.Dispose(); continue; } // el panel libre no pasa a ser pestaña
            p.CompleteMove();
            p.PropertyChanged += Tab_PropertyChanged;
            InsertTab(p, Math.Min(index++, _tabs.Count));
        }
        var select = split.Leaf == split.Second || SplitTab.LeavesOf(split.Second).Contains(split.Leaf) ? split.Second : split.First;
        if (select is EmptyPaneTab) select = split.Other(select);
        TabStrip.SelectedItem = select;
    }

    /// <summary>Cierra un panel (con su conexión); el resto queda como estaba (o como pestaña suelta si quedó uno solo).</summary>
    private Task ClosePaneAsync(SplitTab split, SessionTab leaf) => OneAtATime(() => ClosePaneCoreAsync(split, leaf));

    private async Task ClosePaneCoreAsync(SplitTab split, SessionTab leaf)
    {
        if (!_tabs.Contains(split) || !split.Panes.Contains(leaf)) return;
        await split.PrepareMoveAsync();
        int index = _tabs.IndexOf(split);
        RemoveTabKeepAlive(split);
        var rest = Without(split, leaf)!; // una división tiene al menos dos paneles: algo queda
        leaf.Dispose();
        if (rest is EmptyPaneTab)
        {
            // sólo quedaba el panel libre: se cierra la pestaña entera
            rest.Dispose();
            if (_tabs.Count > 0) TabStrip.SelectedItem = _tabs[Math.Min(index, _tabs.Count - 1)];
            UpdateEmptyHint();
            return;
        }
        rest.CompleteMove();
        rest.PropertyChanged += Tab_PropertyChanged;
        InsertTab(rest, Math.Min(index, _tabs.Count));
    }

    /// <summary>El árbol de paneles sin <paramref name="leaf"/>: las divisiones que cambian se rearman, las demás se conservan.</summary>
    private static SessionTab? Without(SessionTab node, SessionTab leaf)
    {
        if (node == leaf) return null;
        if (node is not SplitTab s) return node;
        var a = Without(s.First, leaf);
        var b = Without(s.Second, leaf);
        if (a == s.First && b == s.Second) return s;
        s.Release();
        if (a == null) return b;
        if (b == null) return a;
        return new SplitTab(a, b, s.Orientation);
    }

    /// <summary>Saca una pestaña de la ventana sin cerrar sus conexiones.</summary>
    private void RemoveTabKeepAlive(SessionTab tab)
    {
        _tabs.Remove(tab);
        TerminalHost.Children.Remove(tab.Root);
        tab.PropertyChanged -= Tab_PropertyChanged;
    }

    private void InsertTab(SessionTab tab, int index)
    {
        tab.OwnerWindow = () => this;
        tab.Root.Visibility = Visibility.Collapsed;
        TerminalHost.Children.Add(tab.Root);
        _tabs.Insert(index, tab);
        TabStrip.SelectedItem = tab;
        UpdateEmptyHint();
    }

    /// <summary>Abre la sesión en un panel al lado de la pestaña que está a la vista.</summary>
    private async void OpenBeside(SessionNode node, Orientation orientation)
    {
        var current = TabStrip.SelectedItem as SessionTab;
        var tab = Open(node, newWindow: false);
        if (current != null) await SplitAsync(current, tab, orientation);
    }

    private static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true }); }
    }

    // Dividir, separar, cerrar un panel y llenar el libre mueven vistas de lugar (con pasos asíncronos):
    // de a una por vez, así un doble clic o un arrastre en medio no dejan una vista en dos lugares.
    private readonly SemaphoreSlim _layoutLock = new(1, 1);

    private async Task OneAtATime(Func<Task> work)
    {
        await _layoutLock.WaitAsync();
        try { await work(); }
        finally { _layoutLock.Release(); }
    }

    private async Task<T> OneAtATime<T>(Func<Task<T>> work)
    {
        await _layoutLock.WaitAsync();
        try { return await work(); }
        finally { _layoutLock.Release(); }
    }

    /// <summary>Corre una tarea de la interfaz sin esperarla; si falla, lo dice en la barra de estado en vez de perderse.</summary>
    private async void Fire(Task task)
    {
        try { await task; }
        catch (Exception ex) { StatusText.Text = "No se pudo completar: " + ex.Message; System.Diagnostics.Debug.WriteLine(ex); }
    }

    // ---------- botón «Dividir» y panel libre

    private void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        switch (TabStrip.SelectedItem)
        {
            case SplitTab { EmptyPane: { } empty } s: Fire(ClosePaneAsync(s, empty)); break; // cancelar la división sin usar
            case SplitTab s: Fire(UnsplitAsync(s)); break;
            case SessionTab tab: Fire(SplitWithEmptyAsync(tab)); break;
        }
    }

    /// <summary>Terminal de la pestaña activa (en una dividida, la del panel activo), o null.</summary>
    private TerminalView? ActiveTerminal()
    {
        var tab = TabStrip.SelectedItem as SessionTab;
        var pane = tab is SplitTab s ? s.Leaf : tab;
        return (pane as ITerminalTab)?.View;
    }

    private void CommandsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = CommandsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var target = ActiveTerminal();
        if (target == null)
            menu.Items.Add(new MenuItem { Header = "Abrí una terminal para mandarle un comando", IsEnabled = false });
        foreach (var i in CommandsDialog.MenuItems(this, target)) menu.Items.Add(i);
        menu.IsOpen = true;
    }

    private void UpdateSplitButton()
    {
        var tab = TabStrip.SelectedItem as SessionTab;
        SplitButton.Visibility = tab == null ? Visibility.Collapsed : Visibility.Visible;
        var split = tab as SplitTab;
        SplitButton.Tag = split != null ? "on" : null;
        SplitText.Text = split == null ? "Dividir" : split.EmptyPane != null ? "Cancelar" : "Separar";
        SplitButton.ToolTip = split == null
            ? "Dividir: esta pestaña queda a la izquierda y la derecha queda libre para otra (arrastrá una pestaña o abrí una sesión)"
            : split.EmptyPane != null ? "Cerrar el panel libre" : "Separar: cada panel vuelve a su pestaña (las conexiones siguen)";
    }

    /// <summary>La pestaña de un lado y un panel libre del otro.</summary>
    private Task SplitWithEmptyAsync(SessionTab tab) => OneAtATime(() => SplitWithEmptyCoreAsync(tab));

    private async Task SplitWithEmptyCoreAsync(SessionTab tab)
    {
        if (!_tabs.Contains(tab)) return;
        await tab.PrepareMoveAsync();
        int index = _tabs.IndexOf(tab);
        RemoveTabKeepAlive(tab);
        var split = new SplitTab(tab, NewEmptyPane(), Orientation.Horizontal);
        tab.CompleteMove();
        split.PropertyChanged += Tab_PropertyChanged;
        InsertTab(split, Math.Min(index, _tabs.Count));
    }

    private EmptyPaneTab NewEmptyPane()
    {
        EmptyPaneTab? empty = null;
        empty = new EmptyPaneTab(
            candidates: () => _tabs.Where(t => FindSplitOf(empty!) is not { } s || t != s),
            choose: t => _ = FillEmptyAsync(empty!, t),
            close: () => { if (FindSplitOf(empty!) is { } s) _ = ClosePaneAsync(s, empty!); });
        return empty;
    }

    private SplitTab? FindSplitOf(SessionTab leaf) =>
        AllTabs().OfType<SplitTab>().FirstOrDefault(s => s.Panes.Contains(leaf));

    /// <summary>Pone una pestaña (abierta o recién creada) en el panel libre.</summary>
    private Task FillEmptyAsync(EmptyPaneTab empty, SessionTab tab) => OneAtATime(() => FillEmptyCoreAsync(empty, tab));

    private async Task FillEmptyCoreAsync(EmptyPaneTab empty, SessionTab tab)
    {
        if (FindSplitOf(empty) is not { } split || tab == split) return;
        bool existing = _tabs.Contains(tab);
        if (!existing && tab.Root.Parent != null) return; // ya está en otra división o ventana
        if (existing)
        {
            await tab.PrepareMoveAsync();
            RemoveTabKeepAlive(tab);
        }
        tab.PropertyChanged -= Tab_PropertyChanged; // la división avisa por ella
        split.Replace(empty, tab);
        if (existing) tab.CompleteMove();
        empty.Dispose();
        if (_tabs.Contains(split)) TabStrip.SelectedItem = split;
        UpdateSplitButton();
        _ = Dispatcher.BeginInvoke(tab.Focus, DispatcherPriority.Input);
    }

    private void RefreshEmptyPanes()
    {
        foreach (var s in AllTabs().OfType<SplitTab>().ToList()) s.EmptyPane?.Refresh();
    }

    // ---------- arrastrar pestañas para dividir

    private Point _tabDragStart;
    private SessionTab? _tabDragCandidate;
    private SessionTab? _tabDragTarget;   // la pestaña que estaba a la vista antes del clic
    private bool _tabDragging;

    private void TabStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _tabDragStart = e.GetPosition(TabStrip);
        _tabDragTarget = TabStrip.SelectedItem as SessionTab;
        _tabDragCandidate = FindAncestor<Button>(e.OriginalSource as DependencyObject) == null
            ? FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as SessionTab
            : null; // la X de cerrar no arrastra
    }

    private void TabStrip_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDragging || _tabDragCandidate == null || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(TabStrip) - _tabDragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance * 2 && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        var dragged = _tabDragCandidate;
        _tabDragCandidate = null;
        StartTabDrag(dragged);
    }

    private void StartTabDrag(SessionTab dragged)
    {
        // se suelta sobre la pestaña que estaba a la vista (el clic seleccionó la arrastrada)
        var target = _tabDragTarget != null && _tabDragTarget != dragged && _tabs.Contains(_tabDragTarget) ? _tabDragTarget : null;
        if (target != null) TabStrip.SelectedItem = target;
        bool overlay = target != null && !(target is SplitTab { EmptyPane: not null });
        _tabDragging = true;
        try
        {
            if (overlay)
            {
                target!.Root.Visibility = Visibility.Hidden; // WebView2 / RDP taparían el aviso y no dejarían soltar
                DropPreview.Visibility = Visibility.Collapsed;
                DropHint.Text = $"Soltá «{dragged.Title}» hacia un borde para dividir con «{target.Title}»:\nizquierda, derecha, arriba o abajo";
                DropOverlay.Visibility = Visibility.Visible;
                DropOverlay.Tag = (target, dragged);
            }
            DragDrop.DoDragDrop(TabStrip, new DataObject(EmptyPaneTab.DragFormat, dragged), DragDropEffects.Move);
        }
        finally
        {
            _tabDragging = false;
            DropOverlay.Visibility = Visibility.Collapsed;
            DropOverlay.Tag = null;
            if (overlay && target!.Root.Parent == TerminalHost && TabStrip.SelectedItem == target)
                target.Root.Visibility = Visibility.Visible;
        }
    }

    private enum DropSide { Left, Right, Top, Bottom }

    private DropSide SideAt(Point p)
    {
        double w = Math.Max(1, DropOverlay.ActualWidth), h = Math.Max(1, DropOverlay.ActualHeight);
        double dl = p.X / w, dr = 1 - dl, dt = p.Y / h, db = 1 - dt;
        var min = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
        return min == dl ? DropSide.Left : min == dr ? DropSide.Right : min == dt ? DropSide.Top : DropSide.Bottom;
    }

    private void DropOverlay_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DropOverlay.Tag is not (SessionTab, SessionTab dragged) || !e.Data.GetDataPresent(EmptyPaneTab.DragFormat))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        var side = SideAt(e.GetPosition(DropOverlay));
        double w = DropOverlay.ActualWidth, h = DropOverlay.ActualHeight;
        DropPreview.Margin = side switch
        {
            DropSide.Left => new Thickness(6, 6, w / 2, 6),
            DropSide.Right => new Thickness(w / 2, 6, 6, 6),
            DropSide.Top => new Thickness(6, 6, 6, h / 2),
            _ => new Thickness(6, h / 2, 6, 6),
        };
        DropText.Text = $"«{dragged.Title}» " + side switch
        {
            DropSide.Left => "a la izquierda", DropSide.Right => "a la derecha", DropSide.Top => "arriba", _ => "abajo",
        };
        DropPreview.Visibility = Visibility.Visible;
        DropHint.Visibility = Visibility.Collapsed;
    }

    private void DropOverlay_DragLeave(object sender, DragEventArgs e)
    {
        DropPreview.Visibility = Visibility.Collapsed;
        DropHint.Visibility = Visibility.Visible;
    }

    private void DropOverlay_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DropOverlay.Tag is not (SessionTab target, SessionTab dragged)) return;
        var side = SideAt(e.GetPosition(DropOverlay));
        DropOverlay.Visibility = Visibility.Collapsed;
        DropHint.Visibility = Visibility.Visible;
        target.Root.Visibility = Visibility.Visible;
        var orientation = side is DropSide.Left or DropSide.Right ? Orientation.Horizontal : Orientation.Vertical;
        // después de salir del arrastre (DoDragDrop todavía está en curso)
        Dispatcher.BeginInvoke(() => _ = SplitAsync(target, dragged, orientation, secondFirst: side is DropSide.Left or DropSide.Top));
    }

    // ---------- ventanas separadas

    private void ShowInWindow(SessionTab tab)
    {
        var w = new TerminalWindow(this, tab);
        _detached.Add(w);
        w.Show();
    }

    private async Task DetachAsync(SessionTab tab)
    {
        await tab.PrepareMoveAsync();
        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        TerminalHost.Children.Remove(tab.Root);
        tab.CompleteMove();
        if (_tabs.Count > 0) TabStrip.SelectedItem = _tabs[Math.Min(index, _tabs.Count - 1)];
        UpdateEmptyHint();
        ShowInWindow(tab);
    }

    internal async Task AttachBackAsync(TerminalWindow window)
    {
        var tab = window.Tab;
        await tab.PrepareMoveAsync();
        _detached.Remove(window);
        window.ReleaseAndClose();
        tab.CompleteMove();
        AddTab(tab);
        Activate();
    }

    internal void OnDetachedClosed(TerminalWindow window)
    {
        _detached.Remove(window);
        window.Tab.PropertyChanged -= Tab_PropertyChanged;
        window.Tab.Dispose();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        // Opción "al cerrar, quedar en la bandeja": la X oculta la ventana; se sale desde el ícono.
        if (!_closingForUpdate && !_reallyExit && AppSettings.Current.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        int open = AllTabs().SelectMany(SplitTab.LeavesOf).Count(t => t.State == TabState.Connected);
        int tunnels = Tunnels.RunningCount;
        var what = (open, tunnels) switch
        {
            ( > 0, > 0) => $"Hay {open} conexión(es) abierta(s) y {tunnels} túnel(es) activo(s).",
            ( > 0, _) => $"Hay {open} conexión(es) abierta(s).",
            _ => $"Hay {tunnels} túnel(es) activo(s): se van a cortar.",
        };
        if (!_closingForUpdate && open + tunnels > 0 && AppSettings.Current.ConfirmCloseWithConnections &&
            MessageBox.Show(this, what + " ¿Cerrar Melon igualmente?",
                "Melon", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        Tunnels.StopAll();
        _updateTimer?.Stop();
        _tray?.Dispose();
        _tray = null;
        foreach (var w in _detached.ToList()) w.Close();
        foreach (var t in _tabs.ToList()) t.Dispose();
        _tabs.Clear();
    }

    // ================================================================ helpers

    private static MenuItem Item(string header, Action action, string? glyph = null, string? gesture = null)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
        if (glyph != null)
            mi.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["Icons"], FontSize = 13 };
        mi.Click += (_, _) => action();
        return mi;
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}
