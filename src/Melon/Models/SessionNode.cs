using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Melon.Models;

public enum NodeKind { Folder, Ssh, Rdp, Local, Telnet, Serial, Vnc }

public enum SshAuth { Password, PrivateKey }

/// <summary>
/// Nodo del árbol de sesiones: una carpeta, una sesión SSH o una de Escritorio remoto (RDP).
/// Se serializa tal cual a sessions.json.
/// </summary>
public sealed class SessionNode : INotifyPropertyChanged
{
    private string _name = "";
    private bool _isExpanded;
    private bool _isSelected;
    private bool _isVisible = true;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public NodeKind Kind { get; set; }

    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    // --- Datos de conexión (solo sesiones) ---
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    public SshAuth Auth { get; set; } = SshAuth.Password;
    /// <summary>Contraseña cifrada con DPAPI (usuario actual de Windows). Null = no guardada.</summary>
    public string? ProtectedPassword { get; set; }
    public string? KeyFile { get; set; }
    /// <summary>Passphrase de la clave privada, cifrada con DPAPI.</summary>
    public string? ProtectedPassphrase { get; set; }
    public string? Notes { get; set; }

    /// <summary>
    /// Color para distinguirla (#RRGGBB; por ejemplo rojo = producción). En una carpeta, lo heredan las
    /// sesiones de adentro que no tienen color propio. Null = sin color.
    /// </summary>
    public string? Color
    {
        get => _color;
        set
        {
            _color = string.IsNullOrWhiteSpace(value) ? null : value;
            NotifyColor(this);
            ColorsChanged?.Invoke();
        }
    }
    private string? _color;

    /// <summary>El color propio o el de la carpeta más cercana que tenga.</summary>
    [JsonIgnore] public string? EffectiveColor => _color ?? Parent?.EffectiveColor;

    [JsonIgnore] public Brush? ColorBrush => BrushOf(EffectiveColor);

    /// <summary>Cambió el color de alguna sesión o carpeta (las pestañas abiertas lo vuelven a leer).</summary>
    public static event Action? ColorsChanged;

    public static void RaiseColorsChanged() => ColorsChanged?.Invoke();

    /// <summary>Volver a leer el color de un nodo y todo lo de adentro (después de mover o sincronizar).</summary>
    public static void NotifyColor(SessionNode n)
    {
        n.OnPropertyChanged(nameof(ColorBrush));
        n.OnPropertyChanged(nameof(EffectiveColor));
        foreach (var c in n.Children) NotifyColor(c);
    }

    private static readonly Dictionary<string, Brush> s_brushes = new(StringComparer.OrdinalIgnoreCase);

