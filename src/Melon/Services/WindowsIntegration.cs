using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Melon.Services;

/// <summary>Iniciar con Windows (clave Run de HKCU, sin administrador).</summary>
public static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Melon";

    private static string Exe => Path.Combine(AppContext.BaseDirectory, "Melon.exe");

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string v && v.Contains(Exe, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) k.SetValue(ValueName, $"\"{Exe}\" --startup");
        else k.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Al desinstalar.</summary>
    public static void Remove()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            k?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch { }
    }
}

/// <summary>
/// Una sola instancia por copia de Melon (y por usuario). Si ya hay una abierta, la nueva le pasa
/// sus argumentos (por ejemplo --open "sesión") por un pipe, la otra se muestra, y la nueva se cierra.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();

    public bool IsFirst { get; }

    /// <summary>Otra instancia pidió mostrarse (con sus argumentos). Se llama desde otro hilo.</summary>
    public event Action<string[]>? Activated;

    public SingleInstance()
    {
        // Distinta por carpeta: la copia instalada y una copia suelta pueden convivir (sirve al instalar).
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            AppContext.BaseDirectory.ToLowerInvariant() + "|" + Environment.UserName)))[..16];
        _pipeName = "Melon-" + id;
        _mutex = new Mutex(initiallyOwned: true, @"Local\Melon-" + id, out var created);
        IsFirst = created;
    }

    public void StartListening() => _ = Task.Run(ListenLoop);

    private async Task ListenLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var text = await reader.ReadToEndAsync(_cts.Token);
                Activated?.Invoke(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            }
            catch (OperationCanceledException) { return; }
            catch { await Task.Delay(200); }
        }
    }

    /// <summary>Le pasa los argumentos a la instancia que ya está abierta.</summary>
    public bool SendToFirst(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(3000);
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', args) + "\n");
            client.Write(bytes);
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { if (IsFirst) _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
    }
}
