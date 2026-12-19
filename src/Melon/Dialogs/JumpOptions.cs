using System.Windows.Controls;
using Melon.Models;
using Melon.Services;

namespace Melon.Dialogs;

/// <summary>Opción de "Saltar por" (Id null = conexión directa).</summary>
internal sealed record JumpOption(string? Id, string Label);

internal static class JumpOptions
{
    /// <summary>
    /// Llena el combo con las sesiones SSH por las que se puede saltar: todas menos <paramref name="source"/>
    /// y las que ya saltan por ella (formarían un ciclo). Un escritorio remoto no sirve de bastión.
    /// </summary>
    public static void Fill(ComboBox combo, SessionNode source)
    {
        var options = new List<JumpOption> { new(null, "Ninguno (conexión directa)") };
        var all = SessionStore.Main?.Root.Descendants().Where(n => !n.IsFolder).ToList() ?? [];
        bool LeadsToSource(SessionNode n)
        {
            var seen = new HashSet<string>();
            for (var id = n.JumpId; id != null && seen.Add(id); id = all.FirstOrDefault(x => x.Id == id)?.JumpId)
                if (id == source.Id) return true;
            return false;
        }
        foreach (var n in all.Where(n => n.IsSsh).OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase))
            if (n.Id != source.Id && !LeadsToSource(n)) options.Add(new(n.Id, $"{n.Name}  —  {n.Endpoint}"));
        if (source.JumpId != null && options.All(o => o.Id != source.JumpId))
            options.Add(new(source.JumpId, "(sesión borrada: elegí otra)"));
        combo.ItemsSource = options;
        combo.SelectedItem = options.FirstOrDefault(o => o.Id == source.JumpId) ?? options[0];
    }

    public static string? Selected(ComboBox combo) => (combo.SelectedItem as JumpOption)?.Id;
}
