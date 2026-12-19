using System.Text.Json;

namespace Melon.Services;

public enum HostKeyStatus { Unknown, Match, Mismatch }

/// <summary>
/// Huellas de las claves de host ya aceptadas (equivalente a ~/.ssh/known_hosts).
/// Protege contra ataques man-in-the-middle avisando si la clave de un servidor cambia.
/// </summary>
public sealed class KnownHosts
{
    public static KnownHosts Instance { get; } = new();

    private readonly object _lock = new();
    private Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);

    private KnownHosts()
    {
        try
        {
            if (File.Exists(AppPaths.KnownHostsFile))
                _map = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(AppPaths.KnownHostsFile))
                       is { } m ? new(m, StringComparer.OrdinalIgnoreCase) : _map;
        }
        catch { /* archivo dañado: se empieza de cero y se vuelve a preguntar */ }
    }

    private static string Key(string host, int port) => port == 22 ? host : $"[{host}]:{port}";

    public HostKeyStatus Check(string host, int port, string keyType, string fingerprint, out string? knownFingerprint)
    {
        lock (_lock)
        {
            knownFingerprint = null;
            if (!_map.TryGetValue(Key(host, port), out var e)) return HostKeyStatus.Unknown;
            knownFingerprint = e.Fingerprint;
            return e.KeyType == keyType && e.Fingerprint == fingerprint ? HostKeyStatus.Match : HostKeyStatus.Mismatch;
        }
    }

    public void Trust(string host, int port, string keyType, string fingerprint)
    {
        lock (_lock)
        {
            _map[Key(host, port)] = new Entry { KeyType = keyType, Fingerprint = fingerprint, Added = DateTime.UtcNow };
            SaveLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>Se aceptó una clave nueva (para sincronizar).</summary>
    public event Action? Changed;

    /// <summary>Copia de todas las entradas (clave = "host" o "[host]:puerto").</summary>
    public Dictionary<string, Entry> Snapshot()
    {
        lock (_lock) return new(_map, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Agrega o reemplaza entradas que llegaron de otra PC.</summary>
    public void Merge(IEnumerable<KeyValuePair<string, Entry>> entries)
    {
        lock (_lock)
        {
            foreach (var (k, e) in entries) _map[k] = e;
            SaveLocked();
        }
    }

    /// <summary>Quita una clave (por ejemplo, si se reinstaló el servidor). La próxima conexión pregunta de nuevo.</summary>
    public void Remove(string key)
    {
        lock (_lock)
        {
            if (_map.Remove(key)) SaveLocked();
        }
        Changed?.Invoke();
    }

    private void SaveLocked() =>
        AppPaths.WriteAllTextAtomic(AppPaths.KnownHostsFile,
            JsonSerializer.Serialize(_map, new JsonSerializerOptions { WriteIndented = true }));

    public sealed class Entry
    {
        public string KeyType { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public DateTime Added { get; set; }
    }
}
