using System.Security.Cryptography;
using System.Text;
using Windows.Security.Credentials.UI;

namespace Melon.Services;

/// <summary>
/// Bloqueo de Melon (Opciones → General): tapa la ventana hasta que se verifica con Windows Hello
/// (PIN, huella o cara de Windows) o con una clave maestra. Es un bloqueo de pantalla: no cifra los datos
/// guardados (eso lo hace DPAPI con el usuario de Windows). Las conexiones siguen abiertas mientras tanto.
/// La clave maestra se guarda sólo como hash PBKDF2, en esta PC (no se sincroniza).
/// </summary>
public static class AppLock
{
    private const int Iterations = 200_000;

    /// <summary>"pbkdf2-sha256$iteraciones$sal$hash" (base64).</summary>
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        var p = stored.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2-sha256" || !int.TryParse(p[1], out var it)) return false;
        try
        {
            var salt = Convert.FromBase64String(p[2]);
            var expected = Convert.FromBase64String(p[3]);
            var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, it, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(hash, expected);
        }
        catch (FormatException) { return false; }
    }

    /// <summary>¿Windows Hello está configurado y disponible en esta PC?</summary>
    public static async Task<bool> HelloAvailableAsync()
    {
        try { return await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available; }
        catch { return false; }
    }

    /// <summary>Pide Windows Hello (ventana del sistema, encima de <paramref name="hwnd"/>). true = verificado.</summary>
    public static async Task<bool> VerifyHelloAsync(IntPtr hwnd, string message)
    {
        try
        {
            var r = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, message);
            return r == UserConsentVerificationResult.Verified;
        }
        catch { return false; }
    }

    /// <summary>¿Hay un bloqueo configurado y con algún método para desbloquear?</summary>
    public static bool Enabled
    {
        get
        {
            var s = AppSettings.Current;
            return s.LockEnabled && (s.LockUseHello || !string.IsNullOrEmpty(s.LockPasswordHash));
        }
    }
}
