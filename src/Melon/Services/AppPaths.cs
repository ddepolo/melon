namespace Melon.Services;

public static class AppPaths
{
    /// <summary>%APPDATA%\Melon — sesiones, known_hosts y configuración.</summary>
    /// (La variable de entorno MELON_DATA_DIR la reemplaza: sirve para pruebas o para tener otro perfil.)
    public static string DataDir { get; } = Ensure(Environment.GetEnvironmentVariable("MELON_DATA_DIR") is { Length: > 0 } custom
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Melon"));

    /// <summary>%LOCALAPPDATA%\Melon — caché de WebView2 (no hace falta sincronizar).</summary>
    public static string LocalDir { get; } = Ensure(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Melon"));

    public static string SessionsFile => Path.Combine(DataDir, "sessions.json");
    public static string KnownHostsFile => Path.Combine(DataDir, "known_hosts.json");
    public static string WebViewDataDir => Path.Combine(LocalDir, "WebView2");
    public static string WebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    private static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Escribe el archivo de forma atómica (tmp + replace) para no corromperlo si se corta.</summary>
    public static void WriteAllTextAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        if (File.Exists(path))
            File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tmp, path);
    }
}