    public static Brush? BrushOf(string? hex)
    {
        if (!HighlightRule.IsColor(hex)) return null;
        if (!s_brushes.TryGetValue(hex!, out var b))
        {
            b = new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(hex!));
            b.Freeze();
            s_brushes[hex!] = b;
        }
        return b;
    }

    /// <summary>Colores para elegir (nombre, valor). El significado lo decide cada uno.</summary>
    public static readonly (string Name, string Hex)[] Palette =
    [
        ("Rojo (producción)", "#E5484D"),
        ("Naranja", "#F08C2E"),
        ("Amarillo (pruebas)", "#E5C07B"),
        ("Verde (desarrollo)", "#6CC160"),
        ("Celeste", "#4EC9B0"),
        ("Azul", "#4A8FE0"),
        ("Violeta", "#B57EDC"),
        ("Gris", "#8A8A8A"),
    ];

    /// <summary>Id de otra sesión guardada por la que se salta para llegar (bastión). Null = directo.</summary>
    public string? JumpId { get; set; }

    /// <summary>Túneles de esta sesión. Null = ninguno (así no se escribe en el JSON).</summary>
    public List<TunnelSpec>? Tunnels { get; set; }

    /// <summary>Opciones de Escritorio remoto (sólo sesiones RDP).</summary>
    public RdpOptions? Rdp { get; set; }

    /// <summary>Opciones de terminal local, Telnet o puerto serie.</summary>
    public TermOptions? Term { get; set; }

    /// <summary>Opciones de VNC (sólo sesiones VNC).</summary>
    public VncOptions? Vnc { get; set; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; OnPropertyChanged(); }
    }

    public ObservableCollection<SessionNode> Children { get; set; } = new();

    // --- Estado de UI (no se guarda) ---
    [JsonIgnore] public SessionNode? Parent { get; set; }

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public bool IsVisible
    {
        get => _isVisible;
        set { _isVisible = value; OnPropertyChanged(); }
    }

    [JsonIgnore] public bool IsFolder => Kind == NodeKind.Folder;
    [JsonIgnore] public bool IsSsh => Kind == NodeKind.Ssh;
    [JsonIgnore] public bool IsRdp => Kind == NodeKind.Rdp;
    [JsonIgnore] public bool IsVnc => Kind == NodeKind.Vnc;
    /// <summary>Escritorio gráfico (RDP o VNC): pestaña sin terminal.</summary>
    [JsonIgnore] public bool IsDesktop => Kind is NodeKind.Rdp or NodeKind.Vnc;
    /// <summary>Terminal local, Telnet o puerto serie (pestaña de terminal sin SSH).</summary>
    [JsonIgnore] public bool IsTerm => Kind is NodeKind.Local or NodeKind.Telnet or NodeKind.Serial;
    /// <summary>Tiene equipo y puerto de red (SSH, RDP, Telnet).</summary>
    [JsonIgnore] public bool IsNetwork => Kind is NodeKind.Ssh or NodeKind.Rdp or NodeKind.Telnet or NodeKind.Vnc;

    /// <summary>Puerto por defecto del protocolo (no se muestra en el destino).</summary>
    [JsonIgnore] public int DefaultPort => DefaultPortOf(Kind);

    public static int DefaultPortOf(NodeKind kind) => kind switch
    {
        NodeKind.Rdp => 3389, NodeKind.Telnet => 23, NodeKind.Vnc => 5900, NodeKind.Local or NodeKind.Serial => 0, _ => 22,
    };

    [JsonIgnore]
    public string Endpoint
    {
        get
        {
            if (Kind == NodeKind.Local) return Term?.Shell == "custom" ? Term.Command ?? "" : TermOptions.ShellName(Term?.Shell ?? "powershell");
            if (Kind == NodeKind.Serial) return $"{Host} · {Term?.BaudRate ?? 9600}";
            var host = Port == DefaultPort ? Host : $"{Host}:{Port}";
            return string.IsNullOrEmpty(Username) ? host : $"{Username}@{host}";
        }
    }

    [JsonIgnore]
    public string? Tooltip
    {
        get
        {
            if (IsFolder) return null;
            var t = Kind switch
            {
                NodeKind.Rdp => "Escritorio remoto: " + Endpoint,
                NodeKind.Vnc => "VNC: " + Endpoint,
                NodeKind.Local => "Terminal local: " + Endpoint,
                NodeKind.Telnet => "Telnet: " + Endpoint,
                NodeKind.Serial => "Puerto serie: " + Endpoint,
                _ => Endpoint,
            };
            if (JumpId != null) t += $"\nSalta por: {Services.SessionStore.Main?.FindSession(JumpId)?.Name ?? "(sesión borrada)"}";
            if (Tunnels is { Count: > 0 }) t += $"\nTúneles: {string.Join(", ", Tunnels.Select(x => x.DisplayName))}";
            return string.IsNullOrWhiteSpace(Notes) ? t : $"{t}\n{Notes}";
        }
    }

    public static SessionNode NewFolder(string name) => new() { Kind = NodeKind.Folder, Name = name, IsExpanded = true };

    public static SessionNode NewSsh() => new() { Kind = NodeKind.Ssh };

    public static SessionNode NewRdp() => new() { Kind = NodeKind.Rdp, Port = 3389, Rdp = new RdpOptions() };

    public static SessionNode NewVnc() => new() { Kind = NodeKind.Vnc, Port = 5900, Vnc = new VncOptions() };

    public static SessionNode NewLocal() => new() { Kind = NodeKind.Local, Port = 0, Term = new TermOptions() };

    public static SessionNode NewTelnet() => new() { Kind = NodeKind.Telnet, Port = 23, Term = new TermOptions { EnterSends = "\r\n" } };

    public static SessionNode NewSerial() => new() { Kind = NodeKind.Serial, Host = "COM1", Port = 0, Term = new TermOptions { EnterSends = "\r" } };

    public static SessionNode New(NodeKind kind) => kind switch
    {
        NodeKind.Rdp => NewRdp(), NodeKind.Vnc => NewVnc(), NodeKind.Local => NewLocal(), NodeKind.Telnet => NewTelnet(), NodeKind.Serial => NewSerial(),
        NodeKind.Folder => NewFolder(""), _ => NewSsh(),
    };

    /// <summary>Copia de los datos de conexión (sin hijos), con Id nuevo.</summary>
    public SessionNode CloneSession() => new()
    {
        Kind = Kind,
        Name = Name,
        Host = Host,
        Port = Port,
        Username = Username,
        Auth = Auth,
        ProtectedPassword = ProtectedPassword,
        KeyFile = KeyFile,
        ProtectedPassphrase = ProtectedPassphrase,
        Notes = Notes,
        Color = Color,
        JumpId = JumpId,
        Tunnels = Tunnels?.Select(t => t.Clone()).ToList(),
        Rdp = Rdp?.Clone(),
        Term = Term?.Clone(),
        Vnc = Vnc?.Clone(),
    };

    public void CopyConnectionFrom(SessionNode other)
    {
        Name = other.Name;
        Host = other.Host;
        Port = other.Port;
        Username = other.Username;
        Auth = other.Auth;
        ProtectedPassword = other.ProtectedPassword;
        KeyFile = other.KeyFile;
        ProtectedPassphrase = other.ProtectedPassphrase;
        Notes = other.Notes;
        Color = other.Color;
        JumpId = other.JumpId;
        Tunnels = other.Tunnels?.Select(t => t.Clone()).ToList();
        Rdp = other.Rdp?.Clone();
        Term = other.Term?.Clone();
        Vnc = other.Vnc?.Clone();
        Refresh();
    }

    public bool IsAncestorOf(SessionNode node)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
            if (p == this) return true;
        return false;
    }

    public IEnumerable<SessionNode> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }

    /// <summary>Lo usa UI Automation / lectores de pantalla como nombre del ítem.</summary>
    public override string ToString() => Name;

    /// <summary>Notifica a la UI que cambiaron todos los datos.</summary>
    public void Refresh() => OnPropertyChanged(string.Empty);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
