namespace Melon.Models;

public enum VncScale
{
    /// <summary>La pantalla remota se achica o agranda para entrar en la pestaña.</summary>
    Fit,
    /// <summary>Tamaño real, con barras de desplazamiento si no entra.</summary>
    Real,
    /// <summary>Se le pide al servidor que cambie su resolución al tamaño de la pestaña (TigerVNC, x11vnc…).</summary>
    Remote,
}

/// <summary>Opciones de una sesión VNC.</summary>
public sealed class VncOptions
{
    public VncScale Scale { get; set; } = VncScale.Fit;
    /// <summary>Sólo mirar: no se mandan teclas ni mouse.</summary>
    public bool ViewOnly { get; set; }
    /// <summary>Compartir la sesión con otros clientes conectados (si no, el servidor puede desconectarlos).</summary>
    public bool Shared { get; set; } = true;
    /// <summary>Portapapeles compartido (texto).</summary>
    public bool Clipboard { get; set; } = true;
    /// <summary>Calidad JPEG 0–9 (Tight). Más alta = mejor imagen, más datos.</summary>
    public int Quality { get; set; } = 6;
    /// <summary>Compresión 0–9. Más alta = menos datos, más CPU.</summary>
    public int Compression { get; set; } = 2;

    public VncOptions Clone() => (VncOptions)MemberwiseClone();
}
