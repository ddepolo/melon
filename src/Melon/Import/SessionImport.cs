using System.Text;
using Melon.Models;
using Microsoft.Win32;

namespace Melon.Import;

/// <summary>Resultado de leer sesiones de otro programa: árbol listo para copiar y lo que se omitió.</summary>
public sealed class ImportResult
{
    public SessionNode Root { get; } = SessionNode.NewFolder("root");
    public int Sessions => Root.Descendants().Count(n => !n.IsFolder);

    /// <summary>Tipo de sesión no soportado → cantidad (ej. "RDP" → 3).</summary>
    public Dictionary<string, int> Skipped { get; } = new();

    public void Skip(string kind) => Skipped[kind] = Skipped.GetValueOrDefault(kind) + 1;

    /// <summary>Carpeta por ruta "a\b\c", creándola si hace falta.</summary>
    public SessionNode Folder(string path)
    {
        var node = Root;
        foreach (var part in path.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var next = node.Children.FirstOrDefault(c => c.IsFolder && c.Name.Equals(part, StringComparison.CurrentCultureIgnoreCase));
            if (next == null)
            {
                next = SessionNode.NewFolder(part);
                next.IsExpanded = false;
                Services.SessionStore.InsertSorted(node, next);
            }
            node = next;
        }
        return node;
    }
}

/// <summary>
/// Sesiones de MobaXterm: MobaXterm.ini (instalado: %APPDATA%\MobaXterm; portable: junto al .exe)
/// o un archivo exportado .mxtsessions. Mismo formato:
/// <code>
/// [Bookmarks_1]
/// SubRep=Clientes\Interno        ← carpeta
/// ImgNum=41
/// web1=#109#0%host%22%usuario%...%clave privada (campo 13)%...
/// </code>
/// 109 = SSH y 91 = RDP (Escritorio remoto: host, puerto y usuario); las demás (Telnet, VNC…) se omiten. Las contraseñas no se importan
/// (MobaXterm las guarda cifradas con su propia clave maestra).
/// </summary>
public static class MobaXtermImport
{
    public static IEnumerable<string> DefaultFiles()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string[] candidates =
        [
            Path.Combine(appData, "MobaXterm", "MobaXterm.ini"),
            Path.Combine(docs, "MobaXterm", "MobaXterm.ini"),
        ];
        return candidates.Where(File.Exists);
    }

    private static readonly Dictionary<string, string> Types = new()
    {
        ["91"] = "RDP", ["98"] = "Telnet", ["128"] = "VNC", ["130"] = "FTP", ["140"] = "SFTP",
        ["131"] = "Serie", ["100"] = "Rlogin", ["129"] = "Navegador", ["151"] = "Shell", ["150"] = "Mosh",
    };

    public static ImportResult Read(string file)
    {
        var result = new ImportResult();
        var lines = ReadLines(file);
        var credentials = ReadCredentialUsers(lines);
        string? section = null;
        SessionNode folder = result.Root;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                folder = result.Root;
                continue;
            }
            if (section == null || !section.StartsWith("Bookmarks", StringComparison.OrdinalIgnoreCase)) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            if (key.Equals("SubRep", StringComparison.OrdinalIgnoreCase)) { folder = value.Length == 0 ? result.Root : result.Folder(value); continue; }
            if (key.Equals("ImgNum", StringComparison.OrdinalIgnoreCase)) continue;
            if (!value.StartsWith('#')) continue;

            // "#109#0%campo%campo…"  (después de otro '#' vienen fuente, colores, etc.)
            var head = value.Split('%');
            var typeParts = head[0].Split('#', StringSplitOptions.RemoveEmptyEntries);
            var type = typeParts.Length > 0 ? typeParts[0] : "";
            if (type is not ("109" or "91" or "128"))
            {
                result.Skip(Types.GetValueOrDefault(type, "otro tipo"));
                continue;
            }
            string F(int i) => i + 1 < head.Length ? head[i + 1].Trim() : "";

            var host = F(0);
            if (host.Length == 0) { result.Skip("sin host"); continue; }
            var rdp = type == "91"; // RDP: "#91#4%host%puerto%usuario%…"
            var vnc = type == "128"; // VNC: "#128#5%host%puerto%..."
            var node = rdp ? SessionNode.NewRdp() : vnc ? SessionNode.NewVnc() : SessionNode.NewSsh();
            node.Name = key;
            node.Host = host;
            node.Port = int.TryParse(F(1), out var port) && port is > 0 and < 65536 ? port : node.DefaultPort;
            node.Username = vnc ? "" : F(2);
            // "[nombre]" = credencial guardada de MobaXterm: se toma sólo su usuario.
            if (node.Username.Length > 2 && node.Username[0] == '[' && node.Username[^1] == ']')
                node.Username = credentials.GetValueOrDefault(node.Username[1..^1], "");
            var keyFile = rdp || vnc ? "" : ExpandMobaPath(F(13));
            if (keyFile.Length > 0)
            {
                node.Auth = SshAuth.PrivateKey;
                node.KeyFile = keyFile;
            }
            Services.SessionStore.InsertSorted(folder, node);
        }
        return result;
    }

    /// <summary>[Credentials]: "nombre=usuario:contraseña cifrada" → nombre → usuario (la contraseña no se toca).</summary>
    private static Dictionary<string, string> ReadCredentialUsers(string[] lines)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inSection = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { inSection = line.Equals("[Credentials]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSection) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var value = line[(eq + 1)..];
            var colon = value.IndexOf(':');
            map[line[..eq].Trim()] = (colon >= 0 ? value[..colon] : value).Trim();
        }
        return map;
    }

    /// <summary>MobaXterm guarda las rutas con marcadores: _ProfileDir_ = carpeta del usuario, _CurrentDrive_ = unidad.</summary>
    private static string ExpandMobaPath(string p)
    {
        if (p.Length == 0) return "";
        p = p.Replace("_ProfileDir_", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)
             .Replace("_CurrentDrive_", Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return p.Replace('/', '\\');
    }

    /// <summary>MobaXterm escribe en ANSI (Windows-1252) o UTF-8 según la versión: se prueba UTF-8 estricto primero.</summary>
    private static string[] ReadLines(string file)
    {
        var bytes = File.ReadAllBytes(file);
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding(1252).GetString(bytes);
        }
        return text.TrimStart('﻿').Split('\n');
    }
}

