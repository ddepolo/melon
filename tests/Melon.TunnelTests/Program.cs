// Prueba de saltos por bastión y túneles contra servidores SSH de prueba (FxSsh) en 127.0.0.1.
//
//   dotnet run --project tests/Melon.TunnelTests            → corre las pruebas
//   dotnet run --project tests/Melon.TunnelTests -- serve   → deja los servidores andando y arma una
//                                                             carpeta de datos para abrir Melon a mano
//
// "bastion" se alcanza directo. "interno.test" NO existe para esta PC: sólo el bastión sabe llegar
// (así se prueba que el nombre se resuelve del otro lado del salto). "echo.test" es un servicio de eco
// que sólo conoce el servidor interno (hace de base de datos).
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Threading;
using FxSsh;
using FxSsh.Services;

var serve = args.Contains("serve");
var dataDir = Path.Combine(Path.GetTempPath(), "melon-tunnel-test-" + (serve ? "serve" : Guid.NewGuid().ToString("N")[..8]));
if (Directory.Exists(dataDir) && serve) Directory.Delete(dataDir, true);
Directory.CreateDirectory(dataDir);
// antes de tocar cualquier clase de Melon: que use esta carpeta y no los datos reales
Environment.SetEnvironmentVariable("MELON_DATA_DIR", dataDir);

