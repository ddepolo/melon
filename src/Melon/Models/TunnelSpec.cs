using System.Text.Json.Serialization;

namespace Melon.Models;

/// <summary>Local = -L, Remote = -R, Dynamic = -D (SOCKS).</summary>
public enum TunnelKind { Local, Remote, Dynamic }

/// <summary>Cuándo se levanta el túnel solo.</summary>
public enum TunnelStart { Manual, WithSession, WithApp }

/// <summary>
/// Un túnel guardado en una sesión. Se serializa tal cual a sessions.json y viaja en la sincronización.
/// </summary>
public sealed class TunnelSpec
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? Name { get; set; }
    public TunnelKind Kind { get; set; } = TunnelKind.Local;

    /// <summary>Dirección donde se escucha: en esta PC (Local/Dynamic) o en el servidor (Remote).</summary>
    public string BindHost { get; set; } = "127.0.0.1";
    public int BindPort { get; set; }

    /// <summary>Destino: visto desde el servidor (Local) o desde esta PC (Remote). Dynamic no usa.</summary>
    public string DestHost { get; set; } = "localhost";
    public int DestPort { get; set; }

    public TunnelStart Start { get; set; } = TunnelStart.Manual;

    public TunnelSpec Clone(bool newId = false) => new()
    {
        Id = newId ? Guid.NewGuid().ToString("N") : Id,
        Name = Name,
        Kind = Kind,
        BindHost = BindHost,
        BindPort = BindPort,
        DestHost = DestHost,
        DestPort = DestPort,
        Start = Start,
    };

    public bool SameAs(TunnelSpec o) =>
        Kind == o.Kind && BindHost == o.BindHost && BindPort == o.BindPort &&
        DestHost == o.DestHost && DestPort == o.DestPort;

    [JsonIgnore] public string KindText => Kind switch
    {
        TunnelKind.Local => "Local",
        TunnelKind.Remote => "Remoto",
        _ => "SOCKS",
    };

    /// <summary>"localhost:3307 → db:3306" — lo que hace el túnel, en corto.</summary>
    [JsonIgnore] public string Summary => Kind switch
    {
        TunnelKind.Local => $"{Bind} → {DestHost}:{DestPort}",
        TunnelKind.Remote => $"servidor {Bind} → {DestHost}:{DestPort}",
        _ => $"SOCKS en {Bind}",
    };

    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Summary : Name!;

    /// <summary>Segunda línea en las listas: el resumen, si no es ya el nombre.</summary>
    [JsonIgnore] public string? Detail => string.IsNullOrWhiteSpace(Name) ? null : Summary;

    private string Bind => (BindHost is "127.0.0.1" or "localhost" ? "localhost" : BindHost) + ":" + BindPort;

    [JsonIgnore] public string StartText => Start switch
    {
        TunnelStart.WithSession => "Al conectar la sesión",
        TunnelStart.WithApp => "Al abrir Melon",
        _ => "Manual",
    };
}