/// <summary>
/// Sesiones guardadas de PuTTY (y KiTTY en modo registro): HKCU\Software\SimonTatham\PuTTY\Sessions.
/// El nombre de cada sesión viene codificado como URL (%20 = espacio). Sólo se importan las SSH.
/// </summary>
public static class PuttyImport
{
    private const string Key = @"Software\SimonTatham\PuTTY\Sessions";

    public static int Count()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetSubKeyNames().Count(n => n != "Default%20Settings") ?? 0;
    }

    public static ImportResult Read()
    {
        var result = new ImportResult();
        using var sessions = Registry.CurrentUser.OpenSubKey(Key);
        if (sessions == null) return result;
        foreach (var sub in sessions.GetSubKeyNames())
        {
            if (sub == "Default%20Settings") continue;
            using var k = sessions.OpenSubKey(sub);
            if (k == null) continue;
            var protocol = (k.GetValue("Protocol") as string ?? "ssh").ToLowerInvariant();
            if (protocol != "ssh") { result.Skip(protocol switch { "telnet" => "Telnet", "serial" => "Serie", "raw" => "Raw", "rlogin" => "Rlogin", _ => protocol }); continue; }

            var host = (k.GetValue("HostName") as string ?? "").Trim();
            var user = (k.GetValue("UserName") as string ?? "").Trim();
            var at = host.LastIndexOf('@'); // PuTTY acepta "usuario@host" en el campo del host
            if (at > 0) { if (user.Length == 0) user = host[..at]; host = host[(at + 1)..]; }
            if (host.Length == 0) { result.Skip("sin host"); continue; }

            var node = SessionNode.NewSsh();
            node.Name = Uri.UnescapeDataString(sub);
            node.Host = host;
            node.Port = k.GetValue("PortNumber") is int port && port is > 0 and < 65536 ? port : 22;
            node.Username = user;
            var keyFile = (k.GetValue("PublicKeyFile") as string ?? "").Trim(); // PuTTY lo llama "Public" pero es la .ppk privada
            if (keyFile.Length > 0)
            {
                node.Auth = SshAuth.PrivateKey;
                node.KeyFile = Environment.ExpandEnvironmentVariables(keyFile);
            }
            // KiTTY puede guardar carpetas en "Folder"
            var folderName = k.GetValue("Folder") as string;
            var folder = string.IsNullOrWhiteSpace(folderName) || folderName == "Default" ? result.Root : result.Folder(folderName);
            Services.SessionStore.InsertSorted(folder, node);
        }
        return result;
    }
}