int exit = 0;
var thread = new Thread(() =>
{
    var d = Dispatcher.CurrentDispatcher;
    d.InvokeAsync(async () =>
    {
        try { exit = await Tests.Run(serve, dataDir); }
        catch (Exception ex) { Console.WriteLine("FALLÓ: " + ex); exit = 1; }
        finally { d.InvokeShutdown(); }
    });
    Dispatcher.Run();
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
return exit;

static class Tests
{
    const string User = "melon";
    const string Pass = "secreto";
    static int _fails;

    public static async Task<int> Run(bool serve, string dataDir)
    {
        var echo = EchoServer.Start();
        var names = new Dictionary<string, int>();   // lo que resuelve cada servidor de prueba
        var bastion = new TestServer("bastion", names);
        var interno = new TestServer("interno", names);
        names["interno.test"] = interno.Port;
        names["echo.test"] = echo;
        Console.WriteLine($"bastion 127.0.0.1:{bastion.Port} · interno.test (sólo vía bastión) :{interno.Port} · echo.test :{echo}");

        // claves de host: se aceptan de antemano (si no, Melon preguntaría con un cartel)
        Trust("127.0.0.1", bastion.Port, bastion.Port);
        Trust("interno.test", interno.Port, interno.Port);

        var store = new Melon.Services.SessionStore();
        var a = Melon.Models.SessionNode.NewSsh();
        a.Name = "Bastión"; a.Host = "127.0.0.1"; a.Port = bastion.Port; a.Username = User;
        a.ProtectedPassword = Melon.Services.Secret.Protect(Pass);
        var b = Melon.Models.SessionNode.NewSsh();
        b.Name = "Interno"; b.Host = "interno.test"; b.Port = interno.Port; b.Username = User;
        b.ProtectedPassword = Melon.Services.Secret.Protect(Pass);
        b.JumpId = a.Id;
        int lp = FreePort(), dp = FreePort(), rp = FreePort();
        var local = new Melon.Models.TunnelSpec { Name = "Base de datos", Kind = Melon.Models.TunnelKind.Local, BindPort = lp, DestHost = "echo.test", DestPort = echo };
        var socks = new Melon.Models.TunnelSpec { Kind = Melon.Models.TunnelKind.Dynamic, BindPort = dp };
        var remote = new Melon.Models.TunnelSpec { Name = "Hacia mi PC", Kind = Melon.Models.TunnelKind.Remote, BindHost = "localhost", BindPort = rp, DestHost = "localhost", DestPort = echo };
        var busy = new Melon.Models.TunnelSpec { Name = "Puerto ocupado", Kind = Melon.Models.TunnelKind.Local, BindPort = echo, DestHost = "echo.test", DestPort = echo };
        b.Tunnels = [local, socks, remote, busy];
        Melon.Services.SessionStore.InsertSorted(store.Root, a);
        Melon.Services.SessionStore.InsertSorted(store.Root, b);
        store.Save();
        Melon.Services.SessionStore.Main = store;

        // Atajo para depurar: sólo las pruebas de resaltado.
        if (Environment.GetEnvironmentVariable("MELON_ONLY_HL") is { Length: > 0 })
        {
            if (System.Windows.Application.Current == null)
            {
                var happ = new Melon.App();
                happ.InitializeComponent();
                happ.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            }
            await HighlightTests();
            await ColorsAndCommandsTests(dataDir);
            bastion.Stop(); interno.Stop();
            Console.WriteLine(_fails == 0 ? "\nTODO OK" : $"\n{_fails} FALLA(S)");
            return _fails == 0 ? 0 : 1;
        }

        // Atajo para depurar: sólo las pruebas de VNC.
        if (Environment.GetEnvironmentVariable("MELON_ONLY_VNC") is { Length: > 0 })
        {
            if (System.Windows.Application.Current == null)
            {
                var vapp = new Melon.App();
                vapp.InitializeComponent();
                vapp.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            }
            await VncTests(store, a, bastion, names, dataDir);
            bastion.Stop(); interno.Stop();
            Console.WriteLine(_fails == 0 ? "\nTODO OK" : $"\n{_fails} FALLA(S)");
            return _fails == 0 ? 0 : 1;
        }

        if (Environment.GetEnvironmentVariable("MELON_SHOTS") is { Length: > 0 } shots)
        {
            // capturas del editor de sesión con los estilos reales de Melon
            Console.WriteLine("shots: creando app");
            var app = new Melon.App();
            app.InitializeComponent();
            app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            void CaptureNext(string file, Action<System.Windows.Window>? before = null, double delay = 1.5)
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    if (before != null) { before(System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().Last(x => x.GetType().Namespace == "Melon.Dialogs" || x.Title == "Falta la clave en esta PC" || x.Title.Contains("resaltado"))); before = null; t.Start(); return; }
                    Console.WriteLine("shots: tick, ventanas=" + System.Windows.Application.Current.Windows.Count);
                    var w = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().Last(x => x.GetType().Namespace == "Melon.Dialogs" || x.Title == "Falta la clave en esta PC" || x.Title.Contains("resaltado"));
                    Console.WriteLine("shots: " + w.GetType().Name + " " + w.ActualWidth + "x" + w.ActualHeight);
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bmp.Render(w);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using (var fs = File.Create(Path.Combine(shots, file))) enc.Save(fs);
                    w.Close();
                };
                t.Start();
            }
            CaptureNext("tun_session_dialog.png");
            Melon.Dialogs.SessionDialog.Edit(null!, b, "Editar sesión");
            CaptureNext("tun_new_tunnel.png");
            Melon.Dialogs.TunnelDialog.Create(null!, [a, b], b);
            var rdpShot = Melon.Models.SessionNode.NewRdp();
            rdpShot.Name = "PC de la oficina"; rdpShot.Host = "192.0.2.20"; rdpShot.Username = @"EMPRESA\usuario"; rdpShot.JumpId = a.Id;
            CaptureNext("rdp_session_dialog.png");
            Melon.Dialogs.RdpSessionDialog.Edit(null!, rdpShot, "Editar sesión");
            CaptureNext("term_serial.png");
            Melon.Dialogs.TermSessionDialog.Edit(null!, Melon.Models.SessionNode.NewSerial(), "Nueva sesión de puerto serie");
            CaptureNext("term_local.png");
            Melon.Dialogs.TermSessionDialog.Edit(null!, Melon.Models.SessionNode.NewLocal(), "Nueva terminal local");
            var mk = Melon.Models.SessionNode.NewSsh(); mk.Name = "web1"; mk.Auth = Melon.Models.SshAuth.PrivateKey; mk.KeyFile = @"C:\Users\usuario\.ssh\id_ed25519_2";
            CaptureNext("vnc_session_dialog.png");
            var vncShot = Melon.Models.SessionNode.NewVnc();
            vncShot.Name = "Servidor Linux"; vncShot.Host = "192.0.2.10"; vncShot.Port = 5901; vncShot.JumpId = a.Id;
            Melon.Dialogs.VncSessionDialog.Edit(null!, vncShot, "Editar sesión VNC");
            CaptureNext("missing_key.png");
            Check("falta la clave: cancelar no cambia la sesión", !Melon.Dialogs.MissingKeyDialog.Resolve(null, mk) && mk.Auth == Melon.Models.SshAuth.PrivateKey);
            Melon.Services.AppSettings.Current.LockEnabled = true;
            Melon.Services.AppSettings.Current.LockPasswordHash = Melon.Services.AppLock.HashPassword("x");
            CaptureNext("options_lock.png", delay: 2.5);
            Melon.Dialogs.OptionsDialog.Show(null!, new Melon.Services.HistoryStore(), () => { });
            Melon.Services.AppSettings.Current.LockEnabled = false;
            CaptureNext("options_highlight.png", w =>
            {
                T<System.Windows.Controls.ListBox>(w, "Nav").SelectedIndex = 1;
                w.UpdateLayout();
                T<System.Windows.Controls.CheckBox>(w, "HlEnabled").BringIntoView(new System.Windows.Rect(0, 0, 10, 330));
            }, delay: 2.5);
            Melon.Dialogs.OptionsDialog.Show(null!, new Melon.Services.HistoryStore(), () => { });
            CaptureNext("highlight_rule.png");
            Melon.Dialogs.HighlightRuleDialog.Edit(null!, Melon.Models.HighlightRule.Defaults()[0]);
            CaptureNext("account_code.png", w =>
            {
                T<System.Windows.Controls.RadioButton>(w, "ModeRegister").IsChecked = true;
                T<System.Windows.Controls.TextBox>(w, "EmailBox").Text = "nuevo@ejemplo.com";
                T<System.Windows.Controls.StackPanel>(w, "CodeRow").Visibility = System.Windows.Visibility.Visible;
                T<System.Windows.Controls.TextBox>(w, "CodeBox").Text = "48";
                T<System.Windows.Controls.TextBlock>(w, "CodeHint").Text = "Te lo mandamos a nuevo@ejemplo.com. Vence en 15 minutos; si no llega, revisá el correo no deseado. Si el mail ya tenía cuenta, en vez del código te llega un aviso: iniciá sesión.";
                T<System.Windows.Controls.Button>(w, "SubmitButton").Content = "Confirmar y crear cuenta";
            });
            Melon.Dialogs.AccountDialog.Show(null!, new Melon.Sync.SyncService(store, System.Windows.Threading.Dispatcher.CurrentDispatcher));
            CaptureNext("key_setup_dialog.png");
            Melon.Dialogs.KeySetupDialog.Run(null!, b, new Melon.Ssh.SshConnectParams { Host = "127.0.0.1", Username = User, Password = Pass }, _ => true);
            CaptureNext("version_dialog.png");
            Melon.Dialogs.UpdateDialog.Show(null!, null, () => 0, () => { });
            CaptureNext("import_mremoteng.png", w => ((System.Windows.Controls.RadioButton)w.FindName("FromMremote")).IsChecked = true);
            Melon.Dialogs.ImportDialog.Ask(null!, _ => false);
            return 0;
        }

        if (serve)
        {
            var stop = Path.Combine(dataDir, "stop");
            Console.WriteLine($"\nServidores andando. Abrí Melon con esta carpeta de datos:\n  $env:MELON_DATA_DIR = \"{dataDir}\"" +
                              $"\nPara terminar, crear el archivo {stop} (si no, se apagan a los 30 min).");
            for (int i = 0; i < 30 * 60 * 4 && !File.Exists(stop); i++) await Task.Delay(250);
            return 0;
        }

        var d = Dispatcher.CurrentDispatcher;
        Func<System.Windows.Window?> noOwner = () => null;

        // ---- 1) guardar y leer de nuevo: el salto y los túneles sobreviven
        var reread = new Melon.Services.SessionStore();
        reread.Load();
        var rb = reread.Root.Descendants().First(n => n.Name == "Interno");
        Check("sessions.json conserva el salto", rb.JumpId == a.Id);
        Check("sessions.json conserva los 4 túneles", rb.Tunnels?.Count == 4 && rb.Tunnels.Any(t => t.SameAs(local) && t.Name == local.Name && t.Start == local.Start));
        var json = File.ReadAllText(Path.Combine(dataDir, "sessions.json"));
        Check("una sesión sin túneles no escribe \"Tunnels\"", !System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("Root").GetProperty("Children").EnumerateArray().First(n => n.GetProperty("Name").GetString() == "Bastión").TryGetProperty("Tunnels", out _));
        Check("no se guardan textos calculados", !json.Contains("Summary") && !json.Contains("DisplayName"));

        // ---- 2) ciclo de saltos
        var c1 = Melon.Models.SessionNode.NewSsh(); var c2 = Melon.Models.SessionNode.NewSsh();
        c1.Name = "c1"; c2.Name = "c2"; c1.JumpId = c2.Id; c2.JumpId = c1.Id;
        Melon.Services.SessionStore.InsertSorted(store.Root, c1); Melon.Services.SessionStore.InsertSorted(store.Root, c2);
        Check("detecta un ciclo de saltos", Throws(() => Melon.Ssh.JumpChain.Resolve(c1)).Contains("ciclo"));
        c2.JumpId = "no-existe";
        Check("avisa si la sesión de salto no existe", Throws(() => Melon.Ssh.JumpChain.Resolve(c2)).Contains("ya no existe"));
        store.Root.Children.Remove(c1); store.Root.Children.Remove(c2);

        // ---- 3) salto: conectar a interno.test pasando por el bastión y ejecutar un comando
        var creds = Melon.Ssh.DialogCredentials.Create(d, noOwner);
        using (var chain = await Melon.Ssh.JumpChain.OpenAsync(b, creds, d, noOwner))
        {
            var (client, _) = await Melon.Ssh.JumpChain.ConnectClientAsync(b, chain.Host, chain.Port, creds, d, noOwner, default);
            using (client)
            {
                var r = client.RunCommand("hostname");
                Check("salto: el comando corre en el servidor interno", r.Result.Trim() == "interno", r.Result.Trim());
            }
            Check("salto: el bastión abrió el canal hacia interno.test", bastion.Opened.Contains($"interno.test:{interno.Port}"));
        }

        // ---- 4) túneles
        var sessionsBefore = interno.Sessions;
        var mgr = Melon.Ssh.TunnelManager.Instance;
        mgr.Attach(store, d, noOwner);
        Check("la lista tiene los 4 túneles", mgr.Entries.Count == 4);
        var eLocal = mgr.Entries.First(e => e.Spec.Id == local.Id);
        var eSocks = mgr.Entries.First(e => e.Spec.Id == socks.Id);
        var eRemote = mgr.Entries.First(e => e.Spec.Id == remote.Id);
        var eBusy = mgr.Entries.First(e => e.Spec.Id == busy.Id);

        await mgr.StartAsync(eLocal);
        Check("local: activo", eLocal.State == Melon.Ssh.TunnelState.Active, eLocal.StateText);
        Check("local: localhost:" + lp + " → echo.test (resuelto por el interno)", await EchoVia(lp, "hola-local"));
        await Task.Delay(200);
        Check("local: cuenta la conexión", eLocal.Connections == 1, eLocal.StateText);

        await mgr.StartAsync(eSocks);
        Check("SOCKS: activo", eSocks.State == Melon.Ssh.TunnelState.Active, eSocks.StateText);
        Check("SOCKS5 con nombre (echo.test) → eco", await Socks5Echo(dp, "echo.test", echo, "hola-socks"));

        await mgr.StartAsync(eRemote);
        Check("remoto: activo", eRemote.State == Melon.Ssh.TunnelState.Active, eRemote.StateText);
        // FxSsh acepta la conexión en el puerto remoto y le abre el canal a Melon, pero no reenvía los datos
        // (pasa lo mismo con SSH.NET solo, sin Melon): acá se prueba hasta que Melon llega al destino.
        var accBefore = EchoServer.Accepted;
        Check("remoto: el servidor escucha en su puerto", !await Refused(rp));
        await WaitFor(() => EchoServer.Accepted > accBefore, 5);
        Check("remoto: la conexión llega al destino en esta PC", EchoServer.Accepted > accBefore);
        await WaitFor(() => eRemote.Connections >= 1, 5); // el contador se actualiza un instante después de aceptar
        Check("remoto: cuenta la conexión", eRemote.Connections >= 1, eRemote.StateText);

        await mgr.StartAsync(eBusy);
        Check("puerto ocupado: error claro", eBusy.State == Melon.Ssh.TunnelState.Error && eBusy.StateText.Contains("ya está en uso"), eBusy.StateText);
        Check("puerto ocupado: no tira abajo los demás", eLocal.State == Melon.Ssh.TunnelState.Active && await EchoVia(lp, "sigue"));
        Check("una sola conexión para los túneles de la sesión (más el salto)", interno.Sessions - sessionsBefore == 1, $"conexiones nuevas al interno: {interno.Sessions - sessionsBefore}");

        // ---- 5) editar el túnel prendido: se rearma con el puerto nuevo
        var lp2 = FreePort();
        var edited = local.Clone(); edited.BindPort = lp2;
        b.Tunnels[b.Tunnels.FindIndex(t => t.Id == local.Id)] = edited;
        store.Save(); // → Refresh
        await WaitFor(() => eLocal.State == Melon.Ssh.TunnelState.Active && eLocal.Spec.BindPort == lp2, 10);
        Check("editar: escucha en el puerto nuevo", await EchoVia(lp2, "nuevo-puerto"));
        Check("editar: soltó el puerto viejo", await Refused(lp));

        // ---- 6) se corta el bastión: reintenta solo y vuelve
        bastion.Stop();
        await WaitFor(() => eLocal.State != Melon.Ssh.TunnelState.Active, 25);
        Check("corte: lo detecta", eLocal.State == Melon.Ssh.TunnelState.Starting, eLocal.StateText);
        Console.WriteLine("      estado durante el corte: " + eLocal.StateText);
        bastion.Restart();
        await WaitFor(() => eLocal.State == Melon.Ssh.TunnelState.Active && eSocks.State == Melon.Ssh.TunnelState.Active
                            && eRemote.State == Melon.Ssh.TunnelState.Active, 40);
        Check("corte: se reconectó solo", eLocal.State == Melon.Ssh.TunnelState.Active, eLocal.StateText);
        Check("corte: los tres túneles volvieron", eSocks.State == Melon.Ssh.TunnelState.Active && eRemote.State == Melon.Ssh.TunnelState.Active,
            $"{eSocks.StateText} / {eRemote.StateText}");
        Check("corte: el túnel local anda de nuevo", await EchoVia(lp2, "volvio"));

        // ---- 7) detener
        mgr.Stop(eLocal);
        await Task.Delay(500);
        Check("detener: el puerto local se cierra", await Refused(lp2));
        Check("detener: los demás siguen", await Socks5Echo(dp, "echo.test", echo, "socks-sigue"));
        mgr.StopAll();
        await Task.Delay(800);
        Check("detener todos: SOCKS cerrado", await Refused(dp));
        Check("detener todos: sin activos", mgr.ActiveCount == 0 && mgr.RunningCount == 0);

        // ---- 8) borrar el túnel de la sesión: desaparece de la lista
        b.Tunnels.RemoveAll(t => t.Id == busy.Id);
        store.Save();
        Check("borrar: la lista se actualiza", mgr.Entries.Count == 3);

        // ---- 9) Escritorio remoto (RDP)
        await RdpTests(store, a, bastion, names, dataDir);

        // ---- 10) conexión rápida, guardar la salida y pestañas divididas
        await TerminalFeatureTests(a, dataDir);

        // ---- 11) acceso con clave
        await KeySetupTests(a, bastion, dataDir);

        // ---- 12) terminal local, Telnet, serie y bloqueo
        await TermAndLockTests(dataDir);

        // ---- 13) VNC
        await VncTests(store, a, bastion, names, dataDir);

        // ---- 14) resaltar palabras en la terminal
        await HighlightTests();

        // ---- 15) colores por sesión y comandos guardados
        await ColorsAndCommandsTests(dataDir);

        bastion.Stop(); interno.Stop();
        Console.WriteLine(_fails == 0 ? "\nTODO OK" : $"\n{_fails} FALLA(S)");
        try { Directory.Delete(dataDir, true); } catch { }
        return _fails == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------ resaltar palabras

    static async Task HighlightTests()
    {
        var S = Melon.Services.AppSettings.Current;
        var saved = (S.TermHighlight, S.TermHighlightRules);
        S.TermHighlight = true;
        S.TermHighlightRules = Melon.Models.HighlightRule.Defaults();

        // 14a) reglas (las mismas expresiones que usa la terminal)
        string[] Found(string text) => Melon.Dialogs.HighlightRuleDialog.Matches(text, S.TermHighlightRules)
            .Select(m => text.Substring(m.start, m.length)).ToArray();
        Check("resaltar: las reglas de fábrica son válidas", S.TermHighlightRules.All(r => r.Problem() == null && r.JsSource() != null));
        Check("resaltar: palabras enteras (no \"error\" dentro de \"terror\")", Found("terror errores error").SequenceEqual(["errores", "error"]), string.Join("|", Found("terror errores error")));
        Check("resaltar: sin distinguir mayúsculas", Found("ERROR Warning").SequenceEqual(["ERROR", "Warning"]));
        Check("resaltar: palabras con tilde enteras", Found("falló fallón").SequenceEqual(["falló"]), string.Join("|", Found("falló fallón")));
        Check("resaltar: direcciones IP (con máscara)", Found("ip 192.0.2.10/24 y 10.0.0.1").SequenceEqual(["192.0.2.10/24", "10.0.0.1"]));
        var custom = new Melon.Models.HighlightRule { Name = "ruta", Pattern = "a.b, c-d", Color = "#FFFFFF" };
        Check("resaltar: los caracteres especiales de las palabras se toman literales",
            Melon.Dialogs.HighlightRuleDialog.Matches("a.b axb c-d", [custom]).Count == 2);
        Check("resaltar: una expresión que coincide con vacío se rechaza",
            new Melon.Models.HighlightRule { IsRegex = true, Pattern = "x*" }.Problem() != null
            && new Melon.Models.HighlightRule { IsRegex = true, Pattern = "(" }.Problem() != null);

        // 14b) en la terminal de verdad (xterm.js)
        var win = new System.Windows.Window { Width = 900, Height = 400, Left = -3000, Top = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
        var view = new Melon.Terminal.TerminalView();
        win.Content = view;
        win.Show();
        await WaitFor(() => view.IsReady, 15);
        Check("resaltar: la terminal carga", view.IsReady);
        view.Write("sshd: \x1b[1merror\x1b[0m: Connection refused from 192.0.2.10\r\nterror warning: 日本 fatal ok\r\n$ ");
        string[] hl = [];
        for (int i = 0; i < 30 && hl.Length < 6; i++) { await Task.Delay(100); hl = await view.GetHighlightsAsync(); }
        var set = string.Join("|", hl.OrderBy(x => x));
        Check("resaltar: pinta las palabras en la terminal",
            set == string.Join("|", new[] { "error", "refused", "192.0.2.10", "warning", "fatal", "ok" }.OrderBy(x => x)), set);
        Check("resaltar: columnas bien con caracteres anchos (日本)", hl.Contains("fatal") && hl.Contains("ok"), set);

        // la misma fila cambia (barra de progreso, vim): se vuelve a revisar
        view.Write("\rfatal ahora es otra cosa: listo   ");
        for (int i = 0; i < 30; i++) { await Task.Delay(100); hl = await view.GetHighlightsAsync(); if (hl.Count(x => x == "fatal") == 2) break; }
        Check("resaltar: una fila reescrita se vuelve a revisar", hl.Count(x => x == "fatal") == 2 && !hl.Contains("listo"), string.Join("|", hl));

        view.Highlight = false;
        for (int i = 0; i < 30; i++) { await Task.Delay(100); hl = await view.GetHighlightsAsync(); if (hl.Length == 0) break; }
        Check("resaltar: se apaga en una sola terminal", hl.Length == 0, string.Join("|", hl));
        view.Highlight = true;
        S.TermHighlightRules = [new Melon.Models.HighlightRule { Name = "conexión", Pattern = "connection", Color = "#569CD6", Background = true }];
        Melon.Services.AppSettings.NotifyChanged();
        for (int i = 0; i < 30; i++) { await Task.Delay(100); hl = await view.GetHighlightsAsync(); if (hl.SequenceEqual(["Connection"])) break; }
        Check("resaltar: los cambios de Opciones se aplican al momento", hl.SequenceEqual(["Connection"]), string.Join("|", hl));

        // muchas líneas: sólo se decora lo visible
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 3000; i++) sb.Append("linea ").Append(i).Append(" connection error\r\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        view.Write(sb.ToString());
        for (int i = 0; i < 50; i++) { await Task.Delay(100); hl = await view.GetHighlightsAsync(); if (hl.Length > 0 && hl.Length <= view.Rows) break; }
        Console.WriteLine($"      3000 líneas con resaltado: {sw.ElapsedMilliseconds} ms, {hl.Length} decoradas");
        Check("resaltar: con mucha salida sólo decora lo que se ve", hl.Length > 0 && hl.Length <= view.Rows, $"{hl.Length} de {view.Rows} filas");
        if (Environment.GetEnvironmentVariable("MELON_HL_SHOT") is { Length: > 0 } shot)
        {
            S.TermHighlightRules = Melon.Models.HighlightRule.Defaults();
            Melon.Services.AppSettings.NotifyChanged();
            view.Write("\x1b[2J\x1b[H$ systemctl status nginx\r\n  Active: failed (Result: exit-code)\r\nwarning: deprecated option\r\nping 192.0.2.10: ok, 0% loss\r\nerror: Permission denied\r\n$ ");
            await Task.Delay(1000);
            Capture(win, shot);
        }

        // 14c) copiar al seleccionar, en las dos direcciones (de abajo hacia arriba no copiaba)
        string? copied = null;
        Melon.Terminal.TerminalView.ClipboardHook = t => copied = t;
        view.Write("\x1b[2J\x1b[H");
        for (int i = 1; i <= 8; i++) view.Write($"fila-{i} con texto\r\n");
        await Task.Delay(400);
        double cellH = S.TermFontSize * 1.2;
        double Y(int row) => 4 + cellH * row + cellH / 2;
        async Task<string?> Drag(double x1, double y1, double x2, double y2)
        {
            copied = null;
            await view.SimulateDragAsync(x1, y1, x2, y2);
            for (int i = 0; i < 20 && copied == null; i++) await Task.Delay(50);
            return copied;
        }
        var down = await Drag(10, Y(1), 120, Y(5));
        Check("copiar: seleccionando de arriba hacia abajo", down?.Contains("fila-2") == true && down.Contains("fila-6"), down);
        var up = await Drag(120, Y(6), 10, Y(2));
        Check("copiar: seleccionando de abajo hacia arriba", up?.Contains("fila-3") == true && up.Contains("fila-7"), up);
        var upOut = await Drag(120, Y(6), 10, 1);
        Check("copiar: de abajo hacia arriba soltando arriba del borde", upOut?.Contains("fila-1") == true && upOut.Contains("fila-7"), upOut);
        var downOut = await Drag(10, Y(0), 120, win.ActualHeight - 2);
        Check("copiar: de arriba hacia abajo soltando abajo del borde", downOut?.Contains("fila-1") == true && downOut.Contains("fila-8"), downOut);
        Melon.Terminal.TerminalView.ClipboardHook = null;

        view.Dispose();
        win.Close();
        (S.TermHighlight, S.TermHighlightRules) = saved;
    }

    // ------------------------------------------------------------ colores y comandos guardados

    static async Task ColorsAndCommandsTests(string dataDir)
    {
        // 15a) colores: propio, heredado de la carpeta, y las pestañas abiertas se enteran
        var store = new Melon.Services.SessionStore();
        var prod = Melon.Models.SessionNode.NewFolder("Producción");
        Melon.Services.SessionStore.InsertSorted(store.Root, prod);
        var web = Melon.Models.SessionNode.NewLocal(); web.Name = "web"; web.Term!.Shell = "cmd";
        Melon.Services.SessionStore.InsertSorted(prod, web);
        var suelta = Melon.Models.SessionNode.NewLocal(); suelta.Name = "suelta"; suelta.Term!.Shell = "cmd";
        Melon.Services.SessionStore.InsertSorted(store.Root, suelta);
        var savedMain = Melon.Services.SessionStore.Main;
        Melon.Services.SessionStore.Main = store;
        var notified = 0;
        web.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(web.ColorBrush)) notified++; };
        prod.Color = "#E5484D";
        Check("color: la carpeta lo pasa a sus sesiones", web.EffectiveColor == "#E5484D" && suelta.EffectiveColor == null && notified > 0);
        web.Color = "#6CC160";
        Check("color: el propio gana al de la carpeta", web.EffectiveColor == "#6CC160");
        web.Color = null;
        var copy = web.CloneSession();
        copy.Id = web.Id; // las pestañas trabajan con una copia de la sesión
        var tab = new Melon.Terminal.TermTab(copy, "web");
        var tabNotified = 0;
        tab.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(tab.ColorBrush)) tabNotified++; };
        Check("color: la pestaña (con su copia de la sesión) toma el del árbol", tab.ColorBrush == Melon.Models.SessionNode.BrushOf("#E5484D"));
        prod.Color = "#E5C07B";
        Check("color: al cambiarlo, la pestaña abierta se actualiza", tabNotified > 0 && tab.ColorBrush == Melon.Models.SessionNode.BrushOf("#E5C07B"));
        Melon.Services.SessionStore.InsertSorted(store.Root, Detach(web));
        store.Save();
        Check("color: al sacarla de la carpeta pierde el heredado", web.EffectiveColor == null && tab.ColorBrush == null);
        var json = System.Text.Json.JsonSerializer.Serialize(prod);
        Check("color: se guarda en sessions.json (sólo si hay)", json.Contains("\"Color\":\"#E5C07B\"") && !System.Text.Json.JsonSerializer.Serialize(suelta).Contains("EffectiveColor"));
        tab.Dispose();
        Melon.Services.SessionStore.Main = savedMain;
        static Melon.Models.SessionNode Detach(Melon.Models.SessionNode n) { n.Parent!.Children.Remove(n); n.Parent = null; return n; }

        // 15b) comandos: datos a completar y lo que se manda
        var cmd = new Melon.Models.SavedCommand { Name = "log", Text = "tail -n {{líneas:100}} -f /var/log/{{archivo}}\ndate" };
        Check("comandos: encuentra los datos a completar", cmd.Variables().SequenceEqual([("líneas", "100"), ("archivo", "")]));
        Check("comandos: reemplaza, cada línea con Enter", cmd.Render(new Dictionary<string, string> { ["archivo"] = "syslog" }) == "tail -n 100 -f /var/log/syslog\rdate\r",
            cmd.Render(new Dictionary<string, string> { ["archivo"] = "syslog" }).Replace("\r", "⏎"));
        cmd.Enter = false;
        Check("comandos: sin Enter queda escrito", cmd.Render(new Dictionary<string, string> { ["ARCHIVO"] = "x", ["líneas"] = "5" }) == "tail -n 5 -f /var/log/x\rdate");

        var win = new System.Windows.Window { Width = 800, Height = 400, Left = -3000, Top = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
        var view = new Melon.Terminal.TerminalView();
        win.Content = view;
        win.Show();
        await WaitFor(() => view.IsReady, 15);
        var typed = new System.Text.StringBuilder();
        view.Input += (t, _) => typed.Append(t);
        IReadOnlyList<(string, string)>? asked = null;
        Melon.Dialogs.CommandsDialog.AskHook = (c, vars) => { asked = vars; return new() { ["archivo"] = "auth.log" }; };
        cmd.Enter = true;
        Melon.Dialogs.CommandsDialog.Send(win, cmd, view);
        Check("comandos: pregunta los datos y lo manda a la terminal", asked?.Count == 2 && typed.ToString() == "tail -n 100 -f /var/log/auth.log\rdate\r", typed.ToString().Replace("\r", "⏎"));
        typed.Clear();
        Melon.Dialogs.CommandsDialog.AskHook = (_, _) => null;
        Melon.Dialogs.CommandsDialog.Send(win, cmd, view);
        Check("comandos: si cancela, no manda nada", typed.Length == 0);
        Melon.Dialogs.CommandsDialog.AskHook = null;

        var menu = Melon.Dialogs.CommandsDialog.MenuItems(win, view);
        Check("comandos: sin comandos, el menú lo dice y ofrece administrar",
            menu.OfType<System.Windows.Controls.MenuItem>().Any(m => (m.Header as string)?.StartsWith("Todavía") == true)
            && menu.OfType<System.Windows.Controls.MenuItem>().Any(m => (m.Header as string) == "Administrar comandos…"));
        var cs = Melon.Services.CommandStore.Main;
        cs.Items.Add(new Melon.Models.SavedCommand { Name = "Espacio", Text = "df -h" });
        cs.Items.Add(new Melon.Models.SavedCommand { Name = "Reiniciar", Group = "Web", Text = "sudo systemctl restart nginx" });
        cs.Items.Add(new Melon.Models.SavedCommand { Name = "Probar", Group = "Web", Text = "nginx -t" });
        menu = Melon.Dialogs.CommandsDialog.MenuItems(win, view);
        var web2 = menu.OfType<System.Windows.Controls.MenuItem>().FirstOrDefault(m => (m.Header as string) == "Web");
        Check("comandos: el menú agrupa (grupos primero, ordenados)", web2 != null && menu.IndexOf(web2) == 0
            && web2.Items.OfType<System.Windows.Controls.MenuItem>().Select(m => m.Header as string).SequenceEqual(["Probar", "Reiniciar"]));
        var espacio = menu.OfType<System.Windows.Controls.MenuItem>().First(m => (m.Header as string) == "Espacio");
        espacio.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        Check("comandos: un clic en el menú lo manda", typed.ToString() == "df -h\r", typed.ToString().Replace("\r", "⏎"));
        cs.Items.Clear();

        // Ctrl+Shift+Espacio en la terminal pide el menú
        Melon.Terminal.TerminalView? requested = null;
        Action<Melon.Terminal.TerminalView> onReq = v => requested = v;
        Melon.Terminal.TerminalView.CommandsRequested += onReq;
        view.FocusTerminal();
        await Task.Delay(200);
        await view.SimulateKeyAsync("Space", " ", 32, 2 | 8);
        for (int i = 0; i < 20 && requested == null; i++) await Task.Delay(50);
        Check("comandos: Ctrl+Shift+Espacio abre el menú", requested == view);
        Melon.Terminal.TerminalView.CommandsRequested -= onReq;
        view.Dispose();
        win.Close();

        if (Environment.GetEnvironmentVariable("MELON_COLOR_SHOT") is { Length: > 0 } shotDir)
        {
            // ventana principal con sesiones de colores y la ventana de comandos
            var st = new Melon.Services.SessionStore();
            Melon.Models.SessionNode Folder(string name, string? color)
            {
                var f = Melon.Models.SessionNode.NewFolder(name); f.Color = color;
                Melon.Services.SessionStore.InsertSorted(st.Root, f); return f;
            }
            Melon.Models.SessionNode Local(Melon.Models.SessionNode parent, string name, string? color = null)
            {
                var n = Melon.Models.SessionNode.NewLocal(); n.Name = name; n.Term!.Shell = "cmd"; n.Term.WorkingDir = dataDir; n.Color = color;
                Melon.Services.SessionStore.InsertSorted(parent, n); return n;
            }
            var p = Folder("Producción", "#E5484D");
            var p1 = Local(p, "web-prod");
            Local(p, "db-prod");
            var t = Folder("Pruebas", "#E5C07B");
            var t1 = Local(t, "web-test");
            Local(st.Root, "mi-pc", "#4A8FE0");
            st.Save();
            var settings = Melon.Services.AppSettings.Current;
            settings.LockEnabled = false;
            cs.Items.Add(new Melon.Models.SavedCommand { Name = "Reiniciar nginx", Group = "Web", Text = "sudo systemctl restart nginx" });
            cs.Items.Add(new Melon.Models.SavedCommand { Name = "Probar configuración", Group = "Web", Text = "sudo nginx -t" });
            cs.Items.Add(new Melon.Models.SavedCommand { Name = "Ver log", Group = "Logs", Text = "tail -n {{líneas:100}} -f /var/log/{{archivo:syslog}}" });
            cs.Items.Add(new Melon.Models.SavedCommand { Name = "Espacio en disco", Text = "df -h" });
            var mw = new Melon.MainWindow { Left = -3000, Top = 0, Width = 1100, Height = 560, ShowActivated = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
            mw.Show();
            var open = typeof(Melon.MainWindow).GetMethod("Open", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            Melon.Models.SessionNode Find(string n) => Melon.Services.SessionStore.Main!.Root.Descendants().First(x => x.Name == n);
            open.Invoke(mw, [Find("web-test"), false]);
            open.Invoke(mw, [Find("mi-pc"), false]);
            open.Invoke(mw, [Find("web-prod"), false]);
            await Task.Delay(3000);
            Render(mw, Path.Combine(shotDir, "colors_main.png"));
            var shotTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            shotTimer.Tick += (_, _) =>
            {
                shotTimer.Stop();
                var dw = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().Last(x => x.Title == "Comandos guardados");
                Render(dw, Path.Combine(shotDir, "commands_manage.png"));
                dw.Close();
            };
            shotTimer.Start();
            Melon.Dialogs.CommandsDialog.Manage(mw, cs.Items.First(c => c.Name == "Ver log"));
            settings.ConfirmCloseWithConnections = false;
            settings.CloseToTray = false;
            mw.Close();
            cs.Items.Clear();
        }
    }

    // ------------------------------------------------------------ VNC

    static async Task VncTests(Melon.Services.SessionStore store, Melon.Models.SessionNode bastionNode, TestServer bastion,
        Dictionary<string, int> names, string dataDir)
    {
        // 13a) DES de la autenticación VNC del servidor de prueba (lo valida de verdad noVNC al entrar, en 13d)
        var vector = FakeVncServer.VncDes("password", Enumerable.Range(0, 16).Select(i => (byte)i).ToArray());
        Check("VNC: el DES del servidor de prueba depende de la contraseña", vector.Length == 16
            && vector.SequenceEqual(FakeVncServer.VncDes("password", Enumerable.Range(0, 16).Select(i => (byte)i).ToArray()))
            && !vector.SequenceEqual(FakeVncServer.VncDes("passwore", Enumerable.Range(0, 16).Select(i => (byte)i).ToArray())));

        // 13b) puente WebSocket → TCP
        var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await echo.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var buf = new byte[70000];
                        int n;
                        try { while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n)); } catch { }
                    }
                });
            }
        });
        async Task<System.Net.WebSockets.ClientWebSocket?> Ws(string url, string? origin = Melon.Vnc.VncBridge.AllowedOrigin)
        {
            var ws = new System.Net.WebSockets.ClientWebSocket();
            if (origin != null) ws.Options.SetRequestHeader("Origin", origin);
            try { await ws.ConnectAsync(new Uri(url), new CancellationTokenSource(5000).Token); return ws; }
            catch { ws.Dispose(); return null; }
        }
        var bridge = await Melon.Vnc.VncBridge.StartAsync("127.0.0.1", echoPort, TimeSpan.FromSeconds(5));
        Check("VNC puente: escucha sólo en 127.0.0.1 con una ruta al azar", bridge.Url.StartsWith("ws://127.0.0.1:") && bridge.Url.Length > 40, bridge.Url);
        var badPath = bridge.Url[..bridge.Url.LastIndexOf('/')] + "/otra";
        Check("VNC puente: rechaza otra ruta", await Ws(badPath) == null);
        Check("VNC puente: rechaza otro origen (una página web cualquiera)", await Ws(bridge.Url, "https://sitio-malo.example") == null);
        var ws1 = await Ws(bridge.Url);
        Check("VNC puente: acepta a la página de Melon", ws1 != null);
        var big = new byte[100_000];
        Random.Shared.NextBytes(big);
        await ws1!.SendAsync(big, System.Net.WebSockets.WebSocketMessageType.Binary, true, default);
        var got = new List<byte>();
        var rbuf = new byte[65536];
        using (var cts = new CancellationTokenSource(5000))
            while (got.Count < big.Length)
            {
                var r = await ws1.ReceiveAsync(rbuf, cts.Token);
                got.AddRange(rbuf.AsSpan(0, r.Count).ToArray());
            }
        Check("VNC puente: los datos van y vuelven enteros (100 KB)", got.SequenceEqual(big));
        Check("VNC puente: una sola conexión por puente", await Ws(bridge.Url) == null);
        string? closedWhy = "sin cerrar";
        bridge.Closed += w => closedWhy = w;
        await ws1.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", default);
        await WaitFor(() => closedWhy != "sin cerrar", 5);
        Check("VNC puente: al cerrar la página se cierra sin error", closedWhy == null, closedWhy);
        string noServer = "";
        try { (await Melon.Vnc.VncBridge.StartAsync("127.0.0.1", FreePort(), TimeSpan.FromSeconds(3))).Dispose(); }
        catch (Exception ex) { noServer = ex.Message; }
        Check("VNC puente: si el servidor no existe, falla al abrir (antes de cargar el visor)", noServer.Length > 0, noServer);
        echo.Stop();

        // 13c) modelo, conexión rápida, guardar y leer
        bool P(string text, Melon.Models.NodeKind k, int port) =>
            Melon.Dialogs.QuickConnectDialog.TryParseTarget(text, out var kk, out _, out var h, out var pp) && kk == k && pp == port && h == "pc";
        Check("VNC rápido: «vnc pc» → 5900, «vnc pc:1» → pantalla 1 (5901), «vnc://pc:5902» y «vnc pc:5905»",
            P("vnc pc", Melon.Models.NodeKind.Vnc, 5900) && P("vnc pc:1", Melon.Models.NodeKind.Vnc, 5901)
            && P("vnc://pc:5902", Melon.Models.NodeKind.Vnc, 5902) && P("VNC pc:5905", Melon.Models.NodeKind.Vnc, 5905)
            && P("pc", Melon.Models.NodeKind.Ssh, 22));
        var srv = new FakeVncServer(FakeVncServer.AuthMode.VncPassword, "melon123");
        var v1 = Melon.Models.SessionNode.NewVnc();
        v1.Name = "Pantalla"; v1.Host = "127.0.0.1"; v1.Port = srv.Port;
        v1.ProtectedPassword = Melon.Services.Secret.Protect("melon123");
        v1.Vnc!.Quality = 9;
        Melon.Services.SessionStore.InsertSorted(store.Root, v1);
        store.Save();
        var reread = new Melon.Services.SessionStore();
        reread.Load();
        Check("VNC: sessions.json conserva tipo y opciones", reread.Root.Descendants().First(n => n.Id == v1.Id) is { IsVnc: true, Vnc.Quality: 9, Vnc.Shared: true });
        var shown = Melon.Models.SessionNode.NewVnc(); shown.Host = "pc";
        Check("VNC: el destino no muestra el puerto 5900", shown.Endpoint == "pc" && shown.IsNetwork, shown.Endpoint);

        // 13d) pestaña con contraseña VNC (DES) guardada: entra sola, recibe la pantalla y manda teclas
        System.Windows.Window NewWindow() => new()
        {
            Width = 900, Height = 600, Left = -3000, Top = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
        };
        var win = NewWindow();
        var tab = new Melon.Vnc.VncTab(v1, "Pantalla");
        tab.OwnerWindow = () => win;
        win.Content = tab.Root;
        win.Show();
        await WaitFor(() => tab.State == Melon.Terminal.TabState.Connected, 30);
        Check("VNC: entra con la contraseña VNC guardada", tab.State == Melon.Terminal.TabState.Connected && srv.AuthOk == 1, tab.StatusMessage);
        await WaitFor(() => srv.UpdateRequests >= 2, 10);
        Check("VNC: pide la pantalla y comparte la sesión", srv.UpdateRequests >= 2 && srv.LastShared == true, $"pedidos: {srv.UpdateRequests}");
        tab.SendCtrlAltDel();
        await WaitFor(() => { lock (srv.KeysDown) return srv.KeysDown.Contains(0xFFFF); }, 5);
        bool cad; lock (srv.KeysDown) cad = srv.KeysDown.Contains(0xFFE3) && srv.KeysDown.Contains(0xFFE9) && srv.KeysDown.Contains(0xFFFF);
        Check("VNC: Ctrl+Alt+Supr llega al servidor", cad);
        if (Environment.GetEnvironmentVariable("MELON_VNC_SHOT") is { Length: > 0 } shot) { await Task.Delay(1200); Capture(win, shot); Render(win, shot.Replace(".png", "_barra.png")); }

        // 13e) mover a otra ventana: se reconecta solo, sin pedir nada
        int conns = srv.Connections;
        await tab.PrepareMoveAsync();
        var win2 = NewWindow();
        win.Content = null;
        tab.CompleteMove();
        win2.Content = tab.Root;
        tab.OwnerWindow = () => win2;
        win2.Show();
        win.Close();
        await WaitFor(() => srv.Connections > conns && tab.State == Melon.Terminal.TabState.Connected, 30);
        Check("VNC: al mover de ventana vuelve a entrar sola", srv.Connections > conns && tab.State == Melon.Terminal.TabState.Connected, tab.StatusMessage);

        // 13f) desconectar
        tab.Disconnect();
        await WaitFor(() => tab.State == Melon.Terminal.TabState.Disconnected, 10);
        Check("VNC: desconectar", tab.State == Melon.Terminal.TabState.Disconnected && tab.StatusMessage.StartsWith("Desconectado"), tab.StatusMessage);
        Check("VNC: al desconectar se cierra el puente", tab.Bridge == null);

        // 13g) contraseña equivocada (pestaña nueva: la anterior ya recuerda la buena): la vuelve a pedir y se cancela
        tab.Dispose();
        v1.ProtectedPassword = Melon.Services.Secret.Protect("otra");
        tab = new Melon.Vnc.VncTab(v1, "Pantalla");
        tab.OwnerWindow = () => win2;
        win2.Content = tab.Root;
        int asked = 0;
        var closer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        closer.Tick += (_, _) =>
        {
            foreach (var w in System.Windows.Application.Current.Windows.OfType<Melon.Dialogs.PasswordDialog>().ToList()) { asked++; w.Close(); }
        };
        closer.Start();
        int fails = srv.AuthFailures;
        await WaitFor(() => tab.State == Melon.Terminal.TabState.Disconnected && asked > 0, 30);
        closer.Stop();
        Check("VNC: con la contraseña equivocada el servidor la rechaza y Melon la vuelve a pedir",
            srv.AuthFailures > fails && asked == 1 && tab.StatusMessage.StartsWith("Cancelado"), $"pedidos: {asked}, {tab.StatusMessage}");
        tab.Dispose();
        srv.Dispose();

        // 13h) TigerVNC con usuario (VeNCrypt Plain) por el bastión SSH
        var tiger = new FakeVncServer(FakeVncServer.AuthMode.Plain, "clave-tiger", "usuario");
        names["vnc.test"] = tiger.Port;
        var v2 = Melon.Models.SessionNode.NewVnc();
        v2.Name = "Tiger"; v2.Host = "vnc.test"; v2.Port = tiger.Port; v2.Username = "usuario";
        v2.ProtectedPassword = Melon.Services.Secret.Protect("clave-tiger");
        v2.JumpId = bastionNode.Id;
        v2.Vnc!.Shared = false;
        Melon.Services.SessionStore.InsertSorted(store.Root, v2);
        var tab2 = new Melon.Vnc.VncTab(v2, "Tiger");
        tab2.OwnerWindow = () => win2;
        win2.Content = tab2.Root;
        await WaitFor(() => tab2.State == Melon.Terminal.TabState.Connected, 30);
        Check("VNC por bastión: el bastión abre el canal hacia vnc.test", bastion.Opened.Contains($"vnc.test:{tiger.Port}"));
        Check("VNC: usuario y contraseña (VeNCrypt Plain, TigerVNC)", tab2.State == Melon.Terminal.TabState.Connected && tiger.AuthOk == 1, tab2.StatusMessage);
        Check("VNC: sin compartir, si se pidió así", tiger.LastShared == false);
        Check("VNC: cerrar la pestaña no falla", Throws(() => { tab2.Dispose(); win2.Close(); }) == "");
        tiger.Dispose();

        // 13i) servidor que no existe
        var v3 = Melon.Models.SessionNode.NewVnc();
        v3.Name = "Nadie"; v3.Host = "127.0.0.1"; v3.Port = FreePort();
        var win3 = NewWindow();
        var tab3 = new Melon.Vnc.VncTab(v3, "Nadie");
        tab3.OwnerWindow = () => win3;
        win3.Content = tab3.Root;
        win3.Show();
        await WaitFor(() => tab3.State == Melon.Terminal.TabState.Disconnected, 20);
        Check("VNC: si no hay servidor lo dice", tab3.StatusMessage.StartsWith("No se pudo conectar"), tab3.StatusMessage);
        tab3.Dispose();

        // 13j) servidor que sólo acepta TLS (TigerVNC configurado así): explica qué cambiar
        var tls = new FakeVncServer(FakeVncServer.AuthMode.TlsOnly);
        var v4 = Melon.Models.SessionNode.NewVnc();
        v4.Name = "Sólo TLS"; v4.Host = "127.0.0.1"; v4.Port = tls.Port;
        var tab4 = new Melon.Vnc.VncTab(v4, "Sólo TLS");
        tab4.OwnerWindow = () => win3;
        win3.Content = tab4.Root;
        await WaitFor(() => tab4.State == Melon.Terminal.TabState.Disconnected && tls.Connections > 0, 20);
        Check("VNC: si el servidor pide un tipo de seguridad no soportado, explica qué cambiar",
            tab4.StatusMessage.Contains("tipo de seguridad") && tab4.StatusMessage.Contains("SecurityTypes"), tab4.StatusMessage);
        Console.WriteLine("      mensaje: " + tab4.StatusMessage);
        tab4.Dispose();
        tls.Dispose();
        win3.Close();

        store.Root.Children.Remove(v1);
        store.Root.Children.Remove(v2);
        store.Save();
    }

    // ------------------------------------------------------------ RDP

    /// <summary>
    /// No hay un servidor RDP de verdad para probar: se usa un puerto que acepta la conexión y no habla RDP.
    /// Así se prueba que el control de Windows carga, se configura, llega al equipo (directo y por el bastión),
    /// informa el error, sobrevive a cambiar de ventana y se cierra sin colgarse.
    /// </summary>
    static async Task RdpTests(Melon.Services.SessionStore store, Melon.Models.SessionNode bastionNode, TestServer bastion,
        Dictionary<string, int> names, string dataDir)
    {
        if (System.Windows.Application.Current == null)
        {
            var app = new Melon.App();
            app.InitializeComponent();
            app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
        }
        // "equipo RDP" falso: acepta, espera un rato y corta
        var fake = new TcpListener(IPAddress.Loopback, 0);
        fake.Start();
        int fakePort = ((IPEndPoint)fake.LocalEndpoint).Port, accepted = 0, holdMs = 300;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await fake.AcceptTcpClientAsync(); } catch { return; }
                Interlocked.Increment(ref accepted);
                _ = Task.Run(async () => { await Task.Delay(holdMs); c.Dispose(); });
            }
        });
        names["rdp.test"] = fakePort;

        // 9a) guardar y leer
        var r1 = Melon.Models.SessionNode.NewRdp();
        r1.Name = "Escritorio"; r1.Host = "127.0.0.1"; r1.Port = fakePort; r1.Username = @"EMPRESA\prueba";
        r1.ProtectedPassword = Melon.Services.Secret.Protect("clave");
        r1.Rdp!.Display = Melon.Models.RdpDisplay.Fixed; r1.Rdp.Width = 1280; r1.Rdp.Height = 720;
        r1.Rdp.Drives = true; r1.Rdp.Audio = Melon.Models.RdpAudio.None;
        Melon.Services.SessionStore.InsertSorted(store.Root, r1);
        store.Save();
        var reread = new Melon.Services.SessionStore();
        reread.Load();
        var rr = reread.Root.Descendants().First(n => n.Id == r1.Id);
        Check("RDP: sessions.json conserva tipo y opciones", rr.IsRdp && rr.Rdp is { Display: Melon.Models.RdpDisplay.Fixed, Width: 1280, Height: 720, Drives: true, Clipboard: true, Audio: Melon.Models.RdpAudio.None });
        var n0 = Melon.Models.SessionNode.NewRdp();
        n0.Host = "pc";
        Check("RDP: el destino no muestra el puerto 3389", n0.Endpoint == "pc", n0.Endpoint);
        var copy = r1.CloneSession();
        copy.Rdp!.Width = 999;
        Check("RDP: duplicar copia las opciones aparte", r1.Rdp.Width == 1280 && copy.IsRdp);
        Check("RDP: no se puede saltar por un escritorio remoto", Throws(() =>
        {
            var x = Melon.Models.SessionNode.NewSsh(); x.JumpId = r1.Id;
            Melon.Services.SessionStore.InsertSorted(store.Root, x);
            try { Melon.Ssh.JumpChain.Resolve(x); } finally { store.Root.Children.Remove(x); }
        }).Contains("no es una sesión SSH"));

        // 9b) importar de MobaXterm
        var ini = Path.Combine(dataDir, "moba.mxtsessions");
        File.WriteAllText(ini, "[Bookmarks]\r\nSubRep=\r\nImgNum=42\r\n" +
            "srv=#109#0%10.0.0.5%22%root%%-1%-1%%%%%0%0%0%%%-1%0%0%0%%1080%%0%0%1#MobaFont%10%0%0%-1%15%236,236,236%30,30,30#0# #-1\r\n" +
            "oficina=#91#4%10.0.0.9%3390%admin%0%-1%-1%%%%%0%0%%%-1%0%0%0%0#MobaFont%10%0%0%-1%15%236,236,236%30,30,30#0# #-1\r\n" +
            "vnc=#128#5%10.0.0.7%5900#MobaFont#0# #-1\r\n");
        var imp = Melon.Import.MobaXtermImport.Read(ini);
        var mr = imp.Root.Descendants().FirstOrDefault(n => n.Name == "oficina");
        Check("Moba: importa el RDP con host, puerto y usuario", mr is { IsRdp: true, Host: "10.0.0.9", Port: 3390, Username: "admin" } && mr.Rdp != null);
        Check("Moba: el SSH sigue igual y VNC se importa (equipo y puerto)", imp.Root.Descendants().Any(n => n is { Name: "srv", IsSsh: true })
            && imp.Root.Descendants().Any(n => n is { Name: "vnc", IsVnc: true, Host: "10.0.0.7", Port: 5900 }) && !imp.Skipped.ContainsKey("VNC"));
        MRemoteNgTests(dataDir);

        // 9c) pestaña RDP directa (ventana fuera de la pantalla)
        System.Windows.Window NewWindow() => new()
        {
            Width = 900, Height = 600, Left = -3000, Top = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
        };
        var win = NewWindow();
        var tab = new Melon.Rdp.RdpTab(r1, "Escritorio");
        tab.OwnerWindow = () => win;
        win.Content = tab.Root;
        win.Show();
        await WaitFor(() => tab.State == Melon.Terminal.TabState.Disconnected && accepted > 0, 40);
        Check("RDP directo: el control de Windows carga y llega al equipo", accepted >= 1, $"conexiones: {accepted}, estado: {tab.State}");
        Check("RDP directo: si no responde RDP queda desconectado con el motivo", tab.State == Melon.Terminal.TabState.Disconnected
            && tab.StatusMessage.StartsWith("No se pudo conectar") && tab.StatusMessage.Length > 25, tab.StatusMessage);
        Console.WriteLine("      mensaje: " + tab.StatusMessage.Replace("\r", "").Replace("\n", " "));
        if (Environment.GetEnvironmentVariable("MELON_RDP_SHOT") is { Length: > 0 } shot) Render(win, shot);

        // 9d) mover la pestaña a otra ventana mientras conecta: el control sigue vivo y sus eventos llegan
        holdMs = 4000;
        int before = accepted;
        _ = tab.ConnectAsync();
        await WaitFor(() => accepted > before, 15);
        var ctl = tab.Control;
        var win2 = NewWindow();
        win.Content = null;
        win2.Content = tab.Root;
        win2.Show();
        win.Close();
        await Task.Delay(500);
        bool alive = ctl != null && ctl == tab.Control && !ctl.IsDisposed && ctl.Ocx != null && (int)ctl.Ocx.Connected != 0;
        Check("RDP: al mover de ventana el control no se destruye", alive, $"estado: {tab.State}");
        await WaitFor(() => tab.State == Melon.Terminal.TabState.Disconnected, 40);
        Check("RDP: después de mover siguen llegando los eventos", tab.State == Melon.Terminal.TabState.Disconnected, tab.StatusMessage);

        // 9e) por el bastión SSH: el nombre lo resuelve el bastión
        holdMs = 300;
        var r2 = Melon.Models.SessionNode.NewRdp();
        r2.Name = "PC interna"; r2.Host = "rdp.test"; r2.Port = fakePort; r2.Username = "prueba";
        r2.ProtectedPassword = Melon.Services.Secret.Protect("clave");
        r2.JumpId = bastionNode.Id;
        Melon.Services.SessionStore.InsertSorted(store.Root, r2);
        before = accepted;
        var tab2 = new Melon.Rdp.RdpTab(r2, "PC interna");
        tab2.OwnerWindow = () => win2;
        win2.Content = tab2.Root;
        await WaitFor(() => tab2.State == Melon.Terminal.TabState.Disconnected && accepted > before, 40);
        Check("RDP por bastión: el bastión abre el canal hacia rdp.test", bastion.Opened.Contains($"rdp.test:{fakePort}"));
        Check("RDP por bastión: la conexión llega al equipo", accepted > before, tab2.StatusMessage);
        Check("RDP por bastión: informa el error", tab2.StatusMessage.StartsWith("No se pudo conectar"), tab2.StatusMessage);

        // 9f) cerrar
        Check("RDP: cerrar las pestañas no falla", Throws(() => { tab.Dispose(); tab2.Dispose(); win2.Close(); }) == "");
        fake.Stop();
        store.Root.Children.Remove(r1);
        store.Root.Children.Remove(r2);
    }

    // ------------------------------------------- conexión rápida, registro, división

    static async Task TerminalFeatureTests(Melon.Models.SessionNode server, string dataDir)
    {
        // 10a) texto plano de la salida de una terminal
        List<string> Lines(params string[] chunks)
        {
            var t = new Melon.Terminal.AnsiText();
            var lines = new List<string>();
            t.Line += lines.Add;
            foreach (var c in chunks) t.Feed(c);
            t.FlushPartial();
            return lines;
        }
        Check("registro: sin colores", Lines("hola \x1b[1;31mrojo\x1b[0m\r\n").SequenceEqual(["hola rojo"]));
        Check("registro: borrar al escribir (readline)", Lines("ls -l\b\b\x1b[K-a\r\n").SequenceEqual(["ls -a"]));
        Check("registro: barra de progreso con \\r queda el último valor", Lines("10%\r50%\r100%\r\n").SequenceEqual(["100%"]));
        Check("registro: secuencia partida entre dos lecturas", Lines("abc\x1b[", "1mdef\r\n").SequenceEqual(["abcdef"]));
        Check("registro: el título (OSC) no se guarda", Lines("\x1b]0;usuario@srv: ~\x07$ ls\r\n").SequenceEqual(["$ ls"]));
        Check("registro: borrar caracteres en el medio", Lines("abcd\x1b[2D\x1b[P\r\n").SequenceEqual(["abd"]));
        Check("registro: pantalla completa (vim) queda como una marca",
            Lines("antes\r\n\x1b[?1049hbasura\r\n\x1b[2Jmas\x1b[?1049l", "luego\r\n")
                .SequenceEqual(["antes", "[… programa de pantalla completa …]", "luego"]));

        // 10b) conexión rápida: qué se entiende de lo escrito
        bool P(string s, Melon.Models.NodeKind k, string u, string h, int port) =>
            Melon.Dialogs.QuickConnectDialog.TryParseTarget(s, out var kk, out var uu, out var hh, out var pp) && kk == k && uu == u && hh == h && pp == port;
        Check("rápida: usuario@host:puerto es SSH", P("root@srv.local:2222", Melon.Models.NodeKind.Ssh, "root", "srv.local", 2222));
        Check("rápida: \"ssh usuario@host\" también", P("ssh usuario@10.0.0.1", Melon.Models.NodeKind.Ssh, "usuario", "10.0.0.1", 22));
        Check("rápida: \"rdp host\" es Escritorio remoto en el 3389", P("rdp 192.0.2.20", Melon.Models.NodeKind.Rdp, "", "192.0.2.20", 3389));
        Check("rápida: rdp://usuario@host:puerto", P("rdp://admin@pc:3390", Melon.Models.NodeKind.Rdp, "admin", "pc", 3390));
        Check("rápida: \"mstsc /v:host\"", P("mstsc /v:pc-oficina", Melon.Models.NodeKind.Rdp, "", "pc-oficina", 3389));
        Check("rápida: texto que no es destino", !Melon.Dialogs.QuickConnectDialog.TryParseTarget("hola mundo", out _, out _, out _, out _));

        var settings = Melon.Services.AppSettings.Current;


        // 10c) guardar la salida de una terminal SSH real (servidor de prueba con eco)
        settings.LogFolder = Path.Combine(dataDir, "registros");
        System.Windows.Window NewWindow() => new()
        {
            Width = 1000, Height = 600, Left = -3000, Top = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
        };
        var win = NewWindow();
        var t1 = new Melon.Terminal.SshTab(server, "uno");
        t1.OwnerWindow = () => win;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        win.Content = t1.Root;
        win.Show();
        long readyMs = -1;
        while (sw.ElapsedMilliseconds < 20000 && t1.State != Melon.Terminal.TabState.Connected)
        {
            if (readyMs < 0 && t1.View.IsReady) readyMs = sw.ElapsedMilliseconds;
            await Task.Delay(10);
        }
        Console.WriteLine($"      tiempos: terminal lista {readyMs} ms, conectada {sw.ElapsedMilliseconds} ms");
        Check("registro: la terminal SSH conecta", t1.State == Melon.Terminal.TabState.Connected, t1.StateText);
        t1.StartLog();
        await Task.Delay(300);
        t1.SendCd("/tmp/uno");
        string LogText(Melon.Terminal.SshTab t)
        {
            // el archivo está abierto mientras se guarda: se lee como el Bloc de notas (compartido)
            try { using var fs = new FileStream(t.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return new StreamReader(fs).ReadToEnd(); }
            catch { return ""; }
        }
        await WaitFor(() => LogText(t1).Contains("/tmp/uno"), 10);
        var log1 = LogText(t1);
        Check("registro: se crea en la carpeta configurada", t1.IsLogging && t1.LogPath!.StartsWith(settings.LogFolder) && t1.LogPath.EndsWith("Bastión.log"), t1.LogPath);
        Check("registro: guarda lo que muestra la terminal, en texto plano",
            log1.Contains("Registro de Bastión") && log1.Contains("cd -- '/tmp/uno'") && !log1.Contains("\x1b") && !log1.Contains("\u0015"), log1);
        Check("registro: no guarda la contraseña", !log1.Contains(Pass));
        if (Environment.GetEnvironmentVariable("MELON_SHOW_LOG") != null) Console.WriteLine("----- registro -----" + Environment.NewLine + log1 + "-----");

        // "guardar todas" en Opciones: una pestaña nueva empieza a guardar sola al conectar
        settings.LogAllSessions = true;
        var t2 = new Melon.Terminal.SshTab(server, "dos");
        t2.OwnerWindow = () => win;
        var holder = new System.Windows.Controls.Grid();
        holder.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition());
        holder.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition());
        await t1.PrepareMoveAsync(); // t1 sale de la ventana con el paso de mover (sigue conectada)
        win.Content = null;
        win.Content = holder;
        sw.Restart();
        readyMs = -1;
        holder.Children.Add(t2.Root);
        while (sw.ElapsedMilliseconds < 20000 && t2.State != Melon.Terminal.TabState.Connected)
        {
            if (readyMs < 0 && t2.View.IsReady) readyMs = sw.ElapsedMilliseconds;
            await Task.Delay(10);
        }
        Console.WriteLine($"      tiempos (2ª pestaña): terminal lista {readyMs} ms, conectada {sw.ElapsedMilliseconds} ms");
        await WaitFor(() => t2.State == Melon.Terminal.TabState.Connected && t2.IsLogging, 20);
        settings.LogAllSessions = false;
        Check("registro: con «guardar todas» la pestaña nueva guarda sola", t2.IsLogging);
        // una pestaña de atrás (oculta, como las que no están seleccionadas) también se mueve rápido
        t2.Root.Visibility = System.Windows.Visibility.Collapsed;
        await Task.Delay(500);
        var swMove = System.Diagnostics.Stopwatch.StartNew();
        await t2.PrepareMoveAsync();
        Console.WriteLine($"      tiempos: preparar mover una pestaña oculta {swMove.ElapsedMilliseconds} ms");
        Check("mover: una pestaña oculta se prepara en menos de 3 s", swMove.ElapsedMilliseconds < 3000, $"{swMove.ElapsedMilliseconds} ms");
        t2.Root.Visibility = System.Windows.Visibility.Visible;
        holder.Children.Remove(t2.Root);
        win.Content = null;

        // 10d) dividir: las dos terminales en una pestaña, sin cortar las conexiones
        // (lo mismo que hace la ventana principal al elegir «Dividir al lado con…»)
        t1.CompleteMove();
        t2.CompleteMove();
        var split = new Melon.Terminal.SplitTab(t1, t2, System.Windows.Controls.Orientation.Horizontal);
        split.OwnerWindow = () => win;
        win.Content = split.Root;
        await WaitFor(() => t1.View.IsReady && t2.View.IsReady, 15);
        Check("dividir: los dos paneles siguen conectados", t1.State == Melon.Terminal.TabState.Connected && t2.State == Melon.Terminal.TabState.Connected
            && split.State == Melon.Terminal.TabState.Connected);
        Check("dividir: título con los dos", split.Title == "uno │ dos", split.Title);
        Check("dividir: el panel activo empieza siendo el primero", split.Leaf == t1);
        t2.Focus();
        await WaitFor(() => split.Leaf == t2, 5);
        Check("dividir: al poner el foco en el otro panel, pasa a ser el activo", split.Leaf == t2);
        t1.SendCd("/tmp/despues-de-dividir");
        await WaitFor(() => LogText(t1).Contains("despues-de-dividir"), 10);
        Check("dividir: la terminal sigue andando después de mover su vista", LogText(t1).Contains("cd -- '/tmp/despues-de-dividir'"));
        if (Environment.GetEnvironmentVariable("MELON_SPLIT_SHOT") is { Length: > 0 } shot) { await Task.Delay(1200); Capture(win, shot); }
        split.ToggleOrientation();
        Check("dividir: cambiar a uno arriba del otro", split.Orientation == System.Windows.Controls.Orientation.Vertical);
        split.ToggleOrientation();
        t2.Disconnect();
        await WaitFor(() => split.State == Melon.Terminal.TabState.Disconnected, 5);
        Check("dividir: si un panel se desconecta, la pestaña lo muestra", split.State == Melon.Terminal.TabState.Disconnected);
        Check("dividir: la barra de estado muestra el panel activo", split.StateText == split.Leaf.StateText);

        // separar: los paneles quedan sueltos y conectados
        await split.PrepareMoveAsync();
        win.Content = null;
        split.Release();
        t1.CompleteMove();
        win.Content = t1.Root;
        await WaitFor(() => t1.View.IsReady, 15);
        t1.SendCd("/tmp/separado");
        await WaitFor(() => LogText(t1).Contains("separado"), 10);
        Check("separar: el panel vuelve a ser pestaña y sigue conectado", t1.State == Melon.Terminal.TabState.Connected && LogText(t1).Contains("separado"));
        // botón «Dividir»: la pestaña de un lado y un panel libre del otro; una sesión nueva lo llena
        SessionTabStub? chosen = null;
        bool closedPane = false;
        var empty = new Melon.Terminal.EmptyPaneTab(() => [], t => chosen = new SessionTabStub(t), () => closedPane = true);
        await t1.PrepareMoveAsync();
        win.Content = null;
        var split2 = new Melon.Terminal.SplitTab(t1, empty, System.Windows.Controls.Orientation.Horizontal);
        t1.CompleteMove();
        win.Content = split2.Root;
        await WaitFor(() => t1.View.IsReady, 15);
        Check("panel libre: la división lo tiene y no cuenta como desconectado",
            split2.EmptyPane == empty && split2.State == Melon.Terminal.TabState.Connected && split2.Title == "uno │ …", split2.Title);
        var t3 = new Melon.Terminal.SshTab(server, "tres");
        split2.Replace(empty, t3);
        await WaitFor(() => t3.State == Melon.Terminal.TabState.Connected, 20);
        Check("panel libre: una sesión nueva lo llena y conecta", split2.EmptyPane == null && split2.Second == t3
            && t3.State == Melon.Terminal.TabState.Connected && split2.Leaf == t3 && split2.Title == "uno │ tres", split2.Title);
        t1.SendCd("/tmp/con-panel");
        await WaitFor(() => LogText(t1).Contains("con-panel"), 10);
        Check("panel libre: el otro panel no se tocó (sigue conectado)", LogText(t1).Contains("con-panel"));
        win.Content = null;
        split2.Release();
        t3.Dispose();
        Check("panel libre: sin usar no hizo nada", chosen == null && !closedPane);

        t1.StopLog();
        Check("registro: detener cierra el archivo con una marca", !t1.IsLogging && LogText(t1).Contains("Registro detenido"));
        t1.Dispose();
        t2.Dispose();
        win.Close();
        Check("registro: al cerrar la pestaña queda el archivo completo", LogText(t2).Contains("Conexión cerrada"));

        // captura de la ventana principal con sugerencias de conexión rápida (sólo si se pide)
        if (Environment.GetEnvironmentVariable("MELON_QUICK_SHOT") is { Length: > 0 } quickShot)
        {
            settings.AutoCheckUpdates = false; // que la ventana no salga a buscar actualizaciones
            var mw = new Melon.MainWindow { Left = Environment.GetEnvironmentVariable("MELON_ONSCREEN") != null ? 60 : -3000, Top = 60, Width = 1000, Height = 640, ShowActivated = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
            mw.Show();
            await Task.Delay(800);
            var box = (System.Windows.Controls.TextBox)mw.FindName("QuickBox");
            var popup = (System.Windows.Controls.Primitives.Popup)mw.FindName("QuickPopup");
            box.Text = "bas";
            popup.IsOpen = true;
            await Task.Delay(600);
            Render(mw, quickShot);
            var child = (System.Windows.FrameworkElement)popup.Child;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)child.ActualWidth, (int)child.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(child);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = File.Create(Path.ChangeExtension(quickShot, ".popup.png"))) enc.Save(fs);
            box.Text = "root@srv.local";
            popup.IsOpen = true;
            await Task.Delay(400);
            var bmp2 = new System.Windows.Media.Imaging.RenderTargetBitmap((int)child.ActualWidth, (int)child.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bmp2.Render(child);
            var enc2 = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc2.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp2));
            using (var fs = File.Create(Path.ChangeExtension(quickShot, ".popup2.png"))) enc2.Save(fs);
            popup.IsOpen = false;
            box.Text = "";
            // botón «Dividir»: una pestaña (sin servidor: queda conectando) y el panel libre al lado
            var open = typeof(Melon.MainWindow).GetMethod("Open", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var shotNode = Melon.Models.SessionNode.NewSsh();
            shotNode.Name = "web1"; shotNode.Host = "192.0.2.1"; shotNode.Username = "root";
            var shotTab = (Melon.Terminal.SessionTab)open.Invoke(mw, [shotNode, false])!;
            await Task.Delay(500);
            var splitBtn = (System.Windows.Controls.Button)mw.FindName("SplitButton");
            var splitWith = typeof(Melon.MainWindow).GetMethod("SplitWithEmptyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            string BtnText() => ((System.Windows.Controls.TextBlock)mw.FindName("SplitText")).Text;
            async Task<long> ClickUntil(string text)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                splitBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                while (BtnText() != text && sw.ElapsedMilliseconds < 10000) await Task.Delay(10);
                return BtnText() == text ? sw.ElapsedMilliseconds : -1;
            }
            Console.WriteLine($"shots: dividir {await ClickUntil("Cancelar")} ms, cancelar {await ClickUntil("Dividir")} ms, dividir otra vez {await ClickUntil("Cancelar")} ms");
            await ClickUntil("Dividir");
            var live = (Melon.Terminal.SessionTab)open.Invoke(mw, [server, false])!;
            await WaitFor(() => live.State == Melon.Terminal.TabState.Connected, 15);
            await Task.Delay(300);
            Console.WriteLine($"shots: con una pestaña conectada: dividir {await ClickUntil("Cancelar")} ms, cancelar {await ClickUntil("Dividir")} ms");
            ((System.Windows.Controls.ListBox)mw.FindName("TabStrip")).SelectedItem = shotTab;
            await Task.Delay(300);
            Console.WriteLine($"shots: volver a la que conecta: dividir {await ClickUntil("Cancelar")} ms");
            Console.WriteLine("shots: estado = " + ((System.Windows.Controls.TextBlock)mw.FindName("StatusText")).Text);
            await Task.Delay(1500);
            Render(mw, Path.ChangeExtension(quickShot, ".split.png"));
            shotTab.Disconnect();
            settings.CloseToTray = false;
            settings.ConfirmCloseWithConnections = false;
            mw.Close();
        }
    }

    sealed record SessionTabStub(Melon.Terminal.SessionTab Tab);

    // ------------------------------------------------- terminal local, Telnet, serie y bloqueo

    static async Task TermAndLockTests(string dataDir)
    {
        // 12a) ConPTY con el CMD de Windows
        var cmdOut = new System.Text.StringBuilder();
        string? cmdClosed = null;
        var cmdLine = Melon.Terminal.ConPtyBackend.CommandFor(new Melon.Models.TermOptions { Shell = "cmd" })!;
        var pty = new Melon.Terminal.ConPtyBackend(cmdLine + " /d", dataDir);
        pty.Output += t => { lock (cmdOut) cmdOut.Append(t); };
        pty.Closed += w => cmdClosed = w;
        await pty.StartAsync(100, 30);
        string Cmd() { lock (cmdOut) return cmdOut.ToString(); }
        pty.Write("echo hola-%COMPUTERNAME:~0,0%melon\r");
        await WaitFor(() => Cmd().Contains("hola-melon"), 10);
        Check("terminal local: CMD corre en la pseudoconsola y responde", Cmd().Contains("hola-melon"), Cmd().Length > 300 ? Cmd()[^300..] : Cmd());
        pty.Write("cd\r");
        await WaitFor(() => Cmd().Contains(dataDir), 10);
        Check("terminal local: arranca en la carpeta inicial", Cmd().Contains(dataDir));
        pty.Resize(120, 40);
        pty.Write("exit 3\r");
        await WaitFor(() => cmdClosed != null, 10);
        Check("terminal local: al salir avisa con el código", cmdClosed?.Contains("código 3") == true, cmdClosed);
        pty.Dispose();
        Check("terminal local: los programas que no están devuelven null (para avisar)",
            Melon.Terminal.ConPtyBackend.CommandFor(new Melon.Models.TermOptions { Shell = "custom", Command = " " }) == null
            && Melon.Terminal.ConPtyBackend.AvailableShells().Contains("cmd"));

        // 12b) pestaña de terminal local completa (vista, guardar la salida)
        var win = new System.Windows.Window { Width = 900, Height = 500, Left = -3000, Top = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
        var localNode = Melon.Models.SessionNode.NewLocal();
        localNode.Name = "CMD de prueba";
        localNode.Term!.Shell = "cmd";
        localNode.Term.WorkingDir = dataDir;
        var tt = new Melon.Terminal.TermTab(localNode, "CMD");
        tt.OwnerWindow = () => win;
        win.Content = tt.Root;
        win.Show();
        await WaitFor(() => tt.State == Melon.Terminal.TabState.Connected, 15);
        Check("pestaña local: abre", tt.State == Melon.Terminal.TabState.Connected, tt.StateText);
        tt.StartLog();
        tt.SendInput("echo desde-la-pestaña\r");
        string Log(string? p) { try { using var fs = new FileStream(p!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return new StreamReader(fs).ReadToEnd(); } catch { return ""; } }
        await WaitFor(() => Log(tt.LogPath).Contains("desde-la-pestaña"), 10);
        Check("pestaña local: guarda la salida (con tildes)", Log(tt.LogPath).Contains("desde-la-pestaña"), Log(tt.LogPath));
        if (Environment.GetEnvironmentVariable("MELON_LOCAL_SHOT") is { Length: > 0 } shot) { await Task.Delay(800); Capture(win, shot); }
        tt.SendInput("exit\r");
        await WaitFor(() => tt.State == Melon.Terminal.TabState.Disconnected, 10);
        Check("pestaña local: al salir queda cerrada y ofrece reabrir", tt.State == Melon.Terminal.TabState.Disconnected);
        tt.SendInput("\r");
        await WaitFor(() => tt.State == Melon.Terminal.TabState.Connected, 15);
        Check("pestaña local: Enter la vuelve a abrir", tt.State == Melon.Terminal.TabState.Connected);
        tt.Dispose();
        win.Close();

        // 12c) Telnet contra un servidor de prueba que negocia opciones
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int tport = ((IPEndPoint)listener.LocalEndpoint).Port;
        var fromClient = new List<byte>();
        var serverTask = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            // DO NAWS, DO TTYPE, WILL ECHO, WILL SGA, DO 99 (opción desconocida), y un texto con un 255 escapado
            byte[] hello = [255, 253, 31, 255, 253, 24, 255, 251, 1, 255, 251, 3, 255, 253, 99, (byte)'l', (byte)'o', (byte)'g', (byte)'i', (byte)'n', (byte)':', (byte)' '];
            await s.WriteAsync(hello);
            await Task.Delay(300);
            await s.WriteAsync(new byte[] { 255, 250, 24, 1, 255, 240 }); // SB TTYPE SEND
            var buf = new byte[4096];
            var deadline = DateTime.Now.AddSeconds(8);
            while (DateTime.Now < deadline)
            {
                if (!s.DataAvailable) { await Task.Delay(20); continue; }
                int n = await s.ReadAsync(buf);
                if (n <= 0) break;
                lock (fromClient) fromClient.AddRange(buf.AsSpan(0, n).ToArray());
                var text = Encoding.ASCII.GetString(buf, 0, n);
                if (text.Contains("hola")) await s.WriteAsync(Encoding.ASCII.GetBytes("eco: HOLA\r\n"));
                if (text.Contains("chau")) break;
            }
        });
        var tel = new Melon.Terminal.TelnetBackend("127.0.0.1", tport);
        var telOut = new System.Text.StringBuilder();
        tel.Output += t => { lock (telOut) telOut.Append(t); };
        await tel.StartAsync(80, 24);
        string Tel() { lock (telOut) return telOut.ToString(); }
        byte[] Client() { lock (fromClient) return fromClient.ToArray(); }
        bool Has(params byte[] seq) { var a = Client(); for (int i = 0; i + seq.Length <= a.Length; i++) if (a.AsSpan(i, seq.Length).SequenceEqual(seq)) return true; return false; }
        await WaitFor(() => Tel().Contains("login: ") && Has(255, 250, 24, 0), 8);
        Check("telnet: muestra el texto sin los comandos de negociación", Tel() == "login: ", Tel());
        Check("telnet: acepta tamaño de ventana y manda 80x24", Has(255, 251, 31) && Has(255, 250, 31, 0, 80, 0, 24, 255, 240));
        Check("telnet: acepta eco y SGA del servidor, rechaza lo desconocido", Has(255, 253, 1) && Has(255, 253, 3) && Has(255, 252, 99));
        Check("telnet: informa el tipo de terminal", Has([255, 250, 24, 0, .. Encoding.ASCII.GetBytes("XTERM-256COLOR"), 255, 240]));
        tel.Resize(100, 30);
        tel.Write("hola\r\n");
        await WaitFor(() => Tel().Contains("eco: HOLA") && Has(255, 250, 31, 0, 100, 0, 30, 255, 240), 8);
        Check("telnet: avisa el cambio de tamaño y el texto va y viene", Tel().Contains("eco: HOLA") && Has(255, 250, 31, 0, 100, 0, 30, 255, 240));
        tel.WriteBinary("ÿ");
        await Task.Delay(200);
        Check("telnet: un byte 255 en los datos se manda duplicado", Has(255, 255));
        tel.Write("chau");
        await serverTask;
        tel.Dispose();
        listener.Stop();

        // 12d) puerto serie que no existe: error claro
        var serialErr = Throws(() => new Melon.Terminal.SerialBackend("COM199", new Melon.Models.TermOptions()).StartAsync(80, 24).GetAwaiter().GetResult());
        Check("serie: un puerto que no existe da un error claro", serialErr.Contains("No existe el puerto COM199"), serialErr);

        // 12e) los tipos nuevos se guardan y se leen con sus opciones
        var store = new Melon.Services.SessionStore();
        var tn = Melon.Models.SessionNode.NewTelnet(); tn.Name = "switch"; tn.Host = "10.0.0.2";
        var sn = Melon.Models.SessionNode.NewSerial(); sn.Name = "consola"; sn.Host = "COM4"; sn.Term!.BaudRate = 115200; sn.Term.Parity = Melon.Models.SerialParity.Even;
        var ln = Melon.Models.SessionNode.NewLocal(); ln.Name = "wsl"; ln.Term!.Shell = "wsl"; ln.Term.Command = "-d Ubuntu";
        foreach (var n in new[] { tn, sn, ln }) Melon.Services.SessionStore.InsertSorted(store.Root, n);
        var file = Path.Combine(dataDir, "tipos.json");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(store.Root.Children));
        var back = System.Text.Json.JsonSerializer.Deserialize<List<Melon.Models.SessionNode>>(File.ReadAllText(file))!;
        var b1 = back.First(x => x.Name == "switch"); var b2 = back.First(x => x.Name == "consola"); var b3 = back.First(x => x.Name == "wsl");
        Check("tipos nuevos: se guardan con sus opciones", b1 is { Kind: Melon.Models.NodeKind.Telnet, Port: 23, Endpoint: "10.0.0.2" }
            && b2.Term is { BaudRate: 115200, Parity: Melon.Models.SerialParity.Even } && b2.Endpoint == "COM4 · 115200"
            && b3.Term is { Shell: "wsl", Command: "-d Ubuntu" } && b3.Endpoint == "WSL (Linux)");
        Check("tipos nuevos: duplicar copia las opciones aparte", sn.CloneSession() is var cl && cl.Term!.BaudRate == 115200 && !ReferenceEquals(cl.Term, sn.Term));
        Check("rápida: \"telnet host\" es Telnet en el 23",
            Melon.Dialogs.QuickConnectDialog.TryParseTarget("telnet 10.0.0.2", out var tk, out _, out var th, out var tp) && tk == Melon.Models.NodeKind.Telnet && th == "10.0.0.2" && tp == 23);

        // 12f) bloqueo
        var h = Melon.Services.AppLock.HashPassword("clave maestra");
        Check("bloqueo: la clave maestra se guarda como hash", !h.Contains("clave") && h.StartsWith("pbkdf2-sha256$"));
        Check("bloqueo: verifica la correcta y rechaza otras", Melon.Services.AppLock.VerifyPassword("clave maestra", h)
            && !Melon.Services.AppLock.VerifyPassword("Clave maestra", h) && !Melon.Services.AppLock.VerifyPassword("x", null));
        var s = Melon.Services.AppSettings.Current;
        s.AutoCheckUpdates = false;
        s.LockEnabled = true; s.LockUseHello = false; s.LockPasswordHash = h; // sin Hello: que no aparezca la ventana de Windows
        var mw = new Melon.MainWindow { Left = -3000, Top = 0, Width = 1000, Height = 640, ShowActivated = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
        mw.Show();
        await Task.Delay(500);
        var main = (System.Windows.FrameworkElement)mw.FindName("MainContent");
        var overlay = (System.Windows.FrameworkElement)mw.FindName("LockOverlay");
        Check("bloqueo: al abrir, Melon está bloqueado y el contenido oculto",
            mw.IsLocked && main.Visibility != System.Windows.Visibility.Visible && overlay.Visibility == System.Windows.Visibility.Visible);
        if (Environment.GetEnvironmentVariable("MELON_LOCK_SHOT") is { Length: > 0 } lockShot) Render(mw, lockShot);
        var pass = (System.Windows.Controls.PasswordBox)mw.FindName("LockPassBox");
        var click = typeof(Melon.MainWindow).GetMethod("PassUnlock_Click", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        pass.Password = "otra";
        click.Invoke(mw, [null, null]);
        Check("bloqueo: con una clave incorrecta sigue bloqueado", mw.IsLocked && ((System.Windows.FrameworkElement)mw.FindName("LockError")).Visibility == System.Windows.Visibility.Visible);
        pass.Password = "clave maestra";
        click.Invoke(mw, [null, null]);
        Check("bloqueo: con la clave correcta se desbloquea", !mw.IsLocked && main.Visibility == System.Windows.Visibility.Visible && overlay.Visibility != System.Windows.Visibility.Visible);
        mw.Lock();
        Check("bloqueo: Ctrl+L / bandeja bloquean de nuevo", mw.IsLocked);

        // Arrancó con Windows (ShowActivated = false), se maximizó y se ocultó en la bandeja: volver a mostrarla
        // tiraba InvalidOperationException.
        s.LockOnHide = false;
        mw.Hide();
        mw.WindowState = System.Windows.WindowState.Maximized;
        string? showError = null;
        try { mw.ShowFromTray(); } catch (Exception ex) { showError = ex.Message; }
        Check("bandeja: se vuelve a abrir maximizada aunque haya arrancado con Windows", showError == null && mw.IsVisible, showError);
        mw.WindowState = System.Windows.WindowState.Normal;
        mw.Left = -3000;
        s.LockOnHide = true;
        s.LockEnabled = false;
        s.CloseToTray = false; s.ConfirmCloseWithConnections = false;
        mw.Close();
    }

    // ------------------------------------------------------------ acceso con clave

    /// <summary>Archivos del servidor en memoria, para probar la instalación sin SFTP.</summary>
    sealed class MemFiles : Melon.Ssh.KeySetup.IRemoteFiles
    {
        public readonly Dictionary<string, string> Files = new();
        public readonly HashSet<string> Dirs = new() { "." };
        public readonly Dictionary<string, short> Modes = new();
        public int HomeMode;
        public bool Exists(string p) => Files.ContainsKey(p) || Dirs.Contains(p);
        public string ReadAllText(string p) => Files[p];
        public void AppendAllText(string p, string t) => Files[p] = Files.GetValueOrDefault(p, "") + t;
        public void CreateDirectory(string p) => Dirs.Add(p);
        public void Chmod(string p, short m) => Modes[p] = m;
        public int? Mode(string p) => p == "." ? HomeMode : null;
    }

    static async Task KeySetupTests(Melon.Models.SessionNode server, TestServer srv, string dataDir)
    {
        var K = typeof(Melon.Ssh.KeySetup);
        const string line = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIBlobDePrueba usuario@PC";

        // 11a) qué se agrega a authorized_keys
        Check("clave: archivo nuevo", Melon.Ssh.KeySetup.TextToAppend(null, line, null) == line + "\n");
        Check("clave: completa el salto de línea que falta", Melon.Ssh.KeySetup.TextToAppend("ssh-rsa AAAA otra", line, null) == "\n" + line + "\n");
        Check("clave: no la duplica (aunque cambie el comentario o tenga opciones)",
            Melon.Ssh.KeySetup.TextToAppend("from=\"1.2.3.4\" ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIBlobDePrueba otro-comentario\n", line, null) == null);
        Check("clave: una línea comentada no cuenta", Melon.Ssh.KeySetup.TextToAppend("# " + line + "\n", line, null) != null);
        Check("clave: limitar a una IP", Melon.Ssh.KeySetup.TextToAppend("", line, "200.1.2.3") == "from=\"200.1.2.3\" " + line + "\n");
        Check("clave: IPs válidas y no válidas", Melon.Ssh.KeySetup.IsValidFrom("200.1.2.3,10.0.0.*") && Melon.Ssh.KeySetup.IsValidFrom("2001:db8::1")
            && !Melon.Ssh.KeySetup.IsValidFrom("1.2.3.4\" command=\"rm -rf ~") && !Melon.Ssh.KeySetup.IsValidFrom("host malo"));

        // 11b) instalar: crea ~/.ssh, agrega al final sin pisar, permisos 700/600, avisa si la carpeta de usuario es escribible
        var fs = new MemFiles();
        var r1 = Melon.Ssh.KeySetup.Install(fs, line, null);
        Check("instalar: crea ~/.ssh y authorized_keys con la clave", !r1.AlreadyThere && fs.Dirs.Contains(".ssh") && fs.Files[".ssh/authorized_keys"] == line + "\n");
        Check("instalar: permisos 700 y 600", fs.Modes[".ssh"] == 700 && fs.Modes[".ssh/authorized_keys"] == 600 && r1.Warning == null);
        var r2 = Melon.Ssh.KeySetup.Install(fs, line, null);
        Check("instalar: la segunda vez no la repite", r2.AlreadyThere && fs.Files[".ssh/authorized_keys"] == line + "\n");
        var fs2 = new MemFiles { HomeMode = 0b000_010_000 };
        fs2.Dirs.Add(".ssh");
        fs2.Files[".ssh/authorized_keys"] = "ssh-rsa AAAAotra clave-que-ya-estaba";
        var r3 = Melon.Ssh.KeySetup.Install(fs2, line, "10.0.0.5");
        Check("instalar: conserva las claves que había", fs2.Files[".ssh/authorized_keys"] == "ssh-rsa AAAAotra clave-que-ya-estaba\nfrom=\"10.0.0.5\" " + line + "\n");
        Check("instalar: avisa si la carpeta de usuario la puede escribir el grupo", r3.Warning?.Contains("chmod go-w ~") == true, r3.Warning);

        // 11c) crear una clave ED25519 con passphrase (con el ssh-keygen de Windows, en una carpeta de prueba)
        if (Melon.Ssh.KeySetup.KeygenPath == null) { Console.WriteLine("      (sin ssh-keygen en esta PC: se saltean las pruebas de crear clave)"); return; }
        var keyDir = Path.Combine(dataDir, "claves");
        var keyPath = Path.Combine(keyDir, "id_ed25519");
        await Melon.Ssh.KeySetup.GenerateAsync(keyPath, "frase secreta", "prueba@melon");
        Check("crear: deja la clave y su .pub", File.Exists(keyPath) && File.Exists(keyPath + ".pub"));
        Check("crear: queda cifrada con la passphrase", Melon.Ssh.KeySetup.IsEncrypted(keyPath)
            && Melon.Ssh.KeySetup.CheckPassphrase(keyPath, "frase secreta") && !Melon.Ssh.KeySetup.CheckPassphrase(keyPath, "otra"));
        var pubLine = Melon.Ssh.KeySetup.PublicKeyLine(keyPath, "frase secreta");
        File.Move(keyPath + ".pub", keyPath + ".pub.bak");
        var derived = Melon.Ssh.KeySetup.PublicKeyLine(keyPath, "frase secreta");
        Check("crear: la línea pública sale del .pub, o se calcula de la privada igual",
            pubLine.StartsWith("ssh-ed25519 ") && Melon.Ssh.KeySetup.Blob(derived) == Melon.Ssh.KeySetup.Blob(pubLine), derived);
        File.Move(keyPath + ".pub.bak", keyPath + ".pub");
        Check("crear: nunca pisa una clave existente", Throws(() => Melon.Ssh.KeySetup.GenerateAsync(keyPath, "", "x").GetAwaiter().GetResult()).Contains("Ya existe"));

        // 11d) probar el ingreso sólo con la clave contra el servidor de prueba (FxSsh acepta ECDSA, no ED25519)
        var ecdsa = Path.Combine(keyDir, "id_ecdsa");
        var psi = new System.Diagnostics.ProcessStartInfo(Melon.Ssh.KeySetup.KeygenPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        foreach (var arg in new[] { "-t", "ecdsa", "-b", "256", "-f", ecdsa, "-N", "", "-q" }) psi.ArgumentList.Add(arg);
        using (var p = System.Diagnostics.Process.Start(psi)!) { p.StandardInput.Close(); await p.WaitForExitAsync(); }
        var connected = new Melon.Ssh.SshConnectParams { Host = server.Host, Port = server.Port, Username = User, Password = Pass };
        bool Trust(Renci.SshNet.Common.HostKeyEventArgs e) => true;
        var before = await Melon.Ssh.KeySetup.TestLoginAsync(connected, Trust, ecdsa, null);
        Check("probar: con la clave sin instalar, el servidor la rechaza", before?.Contains("no aceptó la clave") == true, before);
        srv.AcceptedKeys.Add(Melon.Ssh.KeySetup.Blob(Melon.Ssh.KeySetup.PublicKeyLine(ecdsa, null)));
        var after = await Melon.Ssh.KeySetup.TestLoginAsync(connected, Trust, ecdsa, null);
        Check("probar: instalada, entra sólo con la clave (sin contraseña)", after == null, after);
        var found = Melon.Ssh.KeySetup.FindKeys();
        Check("buscar claves: no falla aunque la carpeta tenga otras cosas", found != null);
    }

    // ------------------------------------------------------------ mRemoteNG

    static void MRemoteNgTests(string dataDir)
    {
        // "Protected" de un confCons.xml real recién instalado (mRemoteNG 1.77, GCM, 10000 iteraciones, sin contraseña maestra):
        // es "ThisIsNotProtected" cifrado con la contraseña de fábrica. Prueba el descifrado contra mRemoteNG de verdad.
        const string real = "3BLLHO3vM5H2iFf2sQqsUlXA7TtXfaMV5tu95RbuVnjWGvhQlMzdmb63jPLS9u4lFlY9jgeXaQhwMncWOthodw8g";
        var std = new Melon.Import.MRemoteNgImport.Cipher(true, 10000, Melon.Import.MRemoteNgImport.DefaultMasterPassword);
        Check("mRemoteNG: descifra un valor real", std.TryDecrypt(real) == "ThisIsNotProtected");
        var tampered = Convert.FromBase64String(real); tampered[40] ^= 1;
        Check("mRemoteNG: un dato alterado no pasa (tag GCM)", std.TryDecrypt(Convert.ToBase64String(tampered)) == null);

        string File(string attrs, string body) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<mrng:Connections xmlns:mrng=\"http://mremoteng.org\" Name=\"Conexiones\" " + attrs + " ConfVersion=\"2.7\">\n" + body + "\n</mrng:Connections>";
        string Body(Melon.Import.MRemoteNgImport.Cipher c) =>
            "<Node Name=\"Clientes\" Type=\"Container\" Username=\"heredado\" Domain=\"EMPRESA\" Password=\"" + c.Encrypt("clave-carpeta") + "\" Protocol=\"SSH2\">" +
            "  <Node Name=\"Interno\" Type=\"Container\" Username=\"\" InheritUsername=\"true\">" +
            "    <Node Name=\"web1\" Type=\"Connection\" Protocol=\"SSH2\" Hostname=\"10.1.1.1\" Port=\"2222\" Username=\"\" InheritUsername=\"true\" Password=\"" + c.Encrypt("s3cret-ñ") + "\" Descr=\"el web\" PuttySession=\"Default Settings\"/>" +
            "  </Node>" +
            "  <Node Name=\"escritorio\" Type=\"Connection\" Protocol=\"RDP\" Hostname=\"10.1.1.2\" Port=\"3389\" Username=\"admin\" Domain=\"\" InheritDomain=\"true\" Password=\"\" InheritPassword=\"true\"" +
            "        Resolution=\"Res1280x720\" RedirectClipboard=\"false\" RedirectDiskDrives=\"true\" RedirectPrinters=\"true\" RedirectSound=\"LeaveAtRemoteComputer\" ConnectToConsole=\"true\"/>" +
            "  <Node Name=\"pantalla\" Type=\"Connection\" Protocol=\"RDP\" Hostname=\"10.1.1.3\" Port=\"3390\" Username=\"\" Resolution=\"Fullscreen\" RedirectSound=\"DoNotPlay\"/>" +
            "  <Node Name=\"vacia\" Type=\"Container\"/>" +
            "</Node>" +
            "<Node Name=\"vnc\" Type=\"Connection\" Protocol=\"VNC\" Hostname=\"10.1.1.4\" Port=\"5901\" VNCViewOnly=\"true\" Password=\"" + c.Encrypt("vnc-clave") + "\"/>" +
            "<Node Name=\"tel\" Type=\"Connection\" Protocol=\"Telnet\" Hostname=\"10.1.1.5\" Port=\"23\"/>";

        // 1) GCM con la contraseña de fábrica
        var f1 = Path.Combine(dataDir, "confCons.xml");
        System.IO.File.WriteAllText(f1, File($"EncryptionEngine=\"AES\" BlockCipherMode=\"GCM\" KdfIterations=\"1000\" FullFileEncryption=\"false\" Protected=\"{new Melon.Import.MRemoteNgImport.Cipher(true, 1000, "mR3m").Encrypt("ThisIsNotProtected")}\"",
            Body(new Melon.Import.MRemoteNgImport.Cipher(true, 1000, "mR3m"))));
        var r = Melon.Import.MRemoteNgImport.Read(f1);
        var all = r.Sessions.Root.Descendants().ToList();
        var web = all.FirstOrDefault(n => n.Name == "web1");
        var esc = all.FirstOrDefault(n => n.Name == "escritorio");
        var pan = all.FirstOrDefault(n => n.Name == "pantalla");
        Check("mRemoteNG: carpetas anidadas", web?.Parent is { Name: "Interno", Parent.Name: "Clientes" } && esc?.Parent?.Name == "Clientes");
        Check("mRemoteNG: SSH con puerto, notas y usuario heredado de dos niveles arriba",
            web is { IsSsh: true, Host: "10.1.1.1", Port: 2222, Username: "heredado", Notes: "el web" });
        Check("mRemoteNG: contraseña descifrada y guardada como las de Melon",
            Melon.Services.Secret.Unprotect(web?.ProtectedPassword) == "s3cret-ñ");
        Check("mRemoteNG: RDP con dominio y contraseña heredados", esc is { IsRdp: true, Username: "EMPRESA\\admin" }
            && Melon.Services.Secret.Unprotect(esc.ProtectedPassword) == "clave-carpeta");
        Check("mRemoteNG: opciones RDP", esc?.Rdp is { Display: Melon.Models.RdpDisplay.Fixed, Width: 1280, Height: 720, Clipboard: false, Drives: true, Printers: true, Audio: Melon.Models.RdpAudio.Remote, Admin: true }
            && pan?.Rdp is { Display: Melon.Models.RdpDisplay.FullScreen, Audio: Melon.Models.RdpAudio.None, Admin: false } && pan.Port == 3390);
        var vncNode = all.FirstOrDefault(n => n.Name == "vnc");
        Check("mRemoteNG: VNC con puerto, sólo ver y contraseña", vncNode is { IsVnc: true, Host: "10.1.1.4", Port: 5901, Vnc.ViewOnly: true }
            && Melon.Services.Secret.Unprotect(vncNode.ProtectedPassword) == "vnc-clave");
        Check("mRemoteNG: Telnet se omite, la carpeta vacía no aparece",
            !r.Sessions.Skipped.ContainsKey("VNC") && r.Sessions.Skipped.ContainsKey("Telnet") && all.All(n => n.Name != "vacia"));
        Check("mRemoteNG: cuenta las contraseñas", r.Passwords == 3 && r.Sessions.Sessions == 4, $"{r.Passwords} / {r.Sessions.Sessions}");

        // 2) contraseña maestra propia + archivo completo cifrado
        var own = new Melon.Import.MRemoteNgImport.Cipher(true, 10000, "maestra");
        var f2 = Path.Combine(dataDir, "confCons-maestra.xml");
        System.IO.File.WriteAllText(f2, File($"EncryptionEngine=\"AES\" BlockCipherMode=\"GCM\" KdfIterations=\"10000\" FullFileEncryption=\"true\" Protected=\"{own.Encrypt("ThisIsProtected")}\"",
            own.Encrypt(Body(own))));
        Check("mRemoteNG: con contraseña maestra la pide", Throws(() => Melon.Import.MRemoteNgImport.Read(f2)) == "Hace falta la contraseña maestra.");
        Check("mRemoteNG: contraseña maestra equivocada", Throws(() => Melon.Import.MRemoteNgImport.Read(f2, "otra")) == "La contraseña maestra no es correcta.");
        var r2 = Melon.Import.MRemoteNgImport.Read(f2, "maestra");
        Check("mRemoteNG: archivo completo cifrado se lee con la contraseña correcta", r2.Sessions.Sessions == 4 && r2.Passwords == 3 && r2.CustomMaster);

        // 3) versiones viejas: AES-CBC con clave MD5
        var cbc = new Melon.Import.MRemoteNgImport.Cipher(false, 0, "mR3m");
        var f3 = Path.Combine(dataDir, "confCons-viejo.xml");
        System.IO.File.WriteAllText(f3, File($"Protected=\"{cbc.Encrypt("ThisIsNotProtected")}\"", Body(cbc)));
        var r3 = Melon.Import.MRemoteNgImport.Read(f3);
        Check("mRemoteNG: formato viejo (CBC)", r3.Passwords == 3 && Melon.Services.Secret.Unprotect(r3.Sessions.Root.Descendants().First(n => n.Name == "web1").ProtectedPassword) == "s3cret-ñ");

        Check("mRemoteNG: un XML que no es de mRemoteNG da un error claro",
            Throws(() => { System.IO.File.WriteAllText(f3, "<otra/>"); Melon.Import.MRemoteNgImport.Read(f3); }).Contains("No es un archivo de conexiones"));
    }

    static TEl T<TEl>(System.Windows.Window w, string name) where TEl : class => (TEl)w.FindName(name);

    static void Render(System.Windows.Window w, string file)
    {
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(w);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    /// <summary>Captura con PrintWindow (PW_RENDERFULLCONTENT): incluye lo que dibujan WebView2 y el control RDP.</summary>
    static void Capture(System.Windows.Window w, string file)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        GetWindowRect(hwnd, out var r);
        using var bmp = new System.Drawing.Bitmap(r.Right - r.Left, r.Bottom - r.Top);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            var hdc = g.GetHdc();
            PrintWindow(hwnd, hdc, 2);
            g.ReleaseHdc(hdc);
        }
        bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    struct RECT { public int Left, Top, Right, Bottom; }

    // ------------------------------------------------------------ helpers

    static void Check(string what, bool ok, string? detail = null)
    {
        Console.WriteLine($"{(ok ? "  ok " : "  MAL")}  {what}{(ok || detail == null ? "" : "  → " + detail)}");
        if (!ok) _fails++;
    }

    static string Throws(Action a)
    {
        try { a(); return ""; } catch (Exception ex) { return ex.Message; }
    }

    static async Task WaitFor(Func<bool> cond, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!cond() && DateTime.UtcNow < until) await Task.Delay(200);
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    /// <summary>Huella de la clave del servidor (conectando directo) y se la acepta con el nombre dado.</summary>
    static void Trust(string name, int port, int realPort)
    {
        using var c = new Renci.SshNet.SshClient("127.0.0.1", realPort, User, Pass);
        string? type = null, fp = null;
        c.HostKeyReceived += (_, e) => { type = e.HostKeyName; fp = "SHA256:" + e.FingerPrintSHA256; e.CanTrust = true; };
        c.Connect();
        c.Disconnect();
        Melon.Services.KnownHosts.Instance.Trust(name, port, type!, fp!);
    }

    static async Task<bool> EchoVia(int port, string text)
    {
        try
        {
            using var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, port);
            return await Roundtrip(c.GetStream(), text);
        }
        catch (Exception ex) { Console.WriteLine("      " + ex.Message); return false; }
    }

    static async Task<bool> Roundtrip(NetworkStream s, string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        await s.WriteAsync(data);
        var buf = new byte[data.Length];
        int got = 0;
        using var cts = new CancellationTokenSource(5000);
        while (got < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(got), cts.Token);
            if (n == 0) break;
            got += n;
        }
        return Encoding.UTF8.GetString(buf, 0, got) == text;
    }

    static async Task<bool> Refused(int port)
    {
        try
        {
            using var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, port);
            return false;
        }
        catch (SocketException) { return true; }
    }

    static async Task<bool> Socks5Echo(int port, string host, int destPort, string text)
    {
        try
        {
            using var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, port);
            var s = c.GetStream();
            await s.WriteAsync(new byte[] { 5, 1, 0 });           // versión 5, 1 método: sin auth
            var r = new byte[2]; await s.ReadExactlyAsync(r);
            if (r[1] != 0) return false;
            var h = Encoding.ASCII.GetBytes(host);
            var req = new List<byte> { 5, 1, 0, 3, (byte)h.Length };  // CONNECT a un nombre
            req.AddRange(h); req.Add((byte)(destPort >> 8)); req.Add((byte)destPort);
            await s.WriteAsync(req.ToArray());
            var head = new byte[4]; await s.ReadExactlyAsync(head);
            if (head[1] != 0) return false;
            int skip = head[3] switch { 1 => 4, 4 => 16, _ => s.ReadByte() } + 2;
            await s.ReadExactlyAsync(new byte[skip]);
            return await Roundtrip(s, text);
        }
        catch (Exception ex) { Console.WriteLine("      " + ex.Message); return false; }
    }

    // --------------------------------------------------- servidor SSH de prueba

    sealed class TestServer
    {
        private readonly string _name;
        private readonly Dictionary<string, int> _names;
        private readonly string _key = KeyGenerator.GenerateRsaKeyPem(2048);
        private SshServer _server = null!;
        private readonly List<Session> _sessions = new();
        private readonly List<TcpClient> _pipes = new();
        public int Port { get; }
        public int Sessions;
        public readonly List<string> Opened = new();
        /// <summary>Claves públicas (base64) que acepta además de la contraseña.</summary>
        public readonly HashSet<string> AcceptedKeys = new();

        public TestServer(string name, Dictionary<string, int> names)
        {
            _name = name;
            _names = names;
            Port = FreePort();
            Restart();
        }

        public void Restart()
        {
            _server = new SshServer(new StartingInfo(IPAddress.Loopback, Port, "SSH-2.0-MelonTest"));
            _server.AddHostKey("rsa-sha2-256", _key);
            _server.ConnectionAccepted += (_, session) =>
            {
                lock (_sessions) _sessions.Add(session);
                session.ServiceRegistered += (_, service) =>
                {
                    if (service is UserAuthService ua)
                        ua.UserAuth += (_, e) => e.Result = e.Username == User && (e.AuthMethod == "password" && e.Password == Pass
                            || e.AuthMethod == "publickey" && e.Key != null && AcceptedKeys.Contains(Convert.ToBase64String(e.Key)));
                    else if (service is ConnectionService cs)
                    {
                        Interlocked.Increment(ref Sessions);
                        cs.CommandOpened += OnCommand;
                        cs.TcpForwardRequest += OnDirectTcpIp;
                        cs.TcpForwardRequestReceived += (_, e) => e.Accepted = true; // tcpip-forward (túnel remoto)
                    }
                };
            };
            _server.Start();
        }

        public void Stop()
        {
            lock (_sessions)
            {
                foreach (var s in _sessions) { try { s.Disconnect(DisconnectReason.ByApplication, "apagado"); } catch { } }
                _sessions.Clear();
            }
            _server.Stop();
            _server.Dispose();
            // como un sshd real que se apaga: se cortan también las conexiones que había abierto hacia adentro
            lock (_pipes) { foreach (var p in _pipes) p.Dispose(); _pipes.Clear(); }
        }

        private void OnCommand(object? sender, CommandRequestedArgs e)
        {
            e.Agreed = true;
            var ch = e.Channel;
            if (e.ShellType == "exec")
            {
                var answer = e.CommandText == "hostname" ? _name + "\n" : "?\n";
                Task.Run(async () =>
                {
                    await Task.Delay(50);
                    ch.SendData(Encoding.UTF8.GetBytes(answer));
                    ch.SendEof();
                    ch.SendClose(0);
                });
                return;
            }
            // shell: un eco con prompt, suficiente para ver la terminal andando
            Task.Run(async () =>
            {
                await Task.Delay(100);
                ch.SendData(Encoding.UTF8.GetBytes($"Shell de prueba en {_name} (eco)\r\n{_name}$ "));
            });
            ch.DataReceived += (_, data) =>
            {
                var text = Encoding.UTF8.GetString(data.Span).Replace("\r", $"\r\n{_name}$ ");
                ch.SendData(Encoding.UTF8.GetBytes(text));
            };
        }

        /// <summary>direct-tcpip: el cliente pide llegar a host:port desde este servidor.</summary>
        private void OnDirectTcpIp(object? sender, TcpRequestArgs e)
        {
            lock (Opened) Opened.Add($"{e.Host}:{e.Port}");
            var ch = e.Channel;
            var port = _names.TryGetValue(e.Host, out var p) && p == e.Port ? p
                : e.Host is "127.0.0.1" or "localhost" ? e.Port : -1;
            var tcp = new TcpClient();
            try
            {
                if (port < 0) throw new SocketException((int)SocketError.HostNotFound);
                tcp.Connect(IPAddress.Loopback, port);
            }
            catch
            {
                ch.SendClose(null);
                return;
            }
            lock (_pipes) _pipes.Add(tcp);
            var stream = tcp.GetStream();
            ch.DataReceived += (_, data) => { try { stream.Write(data.Span); } catch { } };
            ch.EofReceived += (_, _) => { try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { } };
            ch.CloseReceived += (_, _) => tcp.Dispose();
            Task.Run(async () =>
            {
                var buf = new byte[16 * 1024];
                try
                {
                    int n;
                    while ((n = await stream.ReadAsync(buf)) > 0) ch.SendData(buf.AsMemory(0, n).ToArray());
                }
                catch { }
                try { ch.SendEof(); ch.SendClose(null); } catch { }
            });
        }
    }

    // ---------------------------------------------------------- eco (la "base")

    static class EchoServer
    {
        public static int Accepted;

        public static int Start()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var c = await l.AcceptTcpClientAsync();
                    Interlocked.Increment(ref Accepted);
                    _ = Task.Run(async () =>
                    {
                        using (c)
                        {
                            var s = c.GetStream();
                            var buf = new byte[4096];
                            int n;
                            try { while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n));
                            } catch { }
                        }
                    });
                }
            });
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
    }
}
