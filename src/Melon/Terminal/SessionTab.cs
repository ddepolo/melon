using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Melon.Models;

namespace Melon.Terminal;

public enum TabState { Connecting, Connected, Disconnected }

/// <summary>
/// Una pestaña de conexión (SSH o Escritorio remoto): sesión, estado y el contenido que se pone en la ventana.
/// El contenido (<see cref="Root"/>) se puede mover a otra ventana sin cortar la conexión.
/// </summary>
public abstract class SessionTab : INotifyPropertyChanged, IDisposable
{
    private static readonly Brush ConnectingBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0xC0, 0x7B)));
    private static readonly Brush ConnectedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0xC3, 0x6E)));
    private static readonly Brush DisconnectedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF1, 0x4C, 0x4C)));

    private TabState _state = TabState.Connecting;
    private string _title;

    protected SessionTab(SessionNode node, string title)
    {
        Node = node;
        _title = title;
        lock (s_all)
        {
            s_all.RemoveAll(w => !w.TryGetTarget(out _));
            s_all.Add(new WeakReference<SessionTab>(this));
        }
    }

    // ------------------------------------------------------------ color

    private static readonly List<WeakReference<SessionTab>> s_all = new();

    static SessionTab()
    {
        SessionNode.ColorsChanged += () =>
        {
            List<SessionTab> tabs;
            lock (s_all) tabs = s_all.Select(w => w.TryGetTarget(out var t) ? t : null).OfType<SessionTab>().ToList();
            foreach (var t in tabs) t.OnPropertyChanged(nameof(ColorBrush));
        };
    }

    /// <summary>Color de la sesión (o de su carpeta) en el árbol; null = sin color.</summary>
    public virtual Brush? ColorBrush => (Services.SessionStore.Main?.FindSession(Node.Id) ?? Node).ColorBrush;

    public SessionNode Node { get; private set; }

    /// <summary>¿La sesión está en el árbol? (false = conexión rápida o del historial, sin guardar).</summary>
    public Func<bool> IsSaved { get; set; } = () => true;

    /// <summary>Ventana a usar como dueña de los diálogos (cambia si se mueve la pestaña).</summary>
    public Func<Window?> OwnerWindow { get; set; } = () => Application.Current.MainWindow;

    /// <summary>Se conectó; el argumento es el usuario efectivo (el de la sesión o el tecleado).</summary>
    public event Action<string>? Connected;

    /// <summary>Se guardó una credencial en la sesión: hay que persistir el árbol.</summary>
    public event Action? SessionChanged;

    protected void RaiseConnected(string user) => Connected?.Invoke(user);
    protected void RaiseSessionChanged() => SessionChanged?.Invoke();

    /// <summary>Usuario con el que se conectó (el de la sesión o el que se pidió al conectar).</summary>
    public abstract string? EffectiveUser { get; }

    /// <summary>Contraseña usada en esta pestaña (sólo en memoria), para ofrecer guardarla.</summary>
    public abstract string? SessionPassword { get; }

    /// <summary>Contenido de la pestaña. Es lo que se pone en la ventana.</summary>
    public abstract FrameworkElement Root { get; }

    /// <summary>¿Tiene panel de archivos (SFTP)?</summary>
    public virtual bool SupportsFiles => false;

    public virtual bool FilesVisible { get => false; set { } }

    /// <summary>¿Se está guardando la salida en un archivo? (sólo terminales SSH).</summary>
    public virtual bool IsLogging => false;

    /// <summary>El usuario puso el foco en esta pestaña (clic o teclado), para saber qué panel está activo al dividir.</summary>
    public event Action<SessionTab>? Activated;
    protected void RaiseActivated() => Activated?.Invoke(this);

    public abstract Task ConnectAsync();
    public abstract void Disconnect();

    /// <summary>Lleva el foco del teclado a la terminal o al escritorio remoto.</summary>
    public abstract void Focus();

    /// <summary>Mover a otra ventana. Paso 1, con la pestaña todavía visible.</summary>
    public virtual Task PrepareMoveAsync() => Task.CompletedTask;

    /// <summary>Paso 2: <see cref="Root"/> ya está fuera de la ventana vieja.</summary>
    public virtual void CompleteMove() { }

    public abstract void Dispose();

    /// <summary>La sesión rápida se guardó: la pestaña pasa a referirse a la sesión guardada.</summary>
    public void AdoptNode(SessionNode saved)
    {
        Node = saved;
        OnPropertyChanged(nameof(Node));
        OnPropertyChanged(nameof(StateText));
    }

    public override string ToString() => Title; // nombre para accesibilidad / UI Automation

    public string Title
    {
        get => _title;
        set { _title = value; OnPropertyChanged(); }
    }

    public TabState State
    {
        get => _state;
        protected set { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(StateBrush)); OnPropertyChanged(nameof(StateText)); }
    }

    public Brush StateBrush => _state switch
    {
        TabState.Connected => ConnectedBrush,
        TabState.Connecting => ConnectingBrush,
        _ => DisconnectedBrush,
    };

    public virtual string StateText => _state switch
    {
        TabState.Connected => $"Conectado a {Node.Endpoint}",
        TabState.Connecting => $"Conectando a {Node.Endpoint}…",
        _ => "Desconectado",
    };

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new(n));
}
