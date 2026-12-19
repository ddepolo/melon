using System.Text.RegularExpressions;

namespace Melon.Models;

/// <summary>
/// Comando guardado para mandar a la terminal con un clic (o Ctrl+Shift+Espacio). Puede tener varias líneas
/// y datos a completar al usarlo: {{nombre}} (o {{nombre:valor por defecto}}).
/// </summary>
public sealed class SavedCommand
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Grupo para ordenarlos en el menú ("" = sin grupo).</summary>
    public string Group { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>Mandar Enter al final (ejecutarlo). Si no, queda escrito para completarlo a mano.</summary>
    public bool Enter { get; set; } = true;

    public SavedCommand Clone() => (SavedCommand)MemberwiseClone();

    private static readonly Regex VarRx = new(@"\{\{\s*(?<name>[^{}:]+?)\s*(?::(?<def>[^{}]*))?\}\}", RegexOptions.Compiled);

    /// <summary>Datos a completar, en orden y sin repetir: (nombre, valor por defecto).</summary>
    public IReadOnlyList<(string Name, string Default)> Variables()
    {
        var list = new List<(string, string)>();
        foreach (Match m in VarRx.Matches(Text))
        {
            var name = m.Groups["name"].Value;
            if (list.All(v => !v.Item1.Equals(name, StringComparison.OrdinalIgnoreCase)))
                list.Add((name, m.Groups["def"].Value));
        }
        return list;
    }

    /// <summary>
    /// Lo que se manda a la terminal: los datos reemplazados, cada salto de línea como Enter (\r)
    /// y Enter al final si corresponde.
    /// </summary>
    public string Render(IReadOnlyDictionary<string, string>? values = null)
    {
        var text = VarRx.Replace(Text, m =>
        {
            var name = m.Groups["name"].Value;
            if (values != null)
                foreach (var (k, v) in values)
                    if (k.Equals(name, StringComparison.OrdinalIgnoreCase)) return v;
            return m.Groups["def"].Value;
        });
        text = text.Replace("\r\n", "\n").TrimEnd('\n').Replace('\n', '\r');
        return Enter ? text + "\r" : text;
    }

    /// <summary>Primera línea, para mostrar en menús.</summary>
    public string Preview()
    {
        var line = Text.Replace("\r", "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        var lines = Text.Replace("\r", "").Split('\n').Count(l => l.Trim().Length > 0);
        if (line.Length > 70) line = line[..69] + "…";
        return lines > 1 ? $"{line}  (+{lines - 1})" : line;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Preview() : Name;
}
