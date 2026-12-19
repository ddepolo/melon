using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Melon.Files;

/// <summary>Una transferencia (subida o bajada, de uno o varios archivos) que se muestra con progreso.</summary>
public sealed class TransferItem : INotifyPropertyChanged
{
    private string _title = "";
    private string _detail = "";
    private double _percent;
    private bool _isRunning = true;
    private long _total;
    private long _done;
    private DateTime _started = DateTime.Now;

    public CancellationTokenSource Cts { get; } = new();

    public string Title { get => _title; set { _title = value; On(); } }
    public string Detail { get => _detail; set { _detail = value; On(); } }
    public double Percent { get => _percent; private set { _percent = value; On(); } }
    public bool IsRunning { get => _isRunning; private set { _isRunning = value; On(); } }

    public long Total
    {
        get => _total;
        set { _total = value; Update(); }
    }

    public void Begin() => _started = DateTime.Now;

    /// <summary>Bytes transferidos en total (sumando archivos anteriores).</summary>
    public void Report(long done)
    {
        _done = done;
        Update();
    }

    private void Update()
    {
        Percent = _total > 0 ? Math.Min(100, _done * 100.0 / _total) : 0;
        var secs = Math.Max((DateTime.Now - _started).TotalSeconds, 0.1);
        var speed = _done / secs;
        Detail = $"{RemoteItem.FormatSize(_done)} de {RemoteItem.FormatSize(_total)} · {RemoteItem.FormatSize((long)speed)}/s";
    }

    public void Complete(string detail)
    {
        Percent = 100;
        IsRunning = false;
        Detail = detail;
    }

    public void Fail(string detail)
    {
        IsRunning = false;
        Detail = detail;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void On([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new(n));
}
