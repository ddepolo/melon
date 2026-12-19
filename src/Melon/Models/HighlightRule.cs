using System.Text.RegularExpressions;

namespace Melon.Models;

/// <summary>
/// Regla de resaltado de la terminal (Opciones → Terminal): palabras sueltas o una expresión regular,
/// con un color. Sólo cambia cómo se ve: lo que manda el servidor no se toca.
/// </summary>
public sealed class HighlightRule
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    /// <summary>Palabras separadas por coma (palabras enteras), o la expresión regular si <see cref="IsRegex"/>.</summary>
    public string Pattern { get; set; } = "";
    public bool IsRegex { get; set; }
    public bool MatchCase { get; set; }
    /// <summary>#RRGGBB.</summary>
    public string Color { get; set; } = "#F14C4C";
    /// <summary>Pintar el fondo en vez de la letra.</summary>
    public bool Background { get; set; }

    public HighlightRule Clone() => (HighlightRule)MemberwiseClone();

    public static List<HighlightRule> Defaults() =>
    [
        new() { Name = "Errores", Color = "#F14C4C",
                Pattern = "error, errors, errores, err, fail, failed, failure, fatal, critical, crit, panic, denied, refused, exception, invalid, unreachable, timeout, falló, fallo, denegado, rechazado" },
        new() { Name = "Advertencias", Color = "#E5C07B",
                Pattern = "warning, warnings, warn, deprecated, advertencia, aviso" },
        new() { Name = "Correcto", Color = "#7CC36E",
                Pattern = "ok, success, successful, successfully, succeeded, passed, correcto" },
        new() { Name = "Direcciones IP", Color = "#4EC9B0", IsRegex = true,
                Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2})?\b" },
    ];

    /// <summary>Palabras de una regla de palabras (sin vacías ni repetidas).</summary>
    public IReadOnlyList<string> Words() => Pattern
        .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(MatchCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>
    /// Expresión para JavaScript (xterm.js). Las palabras van enteras: no se resalta "error" dentro de "terror"
    /// (también con letras con tilde, por eso no se usa \b).
    /// </summary>
    public string? JsSource()
    {
        if (IsRegex) return string.IsNullOrWhiteSpace(Pattern) ? null : Pattern;
        var words = Words();
        if (words.Count == 0) return null;
        // Las más largas primero, para que "errors" gane a "error".
        var alt = string.Join("|", words.OrderByDescending(w => w.Length).Select(EscapeJs));
        return $@"(?<![\p{{L}}\p{{N}}_])(?:{alt})(?![\p{{L}}\p{{N}}_])";
    }

    /// <summary>Por qué la expresión no sirve (o null si está bien). Se valida con .NET: casi igual que JavaScript.</summary>
    public string? Problem()
    {
        if (!IsRegex) return Words().Count == 0 ? "Escribí al menos una palabra." : null;
        if (string.IsNullOrWhiteSpace(Pattern)) return "Escribí la expresión.";
        try
        {
            var re = new Regex(Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200));
            if (re.IsMatch("")) return "La expresión coincide con un texto vacío: resaltaría todo.";
            return null;
        }
        catch (ArgumentException ex) { return "La expresión no es válida: " + ex.Message; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static string EscapeJs(string word)
    {
        var sb = new System.Text.StringBuilder(word.Length + 8);
        foreach (var c in word)
        {
            // Sólo los caracteres especiales: con la bandera "u" de JavaScript, "\-" o "\:" son un error.
            if ("\\^$.*+?()[]{}|/".Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool IsColor(string? s) => s is { Length: 7 } && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);
}
