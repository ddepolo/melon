using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Melon.Models;
using Melon.Services;

namespace Melon.Sync;

public enum SyncState { Off, Idle, Syncing, Error, NeedsLogin }

/// <summary>
/// Sincroniza el árbol de sesiones (con sus contraseñas) y las claves de host conocidas con la
/// cuenta, cifrado de punta a punta. Cada sesión, carpeta o host es un "ítem" con su id; se suben
/// los que cambiaron desde la última sincronización y se aplican los que cambiaron en otras PCs.
/// Si dos PCs cambian lo mismo, gana el último que sincroniza.
/// Todo corre en el hilo de la UI salvo el HTTP y la derivación de claves.
/// </summary>
public sealed class SyncService
{
    /// <summary>Servidor sugerido por quien distribuye esta copia (defaults.json); "" = no hay, el usuario pone el suyo.</summary>
    public static string DefaultServer => Services.BuildDefaults.SyncServer ?? "";

    private readonly SessionStore _store;
    private readonly Dispatcher _ui;
    private readonly AccountState _st = AccountState.Load();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _debounce;
    private bool _busy, _again, _applying;

    /// <summary>Se aplicaron cambios de otra PC al árbol (refrescar filtro, etc.).</summary>
    public event Action? Applied;

    public event Action? StatusChanged;

    /// <summary>Registro de sincronización de esta PC.</summary>
    public SyncLog Log { get; } = SyncLog.Load();

