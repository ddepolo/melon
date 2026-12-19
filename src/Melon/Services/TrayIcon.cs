using System.Windows.Forms;

namespace Melon.Services;

/// <summary>
/// Ícono de Melon junto al reloj (bandeja del sistema). Doble clic abre la ventana; el menú tiene
/// las últimas conexiones, conexión rápida, opciones y salir.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Func<IEnumerable<(string title, Action connect)>> _recent;

    public TrayIcon(Action open, Action quickConnect, Func<IEnumerable<(string title, Action connect)>> recent,
        Action options, Action exit, Action? tunnels = null, Action? lockNow = null)
    {
        _recent = recent;
        _icon = new NotifyIcon
        {
            Text = "Melon",
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            Visible = false,
        };
        _icon.DoubleClick += (_, _) => open();
        _icon.BalloonTipClicked += (_, _) => open();

        var menu = new ContextMenuStrip { ShowImageMargin = false };
        var openItem = new ToolStripMenuItem("Abrir Melon", null, (_, _) => open()) { Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold) };
        var recentItem = new ToolStripMenuItem("Conexiones recientes");
        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripMenuItem("Conexión rápida…", null, (_, _) => quickConnect()));
        menu.Items.Add(recentItem);
        if (tunnels != null) menu.Items.Add(new ToolStripMenuItem("Túneles…", null, (_, _) => tunnels()));
        menu.Items.Add(new ToolStripSeparator());
        var lockItem = new ToolStripMenuItem("Bloquear Melon", null, (_, _) => lockNow?.Invoke());
        if (lockNow != null) menu.Items.Add(lockItem);
        menu.Items.Add(new ToolStripMenuItem("Opciones…", null, (_, _) => options()));
        menu.Items.Add(new ToolStripMenuItem("Salir de Melon", null, (_, _) => exit()));
        menu.Opening += (_, _) =>
        {
            lockItem.Visible = AppLock.Enabled;
            recentItem.DropDownItems.Clear();
            foreach (var (title, connect) in _recent().Take(10))
                recentItem.DropDownItems.Add(new ToolStripMenuItem(title, null, (_, _) => connect()));
            if (recentItem.DropDownItems.Count == 0)
                recentItem.DropDownItems.Add(new ToolStripMenuItem("(todavía no hay)") { Enabled = false });
        };
        _icon.ContextMenuStrip = menu;
    }

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    /// <summary>El tooltip del ícono avisa si hay túneles andando.</summary>
    public void SetTunnels(int active) => _icon.Text = active > 0 ? $"Melon · {active} túnel(es) activo(s)" : "Melon";

    public void ShowBalloon(string title, string text) => _icon.ShowBalloonTip(4000, title, text, ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
