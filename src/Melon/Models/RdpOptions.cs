namespace Melon.Models;

public enum RdpDisplay
{
    /// <summary>La resolución sigue el tamaño de la pestaña (y se reajusta al cambiarlo).</summary>
    Fit,
    /// <summary>Pantalla completa al conectar.</summary>
    FullScreen,
    /// <summary>Resolución fija (Width × Height), escalada para entrar en la pestaña.</summary>
    Fixed,
}

public enum RdpAudio
{
    /// <summary>El sonido del equipo remoto se escucha en esta PC.</summary>
    Local,
    /// <summary>Se reproduce en el equipo remoto.</summary>
    Remote,
    None,
}

/// <summary>Opciones de una sesión de Escritorio remoto (RDP).</summary>
public sealed class RdpOptions
{
    public RdpDisplay Display { get; set; } = RdpDisplay.Fit;
    public int Width { get; set; } = 1600;
    public int Height { get; set; } = 900;
    public bool Clipboard { get; set; } = true;
    public bool Drives { get; set; }
    public bool Printers { get; set; }
    public RdpAudio Audio { get; set; } = RdpAudio.Local;
    /// <summary>Sesión de consola / administración (mstsc /admin).</summary>
    public bool Admin { get; set; }

    public RdpOptions Clone() => (RdpOptions)MemberwiseClone();
}
