using System.Collections.ObjectModel;
using System.Text.Json;
using Melon.Services;

namespace Melon.Sync;

public enum SyncLogKind { Up, Down, Both, Account, Error }

/// <summary>Un evento del registro: una sincronización con cambios, un error o algo de la cuenta.</summary>
public sealed class SyncLogEntry
{
    public DateTime Time { get; set; }
    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<SyncLogKind>))]
    public SyncLogKind Kind { get; set; }
    public string Summary { get; set; } = "";
    public List<string> Details { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore] public string TimeText => Time.ToLocalTime().ToString("dd/MM HH:mm:ss");

    [System.Text.Json.Serialization.JsonIgnore] public string Glyph => Kind switch
    {
        SyncLogKind.Up => "",      // flecha arriba
        SyncLogKind.Down => "",    // flecha abajo
        SyncLogKind.Both => "",    // sincronizar
        SyncLogKind.Error => "",   // advertencia
        _ => "",                   // persona
    };

    [System.Text.Json.Serialization.JsonIgnore] public string DetailsText => string.Join("\n", Details);
    [System.Text.Json.Serialization.JsonIgnore] public bool HasDetails => Details.Count > 0;
}

/// <summary>
/// Registro de sincronización de esta PC (%APPDATA%\Melon\sync-log.json). Sólo se anotan las
/// sincronizaciones que cambiaron algo, los errores y los eventos de la cuenta; se conservan los
/// últimos <see cref="MaxEntries"/> eventos de los últimos <see cref="MaxDays"/> días.
/// No guarda contraseñas ni datos de conexión: sólo nombres de sesiones y carpetas.
/// </summary>
public sealed class SyncLog
{
    public const int MaxEntries = 500;
    public const int MaxDays = 90;

    private static string FilePath => Path.Combine(AppPaths.DataDir, "sync-log.json");

    /// <summary>Más nuevos primero.</summary>
    public ObservableCollection<SyncLogEntry> Entries { get; } = new();

    private string? _lastError;

    public static SyncLog Load()
    {
        var log = new SyncLog();
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<List<SyncLogEntry>>(File.ReadAllText(FilePath)) is { } list)
                foreach (var e in list) log.Entries.Add(e);
        }
        catch { /* registro dañado: se empieza de cero */ }
        return log;
    }

    public void Add(SyncLogKind kind, string summary, IEnumerable<string>? details = null)
    {
        // El mismo error repetido cada minuto (por ejemplo, sin internet) se anota una sola vez.
        if (kind == SyncLogKind.Error)
        {
            if (summary == _lastError) return;
            _lastError = summary;
        }
        else _lastError = null;

        Entries.Insert(0, new SyncLogEntry { Time = DateTime.UtcNow, Kind = kind, Summary = summary, Details = details?.ToList() ?? new() });
        var cutoff = DateTime.UtcNow.AddDays(-MaxDays);
        while (Entries.Count > MaxEntries || Entries.Count > 0 && Entries[^1].Time < cutoff) Entries.RemoveAt(Entries.Count - 1);
        Save();
    }

    public void Clear()
    {
        Entries.Clear();
        _lastError = null;
        Save();
    }

    private void Save()
    {
        try { AppPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(Entries.ToList(), new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }
}
