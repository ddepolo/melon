// Prueba de sincronización: cada ejecución es una "PC" (MELON_DATA_DIR distinto) y hace un paso.
//   dotnet run --project tests/Melon.SyncTests -- <paso> <servidor> <mail> <contraseña> [contraseña nueva]
using System.IO;
using System.Windows.Threading;
using Melon.Models;
using Melon.Services;
using Melon.Sync;

var (step, server, email, pass) = (args[0], args[1], args[2], args[3]);
var newPass = args.Length > 4 ? args[4] : null;
int fails = 0;
void Check(string what, bool ok) { Console.WriteLine((ok ? "  ok    " : "  FALLA ") + what); if (!ok) fails++; }

var store = new SessionStore();
store.Load();
var sync = new SyncService(store, Dispatcher.CurrentDispatcher);
var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
SessionNode? Find(string name) => store.Root.Descendants().FirstOrDefault(n => n.Name == name);
string Where(SessionNode n) => n.Parent == store.Root ? "/" : n.Parent!.Name;

switch (step)
{
    case "pc1-register":
    {
        var f = SessionNode.NewFolder("Clientes"); SessionStore.InsertSorted(store.Root, f);
        var inner = SessionNode.NewFolder("Interno"); SessionStore.InsertSorted(f, inner);
        var web = SessionNode.NewSsh(); web.Name = "web1"; web.Host = "10.0.0.5"; web.Username = "deploy";
        web.ProtectedPassword = Secret.Protect("secreto1"); SessionStore.InsertSorted(f, web);
        var db = SessionNode.NewSsh(); db.Name = "db"; db.Host = "10.0.0.6"; db.Port = 2222; db.Auth = SshAuth.PrivateKey;
        db.KeyFile = Path.Combine(home, ".ssh", "id_ed25519"); db.ProtectedPassphrase = Secret.Protect("frase");
        SessionStore.InsertSorted(inner, db);
        var vnc = SessionNode.NewVnc(); vnc.Name = "pantalla"; vnc.Host = "10.0.0.8"; vnc.Port = 5901;
        vnc.ProtectedPassword = Secret.Protect("vnc1"); vnc.Vnc!.ViewOnly = true; vnc.Vnc.Scale = VncScale.Remote;
        SessionStore.InsertSorted(store.Root, vnc);
        f.Color = "#E5484D"; // Clientes en rojo: lo heredan sus sesiones
        store.Save();
        CommandStore.Main.Items.Add(new SavedCommand { Name = "Reiniciar nginx", Group = "Web", Text = "sudo systemctl restart nginx" });
        CommandStore.Main.Items.Add(new SavedCommand { Name = "Log", Text = "tail -n {{líneas:100}} -f /var/log/syslog", Enter = false });
        CommandStore.Main.Save();
        KnownHosts.Instance.Trust("10.0.0.5", 22, "ssh-ed25519", "SHA256:abc");
        // confirmar el mail: el servidor de prueba escribe los mails en un archivo en vez de mandarlos
        var supported = await SyncService.RequestRegisterCodeAsync(server, email);
        var mailLog = Environment.GetEnvironmentVariable("MELON_TEST_MAIL") ?? Path.Combine(Path.GetTempPath(), "melon-test-mail.txt");
        var codes = System.Text.RegularExpressions.Regex.Matches(File.Exists(mailLog) ? File.ReadAllText(mailLog) : "",
            "To: " + System.Text.RegularExpressions.Regex.Escape(email) + "\nSubject: Melon: tu código es (\\d{6})");
        var code = codes.Count > 0 ? codes[^1].Groups[1].Value : null;
        Check("el servidor manda el código al mail", supported && code != null);
        try { await sync.RegisterAsync(server, email, pass, "000000" == code ? "111111" : "000000"); Check("con un código incorrecto no crea la cuenta", false); }
        catch (ApiException ex) { Check("con un código incorrecto no crea la cuenta", ex.Code == "bad_code" && !sync.IsLoggedIn); }
        await sync.RegisterAsync(server, email, pass, code);
        Check("registro y primera subida", sync.State == SyncState.Idle);
        break;
    }
    case "pc2-login":
    {
        var mine = SessionNode.NewSsh(); mine.Name = "local-pc2"; mine.Host = "192.168.1.9";
        SessionStore.InsertSorted(store.Root, mine); store.Save();
        int asked = 0;
        var ok = await sync.LoginAsync(server, email, pass, n => { asked = n; return true; }, () => false);
        Check("login", ok && sync.State == SyncState.Idle);
        Check($"preguntó cómo combinar ({asked} ítems en la cuenta)", asked > 0);
        var web = Find("web1");
        Check("llegó web1 dentro de Clientes", web != null && Where(web) == "Clientes");
        Check("con su contraseña descifrable", Secret.Unprotect(web?.ProtectedPassword) == "secreto1");
        var db = Find("db");
        Check("llegó db dentro de Interno, puerto 2222", db != null && Where(db) == "Interno" && db.Port == 2222);
        Check("la clave de la otra PC no viaja (entra con contraseña)", db?.Auth == SshAuth.Password && db.KeyFile == null);
        Check("la passphrase tampoco", db?.ProtectedPassphrase == null);
        Check("llegó la sesión VNC con su contraseña y opciones", Find("pantalla") is { IsVnc: true, Port: 5901, Vnc: { ViewOnly: true, Scale: VncScale.Remote } } p
            && Secret.Unprotect(p.ProtectedPassword) == "vnc1");
        Check("llegó la clave de host conocida", KnownHosts.Instance.Check("10.0.0.5", 22, "ssh-ed25519", "SHA256:abc", out _) == HostKeyStatus.Match);
        Check("se conservó la sesión propia de esta PC", Find("local-pc2") != null);
        Check("llegó el color de la carpeta y lo heredan sus sesiones", Find("Clientes")?.Color == "#E5484D" && web?.EffectiveColor == "#E5484D" && Find("pantalla")?.EffectiveColor == null);
        var cmds = CommandStore.Main.Items;
        Check("llegaron los comandos guardados", cmds.Count == 2 && cmds.Any(c => c is { Name: "Reiniciar nginx", Group: "Web", Text: "sudo systemctl restart nginx", Enter: true })
            && cmds.Any(c => c is { Name: "Log", Enter: false } && c.Text.Contains("{{líneas:100}}")));
        cmds.First(c => c.Name == "Reiniciar nginx").Text = "sudo systemctl reload nginx";
        cmds.RemoveAll(c => c.Name == "Log");
        cmds.Add(new SavedCommand { Name = "Espacio", Text = "df -h" });
        CommandStore.Main.Save();
        Find("pantalla")!.Color = "#6CC160";

        // Cambios en PC2
        web!.Name = "web1-renombrada"; SessionStore.Resort(web);
        db!.Parent!.Children.Remove(db); SessionStore.InsertSorted(store.Root, db);
        db.Auth = SshAuth.PrivateKey; db.KeyFile = Path.Combine(home, ".ssh", "id_pc2"); // la clave propia de PC2
        var interno = Find("Interno")!; interno.Parent!.Children.Remove(interno);
        store.Save();
        await sync.SyncNowAsync(throwOnError: true);
        Check("PC2 sube sus cambios", sync.State == SyncState.Idle);
        break;
    }
    case "pc1-check":
    {
        await sync.SyncNowAsync(throwOnError: true);
        Check("renombrado aplicado", Find("web1-renombrada") != null && Find("web1") == null);
        Check("db movida a la raíz", Find("db") is { } d && Where(d) == "/");
        Check("db sigue con la clave de esta PC (no la de PC2)", Find("db") is { } k && k.Auth == SshAuth.PrivateKey
            && k.KeyFile == Path.Combine(home, ".ssh", "id_ed25519") && Secret.Unprotect(k.ProtectedPassphrase) == "frase");
        Check("carpeta Interno borrada", Find("Interno") == null);
        Check("llegó local-pc2", Find("local-pc2") != null);
        Check("total de nodos = 5", store.Root.Descendants().Count() == 5);
        Check("llegó el color nuevo de una sesión", Find("pantalla")?.Color == "#6CC160");
        var c1 = CommandStore.Main.Items;
        Check("comandos: editado, borrado y nuevo", c1.Count == 2 && c1.Any(c => c.Text == "sudo systemctl reload nginx") && c1.Any(c => c.Name == "Espacio") && c1.All(c => c.Name != "Log"));
        break;
    }
    case "change-password":
        await sync.ChangePasswordAsync(pass, newPass!);
        await sync.SyncNowAsync(throwOnError: true);
        Check("cambio de contraseña; esta PC sigue sincronizando", sync.State == SyncState.Idle);
        break;
    case "expect-needs-login":
        await sync.SyncNowAsync();
        Check("pide iniciar sesión de nuevo", sync.State == SyncState.NeedsLogin);
        break;
    case "relogin":
    {
        bool askedStart = false;
        var ok = await sync.LoginAsync(server, email, pass, _ => true, () => { askedStart = true; return false; });
        Check("vuelve a entrar con la contraseña nueva", ok && sync.State == SyncState.Idle);
        Check("no hizo falta empezar de cero", !askedStart);
        Check("los datos siguen (4 nodos)", store.Root.Descendants().Count() == 4);
        break;
    }
    case "forgot":
        await SyncService.ForgotAsync(server, email);
        Check("pedido de recuperación enviado", true);
        break;
    case "fresh-login":
    {
        var ok = await sync.LoginAsync(server, email, pass, _ => true, () => false);
        Check("PC nueva entra", ok && sync.State == SyncState.Idle);
        Check("y recibe los 4 nodos", store.Root.Descendants().Count() == 4);
        Check("contraseña de web1-renombrada", Secret.Unprotect(Find("web1-renombrada")?.ProtectedPassword) == "secreto1");
        break;
    }
    default:
        Console.WriteLine("paso desconocido: " + step);
        return 2;
}
return fails == 0 ? 0 : 1;
