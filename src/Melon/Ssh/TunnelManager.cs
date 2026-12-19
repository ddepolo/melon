using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Melon.Models;
using Melon.Services;
using Renci.SshNet;

namespace Melon.Ssh;

public enum TunnelState { Stopped, Starting, Active, Error }

/// <summary>Un túnel guardado y su estado en esta PC (lo muestra la ventana de túneles).</summary>
public sealed class TunnelEntry : INotifyPropertyChanged
{
    private TunnelState _state;
    private string? _message;
    private int _connections;

    internal TunnelEntry(SessionNode session, TunnelSpec spec) { Session = session; Spec = spec; }

    public SessionNode Session { get; internal set; }
    public TunnelSpec Spec { get; internal set; }

    /// <summary>El usuario lo quiere prendido (si se corta la conexión, se reintenta).</summary>
    internal bool Wanted { get; set; }
    internal ForwardedPort? Port { get; set; }

    public TunnelState State
    {
        get => _state;
        internal set { _state = value; Changed(); Changed(nameof(StateText)); Changed(nameof(IsRunning)); Changed(nameof(CanStart)); }
    }

    public string? Message
    {
        get => _message;
        internal set { _message = value; Changed(); Changed(nameof(StateText)); }
    }

    public int Connections
    {
        get => _connections;
        internal set { _connections = value; Changed(); Changed(nameof(StateText)); }
    }

    public bool IsRunning => _state is TunnelState.Active or TunnelState.Starting;
    public bool CanStart => !IsRunning;

    public string StateText => _state switch
    {
        TunnelState.Starting => Message ?? "Conectando…",
        TunnelState.Active => _connections == 0 ? "Activo" : $"Activo · {_connections} conexión(es)",
        TunnelState.Error => Message ?? "Error",
        _ => "Detenido",
    };

    internal void Refresh() => Changed(string.Empty);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new(n));
}

/// <summary>
/// Levanta los túneles guardados en las sesiones. Cada sesión con túneles prendidos tiene una conexión
/// SSH propia (sin terminal), así los túneles siguen aunque se cierren las pestañas y Melon esté en la
/// bandeja. Si la conexión se corta, se reintenta sola con las mismas credenciales.
/// Todo se usa desde el hilo de UI.
/// </summary>
public sealed class TunnelManager
{
    public static TunnelManager Instance { get; } = new();

    private sealed class Host
    {
        public required SessionNode Node;
        public SshClient? Client;
        public JumpChain? Jump;
        public SshConnectParams? Params;
        public Task? Connecting;
        public int Retries;
        public string Sig = "";
        public DispatcherTimer? RetryTimer;
        public bool Connected => Client?.IsConnected == true && (Jump == null || Jump.IsConnected);
    }

    private readonly Dictionary<string, Host> _hosts = new();
    private Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private Func<Window?> _owner = () => Application.Current?.MainWindow;
    private SessionStore? _store;
    private DispatcherTimer? _health;

    public ObservableCollection<TunnelEntry> Entries { get; } = new();

    /// <summary>Cambió la cantidad de túneles activos.</summary>
    public event Action? ActiveChanged;

    public int ActiveCount => Entries.Count(e => e.State == TunnelState.Active);
    public int RunningCount => Entries.Count(e => e.Wanted);

