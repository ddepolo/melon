using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Melon.Models;

/// <summary>Una conexión realizada (guardada o rápida). Nunca guarda contraseñas.</summary>
public sealed class HistoryEntry : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Id de la sesión guardada, si la conexión salió del árbol (o se guardó después).</summary>
    public string? SessionId { get; set; }
    public string? Name { get; set; }
    public NodeKind Kind { get; set; } = NodeKind.Ssh;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    public SshAuth Auth { get; set; } = SshAuth.Password;
    public string? KeyFile { get; set; }
    public DateTime LastUsed { get; set; } = DateTime.Now;
    public int Count { get; set; } = 1;

    [JsonIgnore]
    public string Endpoint
    {
        get
        {
            var host = Port == SessionNode.DefaultPortOf(Kind) ? Host : $"{Host}:{Port}";
            return string.IsNullOrEmpty(Username) ? host : $"{Username}@{host}";
        }
    }

    [JsonIgnore] public bool IsSaved => SessionId != null;
    [JsonIgnore] public string Title => string.IsNullOrEmpty(Name) ? Endpoint : Name;
    [JsonIgnore] public string Subtitle => (string.IsNullOrEmpty(Name) || Name == Endpoint ? "" : Endpoint + "  ·  ") + Ago(LastUsed);

    /// <summary>Clave para no repetir la misma conexión en el historial.</summary>
    [JsonIgnore]
    public string Key => SessionId ?? $"{(Kind == NodeKind.Rdp ? "rdp|" : Kind == NodeKind.Vnc ? "vnc|" : "")}{Host.ToLowerInvariant()}|{Port}|{Username}|{Auth}|{KeyFile}";

    public SessionNode ToSession() => new()
    {
        Kind = Kind,
        Name = Title,
        Rdp = Kind == NodeKind.Rdp ? new RdpOptions() : null,
        Vnc = Kind == NodeKind.Vnc ? new VncOptions() : null,
        Host = Host,
        Port = Port,
        Username = Username,
        Auth = Auth,
        KeyFile = KeyFile,
    };

    public static HistoryEntry From(SessionNode node, string effectiveUser, bool saved) => new()
    {
        SessionId = saved ? node.Id : null,
        Name = saved ? node.Name : null,
        Kind = node.Kind,
        Host = node.Host,
        Port = node.Port,
        Username = effectiveUser,
        Auth = node.Auth,
        KeyFile = node.KeyFile,
    };

    private static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "recién";
        if (d.TotalMinutes < 60) return $"hace {(int)d.TotalMinutes} min";
        if (d.TotalHours < 24 && t.Date == DateTime.Today) return $"hoy {t:HH:mm}";
        if (t.Date == DateTime.Today.AddDays(-1)) return $"ayer {t:HH:mm}";
        return t.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
    }

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public event PropertyChangedEventHandler? PropertyChanged;
}
