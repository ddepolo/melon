using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Melon.Models;

namespace Melon.Services;

/// <summary>Historial de conexiones en %APPDATA%\Melon\history.json (sin contraseñas).</summary>
public sealed class HistoryStore
{
    private const int MaxEntries = 200;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static string FilePath => Path.Combine(AppPaths.DataDir, "history.json");

    public ObservableCollection<HistoryEntry> Entries { get; } = new();

    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var list = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(FilePath), Json);
            if (list == null) return;
            foreach (var e in list.OrderByDescending(e => e.LastUsed)) Entries.Add(e);
        }
        catch { /* historial dañado: se empieza vacío */ }
    }

    public void Save()
    {
        try { AppPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(Entries.ToList(), Json)); }
        catch { /* el historial no es crítico */ }
    }

    /// <summary>Registra una conexión: si ya existe la misma, la sube al principio.</summary>
    public void Record(HistoryEntry entry)
    {
        var existing = Entries.FirstOrDefault(e => e.Key == entry.Key);
        if (existing != null)
        {
            existing.LastUsed = DateTime.Now;
            existing.Count++;
            existing.Name = entry.Name ?? existing.Name;
            existing.Username = entry.Username;
            Entries.Move(Entries.IndexOf(existing), 0);
            existing.Refresh();
        }
        else
        {
            Entries.Insert(0, entry);
            while (Entries.Count > MaxEntries) Entries.RemoveAt(Entries.Count - 1);
        }
        Save();
    }

    public void Remove(HistoryEntry entry)
    {
        Entries.Remove(entry);
        Save();
    }

    public void Clear()
    {
        Entries.Clear();
        Save();
    }

    /// <summary>Una conexión rápida se guardó como sesión: vincular sus entradas.</summary>
    public void LinkToSession(SessionNode node, string effectiveUser)
    {
        var probe = HistoryEntry.From(node, effectiveUser, saved: false);
        foreach (var e in Entries.Where(e => e.SessionId == null && e.Key == probe.Key).ToList())
        {
            // Si ya había una entrada para esa sesión, se fusiona.
            var dup = Entries.FirstOrDefault(x => x.SessionId == node.Id);
            if (dup != null && dup != e) { dup.Count += e.Count; Entries.Remove(e); dup.Refresh(); continue; }
            e.SessionId = node.Id;
            e.Name = node.Name;
            e.Refresh();
        }
        Save();
    }
}
