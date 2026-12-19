namespace Melon.Models;

public enum SerialParity { None, Odd, Even, Mark, Space }
public enum SerialStopBits { One, OnePointFive, Two }
public enum SerialFlow { None, XOnXOff, RtsCts }

/// <summary>Opciones de las sesiones de terminal local, Telnet y puerto serie.</summary>
public sealed class TermOptions
{
    // --- terminal local
    /// <summary>powershell, pwsh, cmd, wsl, gitbash o custom.</summary>
    public string Shell { get; set; } = "powershell";
    /// <summary>Línea de comandos si Shell = custom (también: distribución de WSL, ej. "-d Ubuntu").</summary>
    public string? Command { get; set; }
    /// <summary>Carpeta inicial (null = carpeta del usuario).</summary>
    public string? WorkingDir { get; set; }

    // --- puerto serie (el puerto va en SessionNode.Host, ej. COM3)
    public int BaudRate { get; set; } = 9600;
    public int DataBits { get; set; } = 8;
    public SerialParity Parity { get; set; } = SerialParity.None;
    public SerialStopBits StopBits { get; set; } = SerialStopBits.One;
    public SerialFlow Flow { get; set; } = SerialFlow.None;

    // --- Telnet y serie
    /// <summary>Qué manda Enter: "\r" (CR, lo normal en serie) o "\r\n" (CR LF, lo normal en Telnet).</summary>
    public string? EnterSends { get; set; }
    /// <summary>Repetir localmente lo que se escribe (para equipos que no devuelven el eco).</summary>
    public bool LocalEcho { get; set; }

    public TermOptions Clone() => (TermOptions)MemberwiseClone();

    public static string ShellName(string shell) => shell switch
    {
        "powershell" => "PowerShell",
        "pwsh" => "PowerShell 7",
        "cmd" => "Símbolo del sistema (CMD)",
        "wsl" => "WSL (Linux)",
        "gitbash" => "Git Bash",
        _ => "Comando",
    };
}
