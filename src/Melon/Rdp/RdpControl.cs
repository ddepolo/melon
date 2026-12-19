using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Melon.Rdp;

/// <summary>
/// Control de Escritorio Remoto de Windows (mstscax.dll, el mismo que usa mstsc) alojado como ActiveX.
/// Se maneja por IDispatch (dynamic): no hace falta generar ensamblados de interop.
/// </summary>
public sealed class RdpControl : AxHost
{
    /// <summary>MsRdpClient9NotSafeForScripting: Windows 8.1 / Server 2012 R2 en adelante.</summary>
    private const string Clsid = "8b918b82-7985-4c24-89df-c33ad2bbfbcd";

    private ConnectionPointCookie? _cookie;
    private readonly EventSink _sink;

    public RdpControl() : base(Clsid)
    {
        _sink = new EventSink(this);
    }

    /// <summary>El objeto COM (IMsRdpClient9). Null hasta que se crea la ventana del control.</summary>
    public dynamic? Ocx => GetOcx();

    // ---- eventos (llegan en el hilo de la UI)
    public event Action? Connecting;
    public event Action? ConnectedEvt;
    public event Action? LoginComplete;
    public event Action<int>? Disconnected;
    public event Action<int>? FatalError;
    public event Action<int>? LogonError;
    public event Action? LeaveFullScreen;

    protected override void CreateSink()
    {
        try { _cookie = new ConnectionPointCookie(GetOcx()!, _sink, typeof(IMsTscAxEvents)); }
        catch { _cookie = null; }
    }

    protected override void DetachSink()
    {
        try { _cookie?.Disconnect(); } catch { }
        _cookie = null;
    }

    /// <summary>Pone la contraseña (IMsTscNonScriptable no es accesible por IDispatch).</summary>
    public void SetPassword(string password)
    {
        if (GetOcx() is IMsTscNonScriptable ns) ns.ClearTextPassword(password);
    }

    /// <summary>Texto del sistema para un código de desconexión (en el idioma de Windows).</summary>
    public string? DescribeDisconnect(int reason)
    {
        try
        {
            var ocx = Ocx;
            if (ocx == null) return null;
            int ext = ocx.ExtendedDisconnectReason;
            string text = ocx.GetErrorDescription((uint)reason, (uint)ext);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch { return null; }
    }

    // El control a veces se lleva el foco del teclado; WPF lo maneja con WindowsFormsHost.

    [ComImport, Guid("336d5562-efa8-482e-8cb3-c5c0fc7a7db6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IMsTscAxEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(3)] void OnLoginComplete();
        [DispId(4)] void OnDisconnected(int discReason);
        [DispId(6)] void OnLeaveFullScreenMode();
        [DispId(10)] void OnFatalError(int errorCode);
        [DispId(22)] void OnLogonError(int lError);
    }

    [ComImport, Guid("c1e6743a-41c1-4a74-832a-0dd06c1c7a0e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsTscNonScriptable
    {
        // primer método de la vtable (después de IUnknown): [propput] ClearTextPassword
        void ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string value);
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class EventSink(RdpControl owner) : IMsTscAxEvents
    {
        public void OnConnecting() => owner.Connecting?.Invoke();
        public void OnConnected() => owner.ConnectedEvt?.Invoke();
        public void OnLoginComplete() => owner.LoginComplete?.Invoke();
        public void OnDisconnected(int discReason) => owner.Disconnected?.Invoke(discReason);
        public void OnLeaveFullScreenMode() => owner.LeaveFullScreen?.Invoke();
        public void OnFatalError(int errorCode) => owner.FatalError?.Invoke(errorCode);
        public void OnLogonError(int lError) => owner.LogonError?.Invoke(lError);
    }
}
