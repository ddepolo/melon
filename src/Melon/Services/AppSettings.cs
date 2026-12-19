using System.Text.Json;

namespace Melon.Services;

/// <summary>Preferencias generales en %APPDATA%\Melon\settings.json.</summary>
public sealed class AppSettings
{
    public static AppSettings Current { get; } = Load();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    /// <summary>Editor para "Editar" archivos remotos. Null = detectar (VS Code, Notepad++, Bloc de notas).</summary>
    public string? EditorPath { get; set; }

    /// <summary>Mostrar el panel de archivos al abrir una pestaña.</summary>
    public bool FilesPanelOpen { get; set; }

    public double FilesPanelWidth { get; set; } = 340;

    public bool ShowHiddenFiles { get; set; } = true;

    /// <summary>Vista doble: archivos locales a la izquierda, remotos a la derecha.</summary>
    public bool FilesDualMode { get; set; }

    public double FilesDualWidth { get; set; } = 780;

    /// <summary>El panel remoto sigue la carpeta actual de la terminal (cd).</summary>
    public bool FollowTerminal { get; set; } = true;

    /// <summary>Última carpeta abierta en el panel local.</summary>
    public string? LocalPath { get; set; }

    /// <summary>Carpeta por defecto para descargas.</summary>
    public string? DownloadFolder { get; set; }

    /// <summary>Carpeta de actualizaciones (null = la de defaults.json o la pública; ver Updater.UpdatesUrl).</summary>
    public string? UpdateUrl { get; set; }

    public bool AutoCheckUpdates { get; set; } = true;

    // ---------------------------------------------------------------- general

    /// <summary>Al cerrar la ventana principal, Melon sigue en la bandeja (junto al reloj).</summary>
    public bool CloseToTray { get; set; }

    /// <summary>Al minimizar, se oculta en la bandeja en vez de quedar en la barra de tareas.</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>Al iniciar con Windows, arrancar oculto en la bandeja (o minimizado).</summary>
    public bool StartMinimized { get; set; } = true;

    public bool ConfirmCloseWithConnections { get; set; } = true;

    // ---------------------------------------------------------------- bloqueo

    /// <summary>Pedir Windows Hello o la clave maestra para usar Melon.</summary>
    public bool LockEnabled { get; set; }
    /// <summary>Desbloquear con Windows Hello (PIN, huella o cara).</summary>
    public bool LockUseHello { get; set; } = true;
    /// <summary>Hash de la clave maestra (AppLock.HashPassword). Null = sin clave maestra.</summary>
    public string? LockPasswordHash { get; set; }
    /// <summary>Bloquear al ocultarse en la bandeja (cerrar con la X / minimizar a la bandeja).</summary>
    public bool LockOnHide { get; set; } = true;
    /// <summary>Bloquear después de estos minutos sin usar la PC (0 = nunca).</summary>
    public int LockIdleMinutes { get; set; } = 15;

    // --------------------------------------------------------------- terminal

    public string TermFont { get; set; } = "Cascadia Mono";
    public int TermFontSize { get; set; } = 14;
    /// <summary>Tema de colores: melon, clasico, solarized, monokai, claro.</summary>
    public string TermTheme { get; set; } = "melon";
    /// <summary>block, bar, underline.</summary>
    public string TermCursorStyle { get; set; } = "block";
    public bool TermCursorBlink { get; set; } = true;
    public int TermScrollback { get; set; } = 20000;
    public bool TermCopyOnSelect { get; set; } = true;
    public bool TermRightClickPaste { get; set; } = true;

    /// <summary>Resaltar palabras en la terminal (errores en rojo, advertencias en amarillo…).</summary>
    public bool TermHighlight { get; set; } = true;
    public List<Models.HighlightRule> TermHighlightRules { get; set; } = Models.HighlightRule.Defaults();

    /// <summary>Guardar la salida de todas las terminales SSH en archivos de texto.</summary>
    public bool LogAllSessions { get; set; }

    /// <summary>Carpeta de los registros (null = Documentos\Melon\Registros).</summary>
    public string? LogFolder { get; set; }

    public string ResolveLogFolder() => string.IsNullOrWhiteSpace(LogFolder) ? Terminal.SessionLog.DefaultFolder : LogFolder;

    // --------------------------------------------------------------- conexión

    /// <summary>Cada cuántos segundos mandar un keepalive (0 = nunca).</summary>
    public int KeepAliveSeconds { get; set; } = 30;
    public int ConnectTimeoutSeconds { get; set; } = 15;

    /// <summary>Se cambiaron opciones que afectan a lo que está abierto (terminales, etc.).</summary>
    public static event Action? Changed;

    public static void NotifyChanged() => Changed?.Invoke();

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            AppPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>Editor a usar: el configurado, o el primero que encuentre instalado.</summary>
    public string ResolveEditor()
    {
        if (!string.IsNullOrEmpty(EditorPath) && File.Exists(EditorPath)) return EditorPath;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string[] candidates =
        [
            Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(pf, "Microsoft VS Code", "Code.exe"),
            Path.Combine(pf, "Notepad++", "notepad++.exe"),
            Path.Combine(pf86, "Notepad++", "notepad++.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists) ?? "notepad.exe";
    }

    public static string EditorDisplayName(string path) => Path.GetFileNameWithoutExtension(path) switch
    {
        "Code" => "VS Code",
        "notepad++" => "Notepad++",
        "notepad" => "Bloc de notas",
        var n => n,
    };
}