    public void Attach(SessionStore store, Dispatcher dispatcher, Func<Window?> owner)
    {
        _store = store;
        _dispatcher = dispatcher;
        _owner = owner;
        store.Saved += Refresh;
        Refresh();
        // por si una conexión muere sin avisar (suspensión de la PC, red caída)
        _health = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) => CheckHealth(), dispatcher);
        _health.Start();
    }

    // ------------------------------------------------------------- lista

    /// <summary>Alinea la lista con los túneles guardados (se llama al guardar sesiones o al sincronizar).</summary>
    public void Refresh()
    {
        if (_store == null) return;
        var current = new Dictionary<string, (SessionNode node, TunnelSpec spec)>();
        foreach (var n in _store.Root.Descendants())
            if (!n.IsFolder && n.Tunnels != null)
                foreach (var t in n.Tunnels)
                    current.TryAdd(t.Id, (n, t));

        foreach (var e in Entries.ToList())
        {
            if (!current.TryGetValue(e.Spec.Id, out var c))
            {
                StopCore(e);
                Entries.Remove(e);
                continue;
            }
            var changed = !e.Spec.SameAs(c.spec) || e.Session != c.node;
            e.Session = c.node;
            e.Spec = c.spec;
            e.Refresh();
            if (changed && e.Wanted)
            {
                // cambió el túnel: se rearma con los datos nuevos
                StopCore(e);
                _ = StartAsync(e);
            }
        }
        foreach (var (id, c) in current)
            if (Entries.All(e => e.Spec.Id != id))
                Entries.Add(new TunnelEntry(c.node, c.spec));

        // orden: por sesión y nombre
        var sorted = Entries.OrderBy(e => e.Session.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.Spec.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            var old = Entries.IndexOf(sorted[i]);
            if (old != i) Entries.Move(old, i);
        }

        // se editaron los datos de conexión de una sesión con túneles prendidos: reconectar
        foreach (var h in _hosts.Values.ToList())
        {
            if (h.Client == null || h.Sig == Signature(h.Node)) continue;
            var wanted = Entries.Where(e => e.Wanted && e.Session.Id == h.Node.Id).ToList();
            foreach (var e in wanted) StopCore(e);
            DropHost(h);
            foreach (var e in wanted) _ = StartAsync(e);
        }

        // conexiones de sesiones que ya no tienen túneles prendidos
        foreach (var h in _hosts.Values.ToList())
            if (!Entries.Any(e => e.Wanted && e.Session.Id == h.Node.Id)) DropHost(h);
        ActiveChanged?.Invoke();
    }

    public IEnumerable<TunnelEntry> ForSession(SessionNode node) => Entries.Where(e => e.Session.Id == node.Id);

    // ----------------------------------------------------------- arrancar

    /// <summary>Túneles automáticos: al abrir Melon o al conectar una sesión (con sus credenciales, si se conocen).</summary>
    public void StartAuto(TunnelStart when, SessionNode? node = null, SshConnectParams? known = null)
    {
        foreach (var e in Entries.ToList())
        {
            if (e.Spec.Start != when || e.Wanted) continue;
            if (node != null && e.Session.Id != node.Id) continue;
            _ = StartAsync(e, known);
        }
    }

    public async Task StartAsync(TunnelEntry e, SshConnectParams? known = null)
    {
        if (e.Wanted && e.IsRunning) return;
        e.Wanted = true;
        e.Message = null;
        e.Connections = 0;
        e.State = TunnelState.Starting;
        ActiveChanged?.Invoke();
        try
        {
            var host = await EnsureHostAsync(e.Session, known);
            if (!e.Wanted) return; // lo detuvieron mientras conectaba
            await OpenPortAsync(host, e);
            e.Message = null;
            e.State = TunnelState.Active;
        }
        catch (Exception ex)
        {
            if (!e.Wanted) return;
            e.Wanted = false;
            e.Port = null;
            e.Message = ex is OperationCanceledException ? "Cancelado" : Describe(ex, e.Spec);
            e.State = TunnelState.Error;
            if (_hosts.TryGetValue(e.Session.Id, out var h) && !Entries.Any(x => x.Wanted && x.Session.Id == h.Node.Id))
                DropHost(h);
        }
        ActiveChanged?.Invoke();
    }

    public void Stop(TunnelEntry e)
    {
        StopCore(e);
        e.Message = null;
        e.State = TunnelState.Stopped;
        if (_hosts.TryGetValue(e.Session.Id, out var h) && !Entries.Any(x => x.Wanted && x.Session.Id == h.Node.Id))
            DropHost(h);
        ActiveChanged?.Invoke();
    }

    public void StopAll()
    {
        foreach (var e in Entries) { StopCore(e); e.State = TunnelState.Stopped; }
        foreach (var h in _hosts.Values.ToList()) DropHost(h);
        ActiveChanged?.Invoke();
    }

    private void StopCore(TunnelEntry e)
    {
        e.Wanted = false;
        var port = e.Port;
        e.Port = null;
        if (port == null) return;
        _hosts.TryGetValue(e.Session.Id, out var h);
        var client = h?.Client;
        // Stop() espera a que terminen los canales abiertos: en segundo plano para no trabar la ventana
        _ = Task.Run(() =>
        {
            try { port.Stop(); } catch { }
            try { client?.RemoveForwardedPort(port); } catch { }
            try { port.Dispose(); } catch { }
        });
    }

    // --------------------------------------------------------- conexiones

    private async Task<Host> EnsureHostAsync(SessionNode node, SshConnectParams? known)
    {
        if (!_hosts.TryGetValue(node.Id, out var h))
            _hosts[node.Id] = h = new Host { Node = node };
        h.Node = node;
        if (h.Connected) return h;
        if (h.Connecting != null) { await h.Connecting; if (h.Connected) return h; }

        var task = ConnectHostAsync(h, known, interactive: true);
        h.Connecting = task;
        try { await task; }
        finally { if (h.Connecting == task) h.Connecting = null; }
        return h;
    }

    private async Task ConnectHostAsync(Host h, SshConnectParams? known, bool interactive)
    {
        CloseClient(h);
        var node = h.Node;
        // interactivo: se pregunta lo que falte; reintento automático: sólo lo ya conocido
        CredentialSource creds = interactive
            ? DialogCredentials.Create(_dispatcher, _owner)
            : (_, force) => Task.FromResult(force ? null : h.Params);

        string host = node.Host;
        int port = node.Port;
        if (node.JumpId != null)
        {
            h.Jump = await JumpChain.OpenAsync(node, creds, _dispatcher, _owner);
            var jump = h.Jump;
            jump.Lost += reason => _dispatcher.BeginInvoke(() => { if (h.Jump == jump) OnHostLost(h, reason); });
            host = jump.Host;
            port = jump.Port;
        }
        var (client, p) = await JumpChain.ConnectClientAsync(node, host, port, creds, _dispatcher, _owner,
            CancellationToken.None, known ?? h.Params);
        h.Client = client;
        h.Params = p;
        h.Sig = Signature(node);
        h.Retries = 0;
        if (interactive) DialogCredentials.Remember(node, p);
        client.ErrorOccurred += (_, e) => _dispatcher.BeginInvoke(() => { if (h.Client == client) OnHostLost(h, e.Exception.Message); });
    }

    private async Task OpenPortAsync(Host h, TunnelEntry e)
    {
        var s = e.Spec;
        var client = h.Client ?? throw new InvalidOperationException("Sin conexión.");
        ForwardedPort port = s.Kind switch
        {
            TunnelKind.Local => new ForwardedPortLocal(LocalBind(s.BindHost), (uint)s.BindPort, s.DestHost, (uint)s.DestPort),
            TunnelKind.Dynamic => new ForwardedPortDynamic(LocalBind(s.BindHost), (uint)s.BindPort),
            _ => new ForwardedPortRemote(RemoteBind(s.BindHost), (uint)s.BindPort, ResolveLocal(s.DestHost), (uint)s.DestPort),
        };
        port.RequestReceived += (_, _) => _dispatcher.BeginInvoke(() => { if (e.Port == port) e.Connections++; });
        port.Exception += (_, ex) => _dispatcher.BeginInvoke(() =>
        {
            // un destino que no responde no tira abajo el túnel: sólo se avisa
            if (e.Port == port && e.State == TunnelState.Active) e.Message = ex.Exception.Message;
        });
        client.AddForwardedPort(port);
        try
        {
            // el remoto espera la respuesta del servidor: fuera del hilo de UI
            await Task.Run(port.Start);
        }
        catch
        {
            try { client.RemoveForwardedPort(port); } catch { }
            port.Dispose();
            throw;
        }
        e.Port = port;
        if (!e.Wanted) StopCore(e); // lo detuvieron mientras arrancaba
    }

    private void OnHostLost(Host h, string? reason)
    {
        if (!_hosts.ContainsValue(h)) return;
        CloseClient(h);
        var wanted = Entries.Where(e => e.Wanted && e.Session.Id == h.Node.Id).ToList();
        if (wanted.Count == 0) { DropHost(h); return; }
        foreach (var e in wanted)
        {
            e.Port = null;
            e.Message = "Se cortó la conexión. Reintentando…";
            e.State = TunnelState.Starting;
        }
        ActiveChanged?.Invoke();
        ScheduleRetry(h, reason);
    }

    private void ScheduleRetry(Host h, string? reason)
    {
        h.RetryTimer?.Stop();
        if (h.Params == null || h.Retries >= 30)
        {
            FailHost(h, reason ?? "Se cortó la conexión.");
            return;
        }
        var delay = TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(h.Retries, 4))));
        h.Retries++;
        h.RetryTimer = new DispatcherTimer(delay, DispatcherPriority.Background, async (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            if (!_hosts.ContainsValue(h)) return;
            var wanted = Entries.Where(e => e.Wanted && e.Session.Id == h.Node.Id).ToList();
            if (wanted.Count == 0) { DropHost(h); return; }
            try
            {
                await ConnectHostAsync(h, null, interactive: false);
                foreach (var e in wanted)
                {
                    if (!e.Wanted) continue;
                    try
                    {
                        await OpenPortAsync(h, e);
                        e.Message = null;
                        e.State = TunnelState.Active;
                    }
                    catch (Exception ex)
                    {
                        e.Wanted = false;
                        e.Message = Describe(ex, e.Spec);
                        e.State = TunnelState.Error;
                    }
                }
                ActiveChanged?.Invoke();
            }
            catch (Renci.SshNet.Common.SshAuthenticationException ex) { FailHost(h, ex.Message); }
            catch (Exception ex)
            {
                foreach (var e in wanted) e.Message = $"Sin conexión ({ex.Message}). Reintento {h.Retries}…";
                ScheduleRetry(h, ex.Message);
            }
        }, _dispatcher);
        h.RetryTimer.Start();
    }

    private void FailHost(Host h, string reason)
    {
        foreach (var e in Entries.Where(e => e.Wanted && e.Session.Id == h.Node.Id))
        {
            e.Wanted = false;
            e.Port = null;
            e.Message = "Se cortó: " + reason;
            e.State = TunnelState.Error;
        }
        DropHost(h);
        ActiveChanged?.Invoke();
    }

    private void CheckHealth()
    {
        foreach (var h in _hosts.Values.ToList())
            if (h.Connecting == null && h.Client != null && !h.Connected && h.RetryTimer?.IsEnabled != true)
                OnHostLost(h, "La conexión dejó de responder.");
    }

    private static void CloseClient(Host h)
    {
        var client = h.Client;
        var jump = h.Jump;
        h.Client = null;
        h.Jump = null;
        if (client == null && jump == null) return;
        _ = Task.Run(() =>
        {
            if (client != null)
            {
                try { foreach (var f in client.ForwardedPorts.ToList()) { try { f.Stop(); } catch { } } } catch { }
                try { if (client.IsConnected) client.Disconnect(); } catch { }
                try { client.Dispose(); } catch { }
            }
            jump?.Dispose();
        });
    }

    private void DropHost(Host h)
    {
        h.RetryTimer?.Stop();
        CloseClient(h);
        _hosts.Remove(h.Node.Id);
    }

    // ------------------------------------------------------------ helpers

    private static string Signature(SessionNode n) => $"{n.Host}|{n.Port}|{n.Username}|{n.Auth}|{n.KeyFile}|{n.JumpId}";

    private static string LocalBind(string? bind) => string.IsNullOrWhiteSpace(bind) || bind == "localhost" ? "127.0.0.1" : bind.Trim();

    private static IPAddress RemoteBind(string? bind) =>
        string.IsNullOrWhiteSpace(bind) || bind is "localhost" or "127.0.0.1" ? IPAddress.Loopback
        : bind is "0.0.0.0" or "*" ? IPAddress.Any
        : IPAddress.TryParse(bind, out var a) ? a : IPAddress.Loopback;

    /// <summary>Destino de un túnel remoto (visto desde esta PC): preferir IPv4.</summary>
    private static IPAddress ResolveLocal(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host == "localhost") return IPAddress.Loopback;
        if (IPAddress.TryParse(host, out var a)) return a;
        var all = Dns.GetHostAddresses(host);
        return all.FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) ?? all.First();
    }

    private static string Describe(Exception ex, TunnelSpec s)
    {
        if (ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } || ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
            return $"El puerto {s.BindPort} ya está en uso en esta PC.";
        if (ex is SocketException { SocketErrorCode: SocketError.AccessDenied })
            return $"Windows no deja usar el puerto {s.BindPort} (reservado o sin permiso).";
        if (s.Kind == TunnelKind.Remote && ex is Renci.SshNet.Common.SshException && ex.Message.Contains("forward", StringComparison.OrdinalIgnoreCase))
            return $"El servidor rechazó escuchar en el puerto {s.BindPort} (¿en uso o no permitido?).";
        return ex switch
        {
            Renci.SshNet.Common.SshOperationTimeoutException => "Tiempo de espera agotado.",
            Renci.SshNet.Common.SshAuthenticationException => "Autenticación rechazada.",
            _ => ex.Message,
        };
    }
}
