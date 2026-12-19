using System.Text.Json;
using System.Text.Json.Serialization;
using Melon.Models;

namespace Melon.Services;

/// <summary>Carga y guarda el árbol de sesiones en %APPDATA%\Melon\sessions.json.</summary>
public sealed class SessionStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public SessionNode Root { get; private set; } = SessionNode.NewFolder("root");

    /// <summary>El árbol de la ventana principal (para resolver saltos y túneles por Id).</summary>
    public static SessionStore? Main { get; set; }

    public SessionNode? FindSession(string? id)
        => id == null ? null : Root.Descendants().FirstOrDefault(n => n.Id == id && !n.IsFolder);

    public void Load()
    {
        var path = AppPaths.SessionsFile;
        if (File.Exists(path))
        {
            try
            {
                var file = JsonSerializer.Deserialize<SessionsFile>(File.ReadAllText(path), Json);
                if (file?.Root != null) Root = file.Root;
            }
            catch (Exception ex)
            {
                // No pisamos el archivo dañado: lo renombramos para poder recuperarlo.
                var broken = path + $".broken-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(path, broken, overwrite: true);
                System.Windows.MessageBox.Show(
                    $"No se pudo leer sessions.json:\n{ex.Message}\n\nSe guardó una copia en:\n{broken}",
                    "Melon", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
        }
        Root.Kind = NodeKind.Folder;
        FixParents(Root);
    }

    public void Save()
    {
        var json = JsonSerializer.Serialize(new SessionsFile { Root = Root }, Json);
        AppPaths.WriteAllTextAtomic(AppPaths.SessionsFile, json);
        // Mover a otra carpeta (o sincronizar) puede cambiar el color heredado.
        SessionNode.NotifyColor(Root);
        SessionNode.RaiseColorsChanged();
        Saved?.Invoke();
    }

    /// <summary>Se guardaron cambios (la sincronización sube lo que cambió).</summary>
    public event Action? Saved;

    public static void FixParents(SessionNode node)
    {
        foreach (var c in node.Children)
        {
            c.Parent = node;
            FixParents(c);
        }
    }

    /// <summary>Inserta manteniendo el orden: carpetas primero, después alfabético.</summary>
    public static void InsertSorted(SessionNode parent, SessionNode child)
    {
        child.Parent = parent;
        int i = 0;
        while (i < parent.Children.Count && Compare(parent.Children[i], child) <= 0) i++;
        parent.Children.Insert(i, child);
    }

    public static void Resort(SessionNode node)
    {
        if (node.Parent == null) return;
        var parent = node.Parent;
        parent.Children.Remove(node);
        InsertSorted(parent, node);
    }

    private static int Compare(SessionNode a, SessionNode b)
    {
        if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
        return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
    }

    private sealed class SessionsFile
    {
        public int Version { get; set; } = 1;
        public SessionNode? Root { get; set; }
    }
}
