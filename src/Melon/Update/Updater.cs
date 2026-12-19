using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Melon.Services;
using Microsoft.Win32;

namespace Melon.Update;

/// <summary>Versión publicada, leída de latest.json y con la firma ya verificada.</summary>
public sealed record UpdateInfo(Version Version, string File, string Sha256, long Size, string Notes, DateTime Published);

/// <summary>
/// Instalación y actualizaciones.
/// <list type="bullet">
/// <item>Se instala sin permisos de administrador en %LOCALAPPDATA%\Programs\Melon\app, con accesos
///   directos y entrada en "Aplicaciones instaladas" (desinstalar).</item>
/// <item>Las versiones se publican en {servidor}/updates: latest.json + Melon-x.y.z-win-x64.zip.
///   latest.json va firmado (ECDSA P-256) con una clave que sólo tiene quien publica; Melon trae
///   la clave pública y rechaza lo que no esté firmado: un servidor comprometido no puede
///   distribuir un Melon falso. El zip se verifica con el SHA-256 firmado.</item>
/// <item>Actualizar: se descarga y descomprime en app.new; al cerrar Melon, un .cmd cambia app.new
///   por app y vuelve a abrir Melon (los archivos en uso no se pisan nunca).</item>
/// </list>
/// Los datos (%APPDATA%\Melon) no se tocan al instalar, actualizar ni desinstalar.
/// </summary>
public static class Updater
{
    /// <summary>
    /// Versiones públicas: los Releases del repo público (latest.json y el zip van como archivos del release).
    /// GitHub redirige latest/download/{archivo} al del último release.
    /// </summary>
    public const string? PublicUpdatesUrl = "https://github.com/ddepolo/melon/releases/latest/download";

