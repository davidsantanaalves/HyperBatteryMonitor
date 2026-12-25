using System.Diagnostics;

namespace HyperXBatteryTray.Devices;

/// <summary>
/// Read-only Bluetooth transport that implements the existing monitor contract.
/// Connect() never blocks the UI waiting for Windows device enumeration:
/// a positive connection state is reported only after a valid battery reading.
/// </summary>
internal sealed class BluetoothBatteryDevice : IHyperXDevice
{
    private readonly string _model;
    private readonly object _sync = new();
    private CancellationTokenSource? _session;
    private readonly SemaphoreSlim _queryLock = new(1, 1);
    private Task<int?>? _initialRead;
    private DateTime _lastReadUtc;
    private const int CachedBatterySeconds = 12;
    private volatile int _battery = -1;
    private volatile bool _connected;
    private volatile bool _disposed;

    internal BluetoothBatteryDevice(string model) => _model = model;

    internal bool HasPendingDiscovery
    {
        get
        {
            lock (_sync) return _initialRead is { IsCompleted: false };
        }
    }

    public string Name => _model;
    public ushort VendorId => 0;
    public ushort ProductId => 0;
    public bool IsConnected => _connected;
    public int Battery => _battery;
    public bool IsCharging => false; // Not inferred without an explicit Windows charging property.
    public bool IsMicrophoneMuted => false;
    public bool IsMicrophoneMuteStateKnown => false;
    public bool SupportsMicrophoneMuteMonitoring => false;

    public event EventHandler<int>? BatteryChanged;
    public event EventHandler<bool>? ChargingChanged { add { } remove { } }
    public event EventHandler<bool>? MicrophoneMuteChanged { add { } remove { } }

    public bool Connect()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (_connected) return true;
            if (_initialRead == null)
            {
                _session = new CancellationTokenSource();
                _lastReadUtc = DateTime.UtcNow;
                _initialRead = DiscoverAsync(_session.Token);
            }
            if (!_initialRead.IsCompleted)
            {
                if (DateTime.UtcNow - _lastReadUtc >= TimeSpan.FromSeconds(CachedBatterySeconds))
                    Disconnect();
                return false;
            }
            int? percent = _initialRead.Result;
            _initialRead = null;
            if (percent is >= 0 and <= 100 &&
                DateTime.UtcNow - _lastReadUtc < TimeSpan.FromSeconds(CachedBatterySeconds))
            {
                _battery = percent.Value;
                _connected = true;
            }
            else Disconnect();
            return _connected;
        }
    }

    private async Task<int?> DiscoverAsync(CancellationToken token)
    {
        try { return await BluetoothBatteryProbe.ReadBatteryAsync(_model, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            Debug.WriteLine($"Bluetooth battery discovery for '{_model}' failed: {ex.Message}");
            return null;
        }
    }

    public void Disconnect()
    {
        lock (_sync)
        {
            _connected = false;
            _initialRead = null;
            _session?.Cancel();
            _session?.Dispose();
            _session = null;
            _battery = -1;
            _lastReadUtc = DateTime.MinValue;
        }
    }

    public async Task<int?> QueryBatteryAsync(CancellationToken cancellationToken = default)
    {
        CancellationToken session;
        lock (_sync)
        {
            if (!_connected || _disposed || _session == null) return null;
            if (DateTime.UtcNow - _lastReadUtc < TimeSpan.FromSeconds(CachedBatterySeconds))
                return _battery;
            session = _session.Token;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session);
        await _queryLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (session.IsCancellationRequested) return null;
            if (DateTime.UtcNow - _lastReadUtc < TimeSpan.FromSeconds(CachedBatterySeconds))
                return _battery;

            int? percent = await DiscoverAsync(linked.Token).ConfigureAwait(false);
            bool changed;
            lock (_sync)
            {
                if (linked.IsCancellationRequested || percent is not (>= 0 and <= 100))
                    return null;
                changed = _battery != percent.Value;
                _battery = percent.Value;
                _lastReadUtc = DateTime.UtcNow;
            }
            if (changed)
                BatteryChanged?.Invoke(this, percent.Value);
            return percent;
        }
        finally
        {
            _queryLock.Release();
        }
    }

    public Task<bool?> QueryChargeStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(null);

    public Task<bool?> QueryMicrophoneMuteStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(null);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
    }
}