    public SyncService(SessionStore store, Dispatcher ui)
    {
        _store = store;
        _ui = ui;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(60), DispatcherPriority.Background, (_, _) => _ = SyncNowAsync(), ui);
        _debounce = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(2) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = SyncNowAsync(); };
        _store.Saved += RequestSync;
        KnownHosts.Instance.Changed += RequestSync;
        CommandStore.Main.Saved += RequestSync;
        State = !IsLoggedIn ? SyncState.Off : _st.Token == null ? SyncState.NeedsLogin : SyncState.Idle;
    }

    // ================================================================== estado

    public bool IsLoggedIn => _st.Email != null && _st.UserId != 0;
    public string? Email => _st.Email;
    public string Server => _st.Server;
    public DateTime? LastSync => _st.LastSync;
    public SyncState State { get; private set; }
    public string? LastError { get; private set; }

    public string StatusText => State switch
    {
        SyncState.Off => "Sin cuenta",
        SyncState.Syncing => "Sincronizando…",
        SyncState.NeedsLogin => "Iniciá sesión de nuevo",
        SyncState.Error => "Sin sincronizar",
        _ => _st.LastSync is { } t ? $"Sincronizado {t.ToLocalTime():HH:mm}" : "Sincronizado",
    };

    private void SetState(SyncState s, string? error = null)
    {
        State = s;
        LastError = error;
        StatusChanged?.Invoke();
    }

    public void Start()
    {
        if (!IsLoggedIn) return;
        _timer.Start();
        if (_st.Token != null) _ = SyncNowAsync();
    }

    /// <summary>Hubo cambios locales: sincronizar en un par de segundos.</summary>
    public void RequestSync()
    {
        if (_applying) return;
        _ui.BeginInvoke(() =>
        {
            if (!IsLoggedIn || _st.Token == null) return;
            _debounce.Stop();
            _debounce.Start();
        });
    }

    private ApiClient Api(string? server = null) => new(server ?? _st.Server) { Token = _st.Token };

    // ================================================================== cuenta

    /// <summary>
    /// ¿Es la contraseña de la cuenta? (respaldo para desbloquear Melon si se olvidó la clave maestra).
    /// Se comprueba con el servidor: inicia una sesión aparte y la cierra enseguida. Sin red, lanza ApiException.
    /// </summary>
    public async Task<bool> VerifyAccountPasswordAsync(string password)
    {
        if (!IsLoggedIn || _st.Email == null) return false;
        var api = new ApiClient(_st.Server);
        var pre = await api.CallAsync("prelogin", new { email = _st.Email });
        var keys = await Task.Run(() => VaultCrypto.Derive(password,
            Convert.FromBase64String(pre["salt"]!.GetValue<string>()), pre["iterations"]!.GetValue<int>()));
        try
        {
            var r = await api.CallAsync("login", new { email = _st.Email, auth = keys.Auth, device = Environment.MachineName + " (desbloqueo)" });
            api.Token = r["token"]!.GetValue<string>();
            try { await api.CallAsync("logout"); } catch { }
            return true;
        }
        catch (ApiException ex) when (ex.Code == "bad_credentials") { return false; }
    }

    /// <summary>
    /// Paso 1 del registro: el servidor manda un código de 6 dígitos al mail.
    /// Devuelve false si el servidor es de antes de la confirmación por mail (se registra sin código).
    /// </summary>
    public static async Task<bool> RequestRegisterCodeAsync(string server, string email)
    {
        try
        {
            await new ApiClient(server).CallAsync("register_code", new { email });
            return true;
        }
        catch (ApiException ex) when (ex.Code == "not_found") { return false; }
    }

    /// <summary>Crea la cuenta (con el código del mail, si el servidor lo pide) y sube lo que hay en esta PC.</summary>
    public async Task RegisterAsync(string server, string email, string password, string? code = null)
    {
        var salt = VaultCrypto.NewSalt();
        var keys = await Task.Run(() => VaultCrypto.Derive(password, salt, VaultCrypto.Iterations));
        var vaultKey = VaultCrypto.NewVaultKey();
        var body = new Dictionary<string, object>
        {
            ["email"] = email, ["auth"] = keys.Auth, ["salt"] = Convert.ToBase64String(salt), ["iterations"] = VaultCrypto.Iterations,
            ["wrapped_key"] = VaultCrypto.WrapKey(vaultKey, keys.Kek), ["device"] = Environment.MachineName,
        };
        if (code != null) body["code"] = code;
        var r = await Api(server).CallAsync("register", body);
        _st.Forget();
        _st.Server = server;
        _st.Email = email;
        _st.UserId = r["user_id"]!.GetValue<int>();
        _st.Token = r["token"]!.GetValue<string>();
        _st.VaultKey = vaultKey;
        _st.Save();
        Log.Add(SyncLogKind.Account, $"Cuenta creada: {email}", [$"Servidor: {server}", $"PC: {Environment.MachineName}"]);
        _timer.Start();
        await SyncNowAsync(throwOnError: true);
    }

    /// <summary>
    /// Inicia sesión. <paramref name="askFirstSync"/> se llama si esta PC ya tiene sesiones y la cuenta
    /// también: true = combinar, false = reemplazar las de esta PC, null = cancelar.
    /// <paramref name="askStartOver"/>: la contraseña se reseteó por mail y esta PC no tiene la llave.
    /// </summary>
    public async Task<bool> LoginAsync(string server, string email, string password,
        Func<int, bool?> askFirstSync, Func<bool> askStartOver)
    {
        var api = Api(server);
        api.Token = null;
        var pre = await api.CallAsync("prelogin", new { email });
        var salt = Convert.FromBase64String(pre["salt"]!.GetValue<string>());
        var iterations = pre["iterations"]!.GetValue<int>();
        var keys = await Task.Run(() => VaultCrypto.Derive(password, salt, iterations));
        var r = await api.CallAsync("login", new { email, auth = keys.Auth, device = Environment.MachineName });
        var userId = r["user_id"]!.GetValue<int>();
        api.Token = r["token"]!.GetValue<string>();

        // ¿Es la misma cuenta que esta PC ya tenía? Si no, empezar de cero.
        var sameAccount = userId == _st.UserId && string.Equals(server.TrimEnd('/'), _st.Server.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var cachedKey = sameAccount ? _st.VaultKey : null;
        bool resync = !sameAccount || cachedKey == null;

        byte[] vaultKey;
        var wrapped = r["wrapped_key"]?.GetValue<string>();
        if (wrapped != null)
        {
            try { vaultKey = VaultCrypto.UnwrapKey(wrapped, keys.Kek); }
            catch (CryptographicException) { throw new ApiException(0, "bad_key", "No se pudo descifrar la llave de la cuenta."); }
        }
        else if (cachedKey != null)
        {
            // Se reseteó la contraseña por mail y esta PC todavía tiene la llave: volver a cifrarla.
            vaultKey = cachedKey;
            await api.CallAsync("set_key", new { wrapped_key = VaultCrypto.WrapKey(vaultKey, keys.Kek) });
            Log.Add(SyncLogKind.Account, "Contraseña cambiada por mail: esta PC volvió a cifrar la llave de los datos",
                ["Los datos de la cuenta se conservaron."]);
        }
        else
        {
            if (!askStartOver()) { await TryLogout(api); return false; }
            vaultKey = VaultCrypto.NewVaultKey();
            await api.CallAsync("set_key", new { wrapped_key = VaultCrypto.WrapKey(vaultKey, keys.Kek), wipe = true });
            Log.Add(SyncLogKind.Account, "La cuenta empezó de cero (no había ninguna PC con la llave)",
                ["Se borraron los datos del servidor y se suben los de esta PC."]);
            resync = true;
        }

        if (resync)
        {
            var me = await api.CallAsync("me");
            var remoteItems = me["items"]!.GetValue<int>();
            var localNodes = _store.Root.Descendants().Count();
            if (remoteItems > 0 && localNodes > 0)
            {
                var choice = askFirstSync(remoteItems);
                if (choice == null) { await TryLogout(api); return false; }
                if (choice == false) ReplaceLocalWithEmpty();
                Log.Add(SyncLogKind.Account, choice == false
                    ? "Primera sincronización: se reemplazaron las sesiones de esta PC por las de la cuenta"
                    : "Primera sincronización: se combinaron las sesiones de esta PC con las de la cuenta",
                    choice == false ? ["Copia de respaldo en %APPDATA%\\Melon\\sessions.antes-de-sincronizar-*.json"] : null);
            }
            _st.Forget();
        }

        _st.Server = server;
        _st.Email = email;
        _st.UserId = userId;
        _st.Token = api.Token;
        _st.VaultKey = vaultKey;
        _st.Save();
        Log.Add(SyncLogKind.Account, $"Sesión iniciada: {email}", [$"Servidor: {server}", $"PC: {Environment.MachineName}"]);
        _timer.Start();
        await SyncNowAsync(throwOnError: true);
        return true;
    }

    private static async Task TryLogout(ApiClient api)
    {
        try { await api.CallAsync("logout"); } catch { }
    }

    /// <summary>"Reemplazar": guarda una copia de las sesiones de esta PC y deja el árbol vacío.</summary>
    private void ReplaceLocalWithEmpty()
    {
        var backup = Path.Combine(AppPaths.DataDir, $"sessions.antes-de-sincronizar-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        if (File.Exists(AppPaths.SessionsFile)) File.Copy(AppPaths.SessionsFile, backup, overwrite: true);
        _applying = true;
        try
        {
            _store.Root.Children.Clear();
            _store.Save();
        }
        finally { _applying = false; }
    }

    public async Task LogoutAsync()
    {
        _timer.Stop();
        if (_st.Token != null) await TryLogout(Api());
        Log.Add(SyncLogKind.Account, $"Sesión cerrada: {_st.Email}");
        _st.Forget();
        _st.Save();
        SetState(SyncState.Off);
    }

    public async Task ChangePasswordAsync(string current, string next)
    {
        var api = Api();
        var pre = await api.CallAsync("prelogin", new { email = _st.Email });
        var oldKeys = await Task.Run(() => VaultCrypto.Derive(current,
            Convert.FromBase64String(pre["salt"]!.GetValue<string>()), pre["iterations"]!.GetValue<int>()));
        var salt = VaultCrypto.NewSalt();
        var newKeys = await Task.Run(() => VaultCrypto.Derive(next, salt, VaultCrypto.Iterations));
        var vaultKey = _st.VaultKey ?? throw new ApiException(0, "no_key", "Esta PC no tiene la llave de la cuenta. Cerrá sesión y volvé a entrar.");
        await api.CallAsync("change_password", new
        {
            auth_old = oldKeys.Auth, auth = newKeys.Auth, salt = Convert.ToBase64String(salt),
            iterations = VaultCrypto.Iterations, wrapped_key = VaultCrypto.WrapKey(vaultKey, newKeys.Kek),
        });
        Log.Add(SyncLogKind.Account, "Contraseña de la cuenta cambiada", ["Las otras PCs piden la contraseña nueva al sincronizar."]);
    }

    public static Task ForgotAsync(string server, string email) => new ApiClient(server).CallAsync("forgot", new { email });

    public async Task DeleteAccountAsync(string password)
    {
        var api = Api();
        var pre = await api.CallAsync("prelogin", new { email = _st.Email });
        var keys = await Task.Run(() => VaultCrypto.Derive(password,
            Convert.FromBase64String(pre["salt"]!.GetValue<string>()), pre["iterations"]!.GetValue<int>()));
        await api.CallAsync("delete_account", new { auth = keys.Auth });
        Log.Add(SyncLogKind.Account, $"Cuenta eliminada: {_st.Email}");
        _timer.Stop();
        _st.Forget();
        _st.Save();
        SetState(SyncState.Off);
    }

    // ========================================================== sincronización

    public async Task SyncNowAsync(bool throwOnError = false)
    {
        if (!IsLoggedIn || _st.Token == null) return;
        if (_busy) { _again = true; return; }
        _busy = true;
        SetState(SyncState.Syncing);
        try
        {
            do
            {
                _again = false;
                try { await SyncCoreAsync(); }
                catch (ApiException ex) when (ex.Code == "offline")
                {
                    // Un corte de red suelto (o una conexión que el servidor justo cerró) no se muestra:
                    // se reintenta una vez a los pocos segundos y sólo si vuelve a fallar se informa.
                    await Task.Delay(3000);
                    if (!IsLoggedIn || _st.Token == null) throw;
                    await SyncCoreAsync();
                }
            } while (_again);
            _st.LastSync = DateTime.UtcNow;
            _st.Save();
            SetState(SyncState.Idle);
        }
        catch (ApiException ex) when (ex.Code is "unauthorized" or "key_reset")
        {
            _st.Token = null; // la llave y el estado se conservan para re-entrar sin perder nada
            _st.Save();
            SetState(SyncState.NeedsLogin, ex.Code == "key_reset"
                ? "La contraseña se cambió desde el mail. Iniciá sesión con la nueva."
                : ex.Message);
            Log.Add(SyncLogKind.Error, "Hay que volver a iniciar sesión", [LastError!]);
            if (throwOnError) throw;
        }
        catch (Exception ex)
        {
            SetState(SyncState.Error, ex.Message);
            Log.Add(SyncLogKind.Error, "No se pudo sincronizar", [ex.Message]);
            if (throwOnError) throw;
        }
        finally { _busy = false; }
    }

    private async Task SyncCoreAsync()
    {
        var vaultKey = _st.VaultKey ?? throw new ApiException(0, "no_key", "Falta la llave de la cuenta en esta PC.");
        var snapshot = BuildLocalItems();

        var changes = new List<object>();
        var up = new List<string>();   // para el registro
        var down = new List<string>();
        foreach (var (id, item) in snapshot)
            if (!_st.Synced.TryGetValue(id, out var h) || h != item.Hash)
            {
                changes.Add(new { id, data = VaultCrypto.EncryptItem(id, item.Json, vaultKey), deleted = false });
                up.Add($"↑ {Cap(item.Label)}: {(h == null ? "nueva" : "modificada")}");
            }
        foreach (var id in _st.Synced.Keys.Where(id => !snapshot.ContainsKey(id)).ToList())
        {
            changes.Add(new { id, deleted = true });
            up.Add($"↑ {Cap(_st.Labels.GetValueOrDefault(id, "un elemento"))}: borrada");
        }

        var r = await Api().CallAsync("sync", new { since = _st.Rev, changes });

        // Aplicar lo que devolvió el servidor (estado actual de cada ítem que cambió).
        var current = BuildLocalItems();
        var nodeUpserts = new List<(string id, JsonObject data)>();
        var nodeDeletes = new List<string>();
        var hostUpserts = new List<KeyValuePair<string, KnownHosts.Entry>>();
        var cmdUpserts = new List<(string id, JsonObject data)>();
        var cmdDeletes = new List<string>();
        foreach (var node in r["items"]!.AsArray())
        {
            var id = node!["id"]!.GetValue<string>();
            var localNow = current.GetValueOrDefault(id);
            var localBefore = snapshot.GetValueOrDefault(id);
            // Si se editó en esta PC mientras se sincronizaba, gana lo local (se sube la próxima vez).
            bool editedMeanwhile = localNow?.Hash != localBefore?.Hash;

            if (node["deleted"]!.GetValue<bool>())
            {
                _st.Synced.Remove(id);
                if (localNow != null && !editedMeanwhile && id.StartsWith("n:"))
                {
                    nodeDeletes.Add(id[2..]);
                    down.Add($"↓ {Cap(localNow.Label)}: borrada");
                }
                else if (localNow != null && !editedMeanwhile && id.StartsWith("cmd:"))
                {
                    cmdDeletes.Add(id[4..]);
                    down.Add($"↓ {Cap(localNow.Label)}: borrado");
                }
                continue;
            }
            string json;
            try { json = VaultCrypto.DecryptItem(id, node["data"]!.GetValue<string>(), vaultKey); }
            catch (Exception) { continue; } // ítem corrupto o de otra llave: se ignora
            var hash = Hash(json);
            _st.Synced[id] = hash;
            if (localNow?.Hash == hash || editedMeanwhile) continue;

            var obj = JsonNode.Parse(json) as JsonObject;
            if (obj == null) continue;
            down.Add($"↓ {Cap(LabelOf(id, obj))}: {(localNow == null ? "nueva" : "modificada")}");
            if (id.StartsWith("n:")) nodeUpserts.Add((id[2..], obj));
            else if (id.StartsWith("cmd:")) cmdUpserts.Add((id[4..], obj));
            else if (id.StartsWith("kh:")) hostUpserts.Add(new(obj["key"]!.GetValue<string>(), new KnownHosts.Entry
            {
                KeyType = obj["type"]!.GetValue<string>(),
                Fingerprint = obj["fp"]!.GetValue<string>(),
                Added = obj["added"]?.GetValue<DateTime>() ?? DateTime.UtcNow,
            }));
        }
        _st.Rev = r["rev"]!.GetValue<long>();
        _st.Save();

        if (hostUpserts.Count > 0) KnownHosts.Instance.Merge(hostUpserts);
        if (cmdUpserts.Count > 0 || cmdDeletes.Count > 0)
        {
            _applying = true;
            try { ApplyCommands(cmdUpserts, cmdDeletes); }
            finally { _applying = false; }
        }
        if (nodeUpserts.Count > 0 || nodeDeletes.Count > 0)
        {
            _applying = true;
            try
            {
                ApplyNodes(nodeUpserts, nodeDeletes);
                _store.Save();
            }
            finally { _applying = false; }
            Applied?.Invoke();
        }

        // Nombres de lo sincronizado (para poder decir qué se borró más adelante) y registro.
        var final = BuildLocalItems();
        _st.Labels = _st.Synced.Keys.Where(final.ContainsKey).ToDictionary(id => id, id => final[id].Label);
        _st.Save();
        if (up.Count > 0 || down.Count > 0)
        {
            string Cambios(int n) => n == 1 ? "1 cambio" : $"{n} cambios";
            string Subio(int n) => (n == 1 ? "Se subió " : "Se subieron ") + Cambios(n);
            string Llego(int n) => (n == 1 ? "llegó " : "llegaron ") + Cambios(n) + " de otras PCs";
            var summary = up.Count > 0 && down.Count > 0 ? $"{Subio(up.Count)} y {Llego(down.Count)}"
                : up.Count > 0 ? Subio(up.Count)
                : Cap(Llego(down.Count));
            Log.Add(up.Count > 0 && down.Count > 0 ? SyncLogKind.Both : up.Count > 0 ? SyncLogKind.Up : SyncLogKind.Down,
                summary, up.Concat(down));
        }
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];

    /// <summary>"sesión «web1» (deploy@10.0.0.5)", "carpeta «Clientes»", "clave del host 10.0.0.5".</summary>
    private static string LabelOf(string id, JsonObject d)
    {
        if (id.StartsWith("kh:")) return $"clave del host {d["key"]?.GetValue<string>()}";
        if (id.StartsWith("cmd:")) return $"comando «{d["name"]?.GetValue<string>()}»";
        var name = d["name"]?.GetValue<string>() ?? "";
        if (d["t"]?.GetValue<string>() == "folder") return $"carpeta «{name}»";
        if (d["t"]?.GetValue<string>() == "rdp") return $"escritorio remoto «{name}» ({d["host"]?.GetValue<string>()})";
        if (d["t"]?.GetValue<string>() == "vnc") return $"VNC «{name}» ({d["host"]?.GetValue<string>()})";
        if (d["t"]?.GetValue<string>() == "local") return $"terminal local «{name}»";
        if (d["t"]?.GetValue<string>() == "telnet") return $"Telnet «{name}» ({d["host"]?.GetValue<string>()})";
        if (d["t"]?.GetValue<string>() == "serial") return $"puerto serie «{name}» ({d["host"]?.GetValue<string>()})";
        var user = d["user"]?.GetValue<string>();
        var host = d["host"]?.GetValue<string>();
        return $"sesión «{name}» ({(string.IsNullOrEmpty(user) ? "" : user + "@")}{host})";
    }

    // ------------------------------------------------------------ ítems locales

    private sealed record LocalItem(string Json, string Hash, string Label);

    private Dictionary<string, LocalItem> BuildLocalItems()
    {
        var items = new Dictionary<string, LocalItem>();
        foreach (var n in _store.Root.Descendants())
        {
            var obj = NodeJson(n);
            var json = obj.ToJsonString();
            items["n:" + n.Id] = new LocalItem(json, Hash(json), LabelOf("n:", obj));
        }
        foreach (var c in CommandStore.Main.Items)
        {
            var obj = new JsonObject { ["name"] = c.Name, ["group"] = c.Group, ["text"] = c.Text, ["enter"] = c.Enter };
            var json = obj.ToJsonString();
            items["cmd:" + c.Id] = new LocalItem(json, Hash(json), LabelOf("cmd:", obj));
        }
        foreach (var (key, e) in KnownHosts.Instance.Snapshot())
        {
            var obj = new JsonObject { ["key"] = key, ["type"] = e.KeyType, ["fp"] = e.Fingerprint, ["added"] = e.Added };
            var json = obj.ToJsonString();
            var id = "kh:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToLowerInvariant())))[..32].ToLowerInvariant();
            items[id] = new LocalItem(json, Hash(json), LabelOf(id, obj));
        }
        return items;
    }

    private JsonObject NodeJson(SessionNode n)
    {
        var parent = n.Parent == null || n.Parent == _store.Root ? null : n.Parent.Id;
        if (n.IsFolder)
        {
            var f = new JsonObject { ["t"] = "folder", ["name"] = n.Name, ["parent"] = parent };
            if (n.Color != null) f["color"] = n.Color;
            return f;
        }
        var o = new JsonObject
        {
            ["t"] = KindName(n.Kind),
            ["name"] = n.Name,
            ["parent"] = parent,
            ["host"] = n.Host,
            ["port"] = n.Port,
            ["user"] = n.Username,
            // La forma de entrar (contraseña o clave), la clave y su passphrase son de cada PC: no se
            // sincronizan. Cada PC tiene su propia clave (la privada nunca sale de la PC que la creó).
            ["password"] = Secret.Unprotect(n.ProtectedPassword),
            ["notes"] = n.Notes,
        };
        // Sólo si hay: así las sesiones de antes no cambian de hash (y no se vuelven a subir todas).
        if (n.Color != null) o["color"] = n.Color;
        if (n.JumpId != null) o["jump"] = n.JumpId;
        if (n.Tunnels is { Count: > 0 }) o["tunnels"] = System.Text.Json.JsonSerializer.SerializeToNode(n.Tunnels, TunnelJson);
        if (n.IsRdp) o["rdp"] = System.Text.Json.JsonSerializer.SerializeToNode(n.Rdp ?? new RdpOptions(), TunnelJson);
        if (n.IsVnc) o["vnc"] = System.Text.Json.JsonSerializer.SerializeToNode(n.Vnc ?? new VncOptions(), TunnelJson);
        if (n.IsTerm) o["term"] = System.Text.Json.JsonSerializer.SerializeToNode(n.Term ?? new TermOptions(), TunnelJson);
        return o;
    }

    /// <summary>Nombre del tipo en la sync. Las versiones anteriores a la 1.10 no conocen local/telnet/serial: las leen como SSH.</summary>
    private static string KindName(NodeKind k) => k switch
    {
        NodeKind.Rdp => "rdp", NodeKind.Vnc => "vnc", NodeKind.Local => "local", NodeKind.Telnet => "telnet", NodeKind.Serial => "serial", _ => "ssh",
    };

    private static NodeKind KindOf(string? t) => t switch
    {
        "rdp" => NodeKind.Rdp, "vnc" => NodeKind.Vnc, "local" => NodeKind.Local, "telnet" => NodeKind.Telnet, "serial" => NodeKind.Serial, _ => NodeKind.Ssh,
    };

    private static TermOptions ReadTerm(JsonNode? n)
    {
        if (n is not JsonObject) return new TermOptions();
        try { return System.Text.Json.JsonSerializer.Deserialize<TermOptions>(n, TunnelJson) ?? new TermOptions(); }
        catch { return new TermOptions(); }
    }

    private static VncOptions ReadVnc(JsonNode? n)
    {
        if (n is not JsonObject) return new VncOptions();
        try { return System.Text.Json.JsonSerializer.Deserialize<VncOptions>(n, TunnelJson) ?? new VncOptions(); }
        catch { return new VncOptions(); }
    }

    private static RdpOptions ReadRdp(JsonNode? n)
    {
        if (n is not JsonObject) return new RdpOptions();
        try { return System.Text.Json.JsonSerializer.Deserialize<RdpOptions>(n, TunnelJson) ?? new RdpOptions(); }
        catch { return new RdpOptions(); } // formato de una versión futura: no romper la sync
    }

    private static readonly System.Text.Json.JsonSerializerOptions TunnelJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private static List<TunnelSpec>? ReadTunnels(JsonNode? n)
    {
        if (n is not JsonArray) return null;
        try
        {
            var list = System.Text.Json.JsonSerializer.Deserialize<List<TunnelSpec>>(n, TunnelJson);
            return list is { Count: > 0 } ? list : null;
        }
        catch { return null; } // formato de una versión futura: no romper la sync
    }

    private static string Hash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>~\.ssh\id (como lo mandan las versiones anteriores a la 1.10.1) → C:\Users\x\.ssh\id.</summary>
    private static string? LocalPath(string? p) => p != null && p.StartsWith("~\\") ? Home + p[1..] : p;

    // -------------------------------------------------- aplicar cambios al árbol

    private void ApplyNodes(List<(string id, JsonObject data)> upserts, List<string> deletes)
    {
        var root = _store.Root;
        var map = root.Descendants().ToDictionary(n => n.Id);

        // 1) crear o actualizar (sin ubicar todavía: el padre puede venir en el mismo lote)
        var parents = new List<(SessionNode node, string? parentId)>();
        foreach (var (id, d) in upserts)
        {
            var isFolder = d["t"]?.GetValue<string>() == "folder";
            var isNew = !map.TryGetValue(id, out var node);
            if (node == null)
            {
                node = isFolder ? SessionNode.NewFolder("") : SessionNode.NewSsh();
                node.Id = id;
                map[id] = node;
            }
            var oldName = node.Name;
            node.Name = d["name"]?.GetValue<string>() ?? "";
            node.Color = d["color"]?.GetValue<string>();
            if (!isFolder)
            {
                node.Kind = KindOf(d["t"]?.GetValue<string>());
                node.Rdp = node.IsRdp ? ReadRdp(d["rdp"]) : null;
                node.Vnc = node.IsVnc ? ReadVnc(d["vnc"]) : null;
                node.Term = node.IsTerm ? ReadTerm(d["term"]) : null;
                node.Host = d["host"]?.GetValue<string>() ?? "";
                node.Port = d["port"]?.GetValue<int>() ?? node.DefaultPort;
                node.Username = d["user"]?.GetValue<string>() ?? "";
                node.ProtectedPassword = Secret.Protect(d["password"]?.GetValue<string>());
                // Clave: es de cada PC y no se pisa. Sólo una sesión nueva que llega de una versión anterior
                // (que todavía manda la ruta) adopta la clave, y únicamente si ese archivo existe en esta PC.
                if (isNew)
                {
                    var keyFile = LocalPath(d["keyFile"]?.GetValue<string>());
                    if (d["auth"]?.GetValue<string>() == nameof(SshAuth.PrivateKey) && keyFile != null && File.Exists(keyFile))
                    {
                        node.Auth = SshAuth.PrivateKey;
                        node.KeyFile = keyFile;
                        node.ProtectedPassphrase = Secret.Protect(d["passphrase"]?.GetValue<string>());
                    }
                    else node.Auth = SshAuth.Password;
                }
                node.Notes = d["notes"]?.GetValue<string>();
                node.JumpId = d["jump"]?.GetValue<string>();
                node.Tunnels = ReadTunnels(d["tunnels"]);
            }
            node.Refresh();
            parents.Add((node, d["parent"]?.GetValue<string>()));
            if (node.Parent != null && oldName != node.Name) SessionStore.Resort(node);
        }

        // 2) ubicar en su carpeta. Varias pasadas: una carpeta nueva del mismo lote tiene que estar
        //    ubicada antes que sus hijos. Si la carpeta no existe o formaría un ciclo, va a la raíz.
        var pending = parents;
        for (int pass = 0; pending.Count > 0; pass++)
        {
            var next = new List<(SessionNode node, string? parentId)>();
            foreach (var (node, parentId) in pending)
            {
                SessionNode target = root;
                if (parentId != null && map.TryGetValue(parentId, out var p) && p.IsFolder && p != node && !node.IsAncestorOf(p))
                {
                    if (IsAttached(p, root)) target = p;
                    else if (pass < 50) { next.Add((node, parentId)); continue; } // esperar a que se ubique la carpeta
                }
                if (node.Parent == target) continue;
                node.Parent?.Children.Remove(node);
                SessionStore.InsertSorted(target, node);
            }
            if (next.Count == pending.Count && pass >= 50) break;
            pending = next;
        }

        // 3) borrar (los hijos que no se borran suben un nivel)
        var deleting = deletes.ToHashSet();
        foreach (var id in deletes)
        {
            if (!map.TryGetValue(id, out var node) || node.Parent == null) continue;
            var parent = node.Parent;
            foreach (var child in node.Children.Where(c => !deleting.Contains(c.Id)).ToList())
            {
                node.Children.Remove(child);
                SessionStore.InsertSorted(parent, child);
            }
            parent.Children.Remove(node);
            node.Parent = null;
        }
    }

    private static void ApplyCommands(List<(string id, JsonObject data)> upserts, List<string> deletes)
    {
        var store = CommandStore.Main;
        foreach (var (id, d) in upserts)
        {
            var c = store.Items.FirstOrDefault(x => x.Id == id);
            if (c == null) { c = new SavedCommand { Id = id }; store.Items.Add(c); }
            c.Name = d["name"]?.GetValue<string>() ?? "";
            c.Group = d["group"]?.GetValue<string>() ?? "";
            c.Text = d["text"]?.GetValue<string>() ?? "";
            c.Enter = d["enter"]?.GetValue<bool>() ?? true;
        }
        store.Items.RemoveAll(c => deletes.Contains(c.Id));
        store.Save();
    }

    private static bool IsAttached(SessionNode n, SessionNode root)
    {
        for (var p = n; p != null; p = p.Parent) if (p == root) return true;
        return false;
    }
}
