using System.Security.Cryptography;
using System.Text;

namespace Melon.Sync;

/// <summary>
/// Cifrado de punta a punta de la cuenta (el servidor nunca ve contraseñas ni datos):
/// <list type="bullet">
/// <item>contraseña + sal → PBKDF2-SHA256 → clave maestra (32 bytes)</item>
/// <item>HMAC(maestra, "melon-auth-v1") → clave de ACCESO: lo único que se manda al servidor</item>
/// <item>HMAC(maestra, "melon-enc-v1") → clave de CIFRADO: nunca sale de la PC</item>
/// <item>llave de los datos: 32 bytes al azar, guardada en el servidor cifrada con la clave de cifrado</item>
/// <item>cada ítem: AES-256-GCM con la llave de los datos; el id del ítem va como dato asociado</item>
/// </list>
/// Formato de lo cifrado: "v1." + base64(nonce[12] | texto cifrado | tag[16]).
/// La página reset.php del servidor hace la misma derivación con WebCrypto.
/// </summary>
public static class VaultCrypto
{
    public const int Iterations = 600_000;
    public const int MinPasswordLength = 10;
    private const string Prefix = "v1.";

    public sealed record Keys(string Auth, byte[] Kek);

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(16);

    public static byte[] NewVaultKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Deriva las claves (tarda ~0,5 s a propósito: correr fuera del hilo de la UI).</summary>
    public static Keys Derive(string password, byte[] salt, int iterations)
    {
        var pwd = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        var master = Rfc2898DeriveBytes.Pbkdf2(pwd, salt, iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var auth = HMACSHA256.HashData(master, "melon-auth-v1"u8);
            var kek = HMACSHA256.HashData(master, "melon-enc-v1"u8);
            return new Keys(Convert.ToBase64String(auth), kek);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
            CryptographicOperations.ZeroMemory(pwd);
        }
    }

    public static string WrapKey(byte[] vaultKey, byte[] kek) => Encrypt(vaultKey, kek, "melon-key"u8);

    public static byte[] UnwrapKey(string wrapped, byte[] kek) => Decrypt(wrapped, kek, "melon-key"u8);

    public static string EncryptItem(string id, string json, byte[] vaultKey)
        => Encrypt(Encoding.UTF8.GetBytes(json), vaultKey, Encoding.UTF8.GetBytes(id));

    public static string DecryptItem(string id, string data, byte[] vaultKey)
        => Encoding.UTF8.GetString(Decrypt(data, vaultKey, Encoding.UTF8.GetBytes(id)));

    private static string Encrypt(ReadOnlySpan<byte> plain, byte[] key, ReadOnlySpan<byte> aad)
    {
        var buf = new byte[12 + plain.Length + 16];
        var nonce = buf.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, buf.AsSpan(12, plain.Length), buf.AsSpan(12 + plain.Length, 16), aad);
        return Prefix + Convert.ToBase64String(buf);
    }

    private static byte[] Decrypt(string data, byte[] key, ReadOnlySpan<byte> aad)
    {
        if (!data.StartsWith(Prefix, StringComparison.Ordinal)) throw new CryptographicException("Formato desconocido.");
        var buf = Convert.FromBase64String(data[Prefix.Length..]);
        if (buf.Length < 28) throw new CryptographicException("Dato cifrado incompleto.");
        var plain = new byte[buf.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(buf.AsSpan(0, 12), buf.AsSpan(12, plain.Length), buf.AsSpan(12 + plain.Length, 16), plain, aad);
        return plain;
    }
}
