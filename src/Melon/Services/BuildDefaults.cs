using System.Text.Json;

namespace Melon.Services;

/// <summary>
/// Valores por defecto de quien distribuye esta copia de Melon, leídos de defaults.json junto a Melon.exe.
/// El código no trae ningún servidor: sin ese archivo, Melon funciona todo local, la sincronización pide
/// la dirección del servidor y las actualizaciones salen de los Releases públicos (Updater.PublicUpdatesUrl).
/// tools/Melon.Publish mete el archivo en el paquete (ver --defaults).
/// <code>{ "syncServer": "https://ejemplo.com/melon", "updateUrl": "https://ejemplo.com/melon/updates" }</code>
/// </summary>
public static class BuildDefaults
{
    public const string FileName = "defaults.json";

    private sealed class Data
    {
        public string? SyncServer { get; set; }
        public string? UpdateUrl { get; set; }
    }

    private static readonly Data Values = Load();

    /// <summary>Servidor de sincronización sugerido (null = el usuario escribe el suyo).</summary>
    public static string? SyncServer => Clean(Values.SyncServer);

    /// <summary>Carpeta de actualizaciones (null = la pública).</summary>
    public static string? UpdateUrl => Clean(Values.UpdateUrl);

    private static string? Clean(string? url) => string.IsNullOrWhiteSpace(url) ? null : url.Trim().TrimEnd('/');

    private static Data Load()
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, FileName);
            if (File.Exists(file))
                return JsonSerializer.Deserialize<Data>(File.ReadAllText(file),
                           new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Data();
        }
        catch { }
        return new Data();
    }
}
