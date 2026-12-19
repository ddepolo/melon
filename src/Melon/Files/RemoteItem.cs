using System.Globalization;
using Renci.SshNet.Sftp;

namespace Melon.Files;

/// <summary>Un archivo o carpeta remota, listo para mostrar en el explorador.</summary>
public sealed class RemoteItem
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsLink { get; init; }
    public bool IsParent { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Permissions { get; init; } = "";
    public int Mode { get; init; }
    public string Owner { get; init; } = "";
    public string Group { get; init; } = "";

    /// <summary>"usuario:grupo" (o sólo el usuario si el grupo se llama igual).</summary>
    public string OwnerText => IsParent ? "" : Owner == Group ? Owner : $"{Owner}:{Group}";

    public bool IsHidden => Name.StartsWith('.') && !IsParent;

    public string Glyph => IsParent ? "" : IsDirectory ? "" : IsLink ? "" : "";

    public string SizeText => IsDirectory || IsParent ? "" : FormatSize(Size);

    public string ModifiedText => IsParent ? "" : Modified.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    public static RemoteItem From(ISftpFile f, string owner, string group) => new()
    {
        Name = f.Name,
        FullPath = f.FullName,
        IsDirectory = f.IsDirectory,
        IsLink = f.IsSymbolicLink,
        Size = f.Length,
        Modified = f.LastWriteTime,
        Permissions = PermString(f.Attributes),
        Mode = ModeOf(f.Attributes),
        Owner = owner,
        Group = group,
    };

    public static RemoteItem Parent(string path) => new()
    {
        Name = "..",
        FullPath = RemotePath.Parent(path),
        IsDirectory = true,
        IsParent = true,
    };

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{v.ToString(v < 10 ? "0.0" : "0", CultureInfo.InvariantCulture)} {units[u]}";
    }

    private static string PermString(SftpFileAttributes a)
    {
        char T(bool b, char c) => b ? c : '-';
        var type = a.IsDirectory ? 'd' : a.IsSymbolicLink ? 'l' : '-';
        return string.Concat(type,
            T(a.OwnerCanRead, 'r'), T(a.OwnerCanWrite, 'w'), T(a.OwnerCanExecute, 'x'),
            T(a.GroupCanRead, 'r'), T(a.GroupCanWrite, 'w'), T(a.GroupCanExecute, 'x'),
            T(a.OthersCanRead, 'r'), T(a.OthersCanWrite, 'w'), T(a.OthersCanExecute, 'x'));
    }

    public static int ModeOf(SftpFileAttributes a)
    {
        int m = 0;
        if (a.OwnerCanRead) m |= 0x100; if (a.OwnerCanWrite) m |= 0x80; if (a.OwnerCanExecute) m |= 0x40;
        if (a.GroupCanRead) m |= 0x20; if (a.GroupCanWrite) m |= 0x10; if (a.GroupCanExecute) m |= 0x8;
        if (a.OthersCanRead) m |= 0x4; if (a.OthersCanWrite) m |= 0x2; if (a.OthersCanExecute) m |= 0x1;
        return m;
    }
}

/// <summary>Rutas remotas (siempre con '/', sin importar Windows).</summary>
public static class RemotePath
{
    public static string Combine(string dir, string name) => dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public static string Parent(string path)
    {
        var p = path.TrimEnd('/');
        int i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    public static string FileName(string path) => path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..];
}
