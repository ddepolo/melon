using System.Text.Json;
using Melon.Services;

namespace Melon.Sync;

/// <summary>
/// Estado de la cuenta en esta PC (%APPDATA%\Melon\account.json). El token y la llave de los
/// datos se guardan protegidos con DPAPI (sólo este usuario de Windows los puede leer).
/// </summary>
public sealed class AccountState
{
    public string Server { get; set; } = SyncService.DefaultServer;
    public string? Email { get; set; }
    public int UserId { get; set; }
    public string? ProtectedToken { get; set; }
    public string? ProtectedVaultKey { get; set; }

    /// <summary>Último número de cambio del servidor que esta PC ya tiene.</summary>
    public long Rev { get; set; }

    /// <summary>id de ítem → hash del contenido acordado con el servidor (para detectar cambios locales).</summary>
    public Dictionary<string, string> Synced { get; set; } = new();

    /// <summary>id de ítem → descripción ("sesión «web1» en Clientes"), para el registro de lo borrado.</summary>
    public Dictionary<string, string> Labels { get; set; } = new();

    public DateTime? LastSync { get; set; }

    private static string FilePath => Path.Combine(AppPaths.DataDir, "account.json");

    public static AccountState Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AccountState>(File.ReadAllText(FilePath)) ?? new AccountState();
        }
        catch { }
        return new AccountState();
    }

    public void Save() =>
        AppPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    public string? Token
    {
        get => Secret.Unprotect(ProtectedToken);
        set => ProtectedToken = Secret.Protect(value);
    }

    public byte[]? VaultKey
    {
        get => Secret.Unprotect(ProtectedVaultKey) is { } s ? Convert.FromBase64String(s) : null;
        set => ProtectedVaultKey = value == null ? null : Secret.Protect(Convert.ToBase64String(value));
    }

    /// <summary>Olvida todo lo de la cuenta (conserva servidor y mail para el próximo inicio de sesión).</summary>
    public void Forget()
    {
        UserId = 0;
        ProtectedToken = null;
        ProtectedVaultKey = null;
        Rev = 0;
        Synced.Clear();
        Labels.Clear();
        LastSync = null;
    }
}
