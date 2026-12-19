using System.Text.Json;
using Melon.Models;

namespace Melon.Services;

/// <summary>Comandos guardados (%APPDATA%\Melon\commands.json). Se sincronizan entre PCs con la cuenta.</summary>
public sealed class CommandStore
{
    private static CommandStore? s_main;
    public static CommandStore Main => s_main ??= Load();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "commands.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public List<SavedCommand> Items { get; private set; } = new();

    /// <summary>Se guardaron cambios (la sincronización sube lo que cambió y los menús se rearman).</summary>
    public event Action? Saved;

    private static CommandStore Load()
    {
        var store = new CommandStore();
        try
        {
            if (File.Exists(FilePath))
                store.Items = JsonSerializer.Deserialize<List<SavedCommand>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { }
        return store;
    }

    /// <summary>Ordenados como en el menú: por grupo y nombre.</summary>
    public IEnumerable<SavedCommand> Sorted() => Items
        .OrderBy(c => c.Group.Length == 0 ? 1 : 0) // primero los grupos, después los sueltos
        .ThenBy(c => c.Group, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase);

    public void Save()
    {
        AppPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(Items, Json));
        Saved?.Invoke();
    }
}
