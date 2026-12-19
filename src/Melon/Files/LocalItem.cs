using System.Globalization;

namespace Melon.Files;

/// <summary>Un archivo, carpeta o unidad de esta PC, para el panel local.</summary>
public sealed class LocalItem
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsDrive { get; init; }
    public bool IsParent { get; init; }
    public bool IsHidden { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Label { get; init; } = "";

    public string Glyph => IsParent ? "" : IsDrive ? "" : IsDirectory ? "" : "";

    public string SizeText => IsDirectory || IsParent ? "" : RemoteItem.FormatSize(Size);

    // En las unidades, la columna "Modificado" muestra el espacio libre.
    public string ModifiedText => IsDrive ? Label : IsParent ? "" : Modified.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    public static LocalItem From(FileSystemInfo i) => new()
    {
        Name = i.Name,
        FullPath = i.FullName,
        IsDirectory = i is DirectoryInfo,
        IsHidden = i.Attributes.HasFlag(FileAttributes.Hidden) || i.Name.StartsWith('.'),
        Size = i is FileInfo f ? f.Length : 0,
        Modified = i.LastWriteTime,
    };

    public static LocalItem From(DriveInfo d)
    {
        string label = "";
        try { if (d.IsReady) label = $"{RemoteItem.FormatSize(d.AvailableFreeSpace)} libres"; } catch { }
        string vol = "";
        try { if (d.IsReady) vol = d.VolumeLabel; } catch { }
        var letter = d.Name.TrimEnd('\\');
        return new LocalItem
        {
            Name = string.IsNullOrEmpty(vol) ? letter : $"{vol} ({letter})",
            FullPath = d.Name,
            IsDirectory = true,
            IsDrive = true,
            Label = label,
        };
    }

    public static LocalItem Parent(string? parentPath) => new()
    {
        Name = "..",
        FullPath = parentPath ?? "",
        IsDirectory = true,
        IsParent = true,
    };
}
