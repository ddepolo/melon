using System.Security.Cryptography;
using System.Text;

namespace Melon.Services;

/// <summary>
/// Cifra secretos con DPAPI atado al usuario de Windows actual: sólo ese usuario
/// en esta PC puede descifrarlos. (Para sincronizar entre PCs, en la etapa 3,
/// se usará otro esquema con clave maestra.)
/// </summary>
public static class Secret
{
    private static readonly byte[] Entropy = "Melon.secret.v1"u8.ToArray();

    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(data);
    }

    public static string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrEmpty(protectedBase64)) return null;
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(protectedBase64), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception)
        {
            return null; // otro usuario / otra PC / dato corrupto
        }
    }
}