    /// <summary>
    /// De dónde se bajan las actualizaciones: Opciones (settings.json), si no el defaults.json de quien
    /// distribuye esta copia, si no los Releases públicos. Null = no hay de dónde.
    /// </summary>
    public static string? UpdatesUrl =>
        (AppSettings.Current.UpdateUrl is { Length: > 0 } u ? u : BuildDefaults.UpdateUrl ?? PublicUpdatesUrl)?.Trim().TrimEnd('/');

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0))
        : new Version(0, 0, 0);

    /// <summary>%LOCALAPPDATA%\Programs\Melon (MELON_INSTALL_DIR lo cambia, para pruebas).</summary>
    public static string InstallDir { get; } = Environment.GetEnvironmentVariable("MELON_INSTALL_DIR") is { Length: > 0 } d
        ? d.TrimEnd('\\')
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Melon");

    public static string AppDir => Path.Combine(InstallDir, "app");

    private static string BaseDir => AppContext.BaseDirectory.TrimEnd('\\');

    /// <summary>Corre desde la carpeta de instalación.</summary>
    public static bool IsInstalled => BaseDir.Equals(AppDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>Compilación de desarrollo (dotnet run / Debug): no se instala ni se actualiza.</summary>
    public static bool IsDevBuild
    {
        get
        {
#if DEBUG
            return true;
#else
            return false;
#endif
        }
    }

    /// <summary>Hay una instalación en esta PC (aunque esta copia corra desde otro lado).</summary>
    public static bool InstallExists => File.Exists(Path.Combine(AppDir, "Melon.exe"));

    // ================================================================ buscar

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"Melon/{Current}");
        return h;
    }

    /// <summary>Lee latest.json, verifica la firma y devuelve la versión si es más nueva que esta.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        var url = UpdatesUrl ?? throw new InvalidOperationException("Esta copia de Melon no tiene configurado de dónde bajar las actualizaciones.");
        var json = await Http.GetStringAsync($"{url}/latest.json?t={DateTime.UtcNow.Ticks}", ct);
        var info = ParseAndVerify(json);
        return info.Version > Current ? info : null;
    }

    internal static UpdateInfo ParseAndVerify(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string name) => r.GetProperty(name).GetString() ?? throw new InvalidDataException($"Falta {name}.");
        var version = Version.Parse(S("version"));
        var file = S("file");
        var sha = S("sha256").ToLowerInvariant();
        var size = r.GetProperty("size").GetInt64();
        if (!Regex.IsMatch(file, @"^Melon-[0-9.]+-win-x64\.zip$") || !Regex.IsMatch(sha, "^[0-9a-f]{64}$") || size <= 0)
            throw new InvalidDataException("latest.json tiene datos inválidos.");

        var signature = Convert.FromBase64String(S("signature"));
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateKey.PublicKey), out _);
        if (!ecdsa.VerifyData(UpdateSignature.Payload(version.ToString(3), file, sha, size), signature, HashAlgorithmName.SHA256))
            throw new CryptographicException("La firma de la actualización no es válida: no se instala.");

        var notes = r.TryGetProperty("notes", out var n) ? n.GetString() ?? "" : "";
        var published = r.TryGetProperty("published", out var p) && p.TryGetDateTime(out var d) ? d : DateTime.MinValue;
        return new UpdateInfo(version, file, sha, size, notes, published);
    }

    // ============================================================ actualizar

    /// <summary>
    /// Descarga, verifica y prepara la versión nueva en app.new, y deja corriendo el .cmd que la
    /// pone en su lugar cuando Melon se cierre. Después hay que cerrar Melon.
    /// </summary>
    public static async Task PrepareUpdateAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        if (!IsInstalled) throw new InvalidOperationException("Sólo se actualiza la copia instalada.");
        var dir = Path.Combine(AppPaths.LocalDir, "updates");
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, info.File);

        // Descargar (con progreso) y verificar el SHA-256 firmado.
        var url = UpdatesUrl ?? throw new InvalidOperationException("No hay de dónde bajar las actualizaciones.");
        using (var res = await Http.GetAsync($"{url}/{info.File}", HttpCompletionOption.ResponseHeadersRead, ct))
        {
            res.EnsureSuccessStatusCode();
            await using var src = await res.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zip);
            var buf = new byte[81920];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                progress?.Report((double)done / info.Size);
            }
        }
        string hash;
        await using (var fs = File.OpenRead(zip))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        if (hash != info.Sha256 || new FileInfo(zip).Length != info.Size)
        {
            File.Delete(zip);
            throw new CryptographicException("El archivo descargado no coincide con la versión publicada (puede estar dañado). Probá de nuevo.");
        }

        // Descomprimir en app.new y comprobar que es la versión esperada.
        var appNew = AppDir + ".new";
        if (Directory.Exists(appNew)) Directory.Delete(appNew, true);
        await Task.Run(() => ZipFile.ExtractToDirectory(zip, appNew), ct);
        var exe = Path.Combine(appNew, "Melon.exe");
        var fv = File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe) : null;
        if (fv == null || new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart) != info.Version)
        {
            Directory.Delete(appNew, true);
            throw new InvalidDataException("El paquete no contiene la versión esperada.");
        }
        File.Delete(zip);
        RunSwapScript(appNew, AppDir);
    }

    /// <summary>.cmd que espera a que este Melon se cierre, cambia la carpeta y abre el nuevo.</summary>
    private static void RunSwapScript(string newDir, string appDir)
    {
        var script = Path.Combine(Path.GetTempPath(), $"melon-update-{Guid.NewGuid():N}.cmd");
        var pid = Environment.ProcessId;
        File.WriteAllText(script, $"""
            @echo off
            chcp 65001 >nul
            :wait
            tasklist /FI "PID eq {pid}" 2>nul | find " {pid} " >nul && (ping -n 2 127.0.0.1 >nul & goto wait)
            set /a tries=0
            set "result=--updated"
            :swap
            if exist "{appDir}.old" rmdir /s /q "{appDir}.old"
            if exist "{appDir}" move "{appDir}" "{appDir}.old" >nul 2>&1 || goto retry
            move "{newDir}" "{appDir}" >nul 2>&1 || (move "{appDir}.old" "{appDir}" >nul 2>&1 & set "result=--update-failed" & goto start)
            rmdir /s /q "{appDir}.old" >nul 2>&1
            goto start
            :retry
            set /a tries+=1
            if %tries% lss 60 (ping -n 2 127.0.0.1 >nul & goto swap)
            set "result=--update-failed"
            :start
            start "" /D "{appDir}" "{appDir}\Melon.exe" %result%
            del "%~f0"
            """, new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
        {
            CreateNoWindow = true, UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(), // si heredara la carpeta de Melon, no la podría mover ni borrar
        });
    }

    /// <summary>Al arrancar: limpiar restos de una actualización y registrar la versión instalada.</summary>
    public static void AfterStart()
    {
        if (!IsInstalled) return;
        try { if (Directory.Exists(AppDir + ".old")) Directory.Delete(AppDir + ".old", true); } catch { }
        try { if (Directory.Exists(AppDir + ".new")) Directory.Delete(AppDir + ".new", true); } catch { }
        try { RegisterUninstall(); } catch { }
    }

    // ============================================================== instalar

    /// <summary>
    /// Copia esta versión (corriendo desde un zip descomprimido, por ejemplo en Descargas) a la
    /// carpeta de instalación, crea los accesos directos y abre la copia instalada.
    /// </summary>
    public static void Install(bool desktopShortcut)
    {
        if (IsDevBuild || IsInstalled) return;
        Directory.CreateDirectory(InstallDir);
        var appNew = AppDir + ".new";
        if (Directory.Exists(appNew)) Directory.Delete(appNew, true);
        CopyDirectory(BaseDir, appNew);

        if (Directory.Exists(AppDir))
        {
            // Hay una instalación anterior: no puede estar abierta.
            if (InstalledProcessRunning())
                throw new InvalidOperationException("Melon instalado está abierto. Cerralo y volvé a intentar.");
            Directory.Delete(AppDir, true);
        }
        Directory.Move(appNew, AppDir);

        var exe = Path.Combine(AppDir, "Melon.exe");
        CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Melon.lnk"), exe);
        if (desktopShortcut)
            CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Melon.lnk"), exe);
        RegisterUninstall(exe, Current);
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppDir });
    }

    private static bool InstalledProcessRunning() =>
        Process.GetProcessesByName("Melon").Any(p =>
        {
            try { return p.Id != Environment.ProcessId && p.MainModule?.FileName?.StartsWith(AppDir + "\\", StringComparison.OrdinalIgnoreCase) == true; }
            catch { return false; }
        });

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)), overwrite: true);
    }

    private static void CreateShortcut(string lnk, string target)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell no disponible.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic sc = shell.CreateShortcut(lnk);
            sc.TargetPath = target;
            sc.WorkingDirectory = Path.GetDirectoryName(target);
            sc.IconLocation = target + ",0";
            sc.Description = "Melon: conexiones SSH y archivos";
            sc.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Melon";

    /// <summary>Entrada en Configuración → Aplicaciones (sin permisos de administrador: HKCU).</summary>
    private static void RegisterUninstall(string? exe = null, Version? version = null)
    {
        exe ??= Path.Combine(AppDir, "Melon.exe");
        version ??= Current;
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", "Melon");
        k.SetValue("DisplayVersion", version.ToString(3));
        k.SetValue("Publisher", "Melon");
        k.SetValue("DisplayIcon", exe + ",0");
        k.SetValue("InstallLocation", InstallDir);
        k.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        try
        {
            var kb = Directory.EnumerateFiles(AppDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024;
            k.SetValue("EstimatedSize", (int)Math.Min(kb, int.MaxValue), RegistryValueKind.DWord);
        }
        catch { }
    }

    // =========================================================== desinstalar

    /// <summary>Quita accesos directos y la entrada del registro, y borra la carpeta al cerrar. Los datos quedan.</summary>
    public static void Uninstall()
    {
        foreach (var lnk in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Melon.lnk"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Melon.lnk"),
                 })
            try { if (File.Exists(lnk)) File.Delete(lnk); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }
        StartWithWindows.Remove();

        var script = Path.Combine(Path.GetTempPath(), $"melon-uninstall-{Guid.NewGuid():N}.cmd");
        var pid = Environment.ProcessId;
        File.WriteAllText(script, $"""
            @echo off
            chcp 65001 >nul
            :wait
            tasklist /FI "PID eq {pid}" 2>nul | find " {pid} " >nul && (ping -n 2 127.0.0.1 >nul & goto wait)
            rmdir /s /q "{InstallDir}"
            del "%~f0"
            """, new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
        {
            CreateNoWindow = true, UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(), // si heredara la carpeta de Melon, no la podría mover ni borrar
        });
    }
}
