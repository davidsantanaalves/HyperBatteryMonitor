using HyperXBatteryTray.Devices;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Diagnostics;

namespace HyperXBatteryTray.Monitoring;

public sealed class BatteryMonitor : IDisposable
{
    private readonly IHyperXDevice _device;
    private readonly DeviceMonitoringMode _requestedMode;

    private readonly SemaphoreSlim _wake = new(0, 1);
    private volatile bool _physicalDisconnected;
    private volatile bool _passivePowerOnSignal;
    private volatile bool _readerStopped;
    private volatile bool _disposed;
    private readonly Action<Action>? _post;
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _monitorTask;

    private int? _lastBattery;
    private bool? _lastChargingState;
    private bool? _lastMicrophoneMuteState;
    private volatile bool _lastConnectionState;
    private volatile bool _microphoneStateInitialized;
    private volatile int _session = -1;

    public BatteryMonitor(IHyperXDevice device, DeviceMonitoringMode mode = DeviceMonitoringMode.Polling,
        Action<Action>? post = null)
    {
        _device = device;
        _requestedMode = mode;
        _post = post;
        _device.BatteryChanged += Device_BatteryChanged;
        _device.ChargingChanged += Device_ChargingChanged;
        _device.MicrophoneMuteChanged += Device_MicrophoneMuteChanged;
        if (_device is IMicrophoneMuteStateInvalidationSource mute)
            mute.MicrophoneMuteStateInvalidated += Device_MicrophoneMuteStateInvalidated;
        if (_device is IEventDrivenHidDevice events)
            events.PhysicalConnectionChanged += Device_PhysicalConnectionChanged;
    }

    public int IntervalMilliseconds { get; set; } = 5000;

    public event EventHandler<int>? BatteryChanged;

    public event EventHandler<bool>? ConnectionChanged;

    public event EventHandler<bool>? ChargingChanged;

    public event EventHandler<bool>? MicrophoneMuteChanged;
    public event EventHandler? MicrophoneMuteStateInvalidated;

    public void Start()
    {
        if (_monitorTask != null || _disposed) return;

        if (_device is IListenOnlyHidDevice listener)
        {
            if (_requestedMode == DeviceMonitoringMode.ListenOnly &&
                _device is not HyperXBatteryDeviceBase { SupportsUnsolicitedBatteryNotifications: false })
                listener.EnableListenOnlyMonitoring();
            listener.HidReaderStopped += ReaderStopped;
        }
        _monitorTask = Task.Run(() => MonitorLoopAsync(_cancellation.Token));
    }

    private bool Listening => _requestedMode == DeviceMonitoringMode.ListenOnly &&
        _device is IListenOnlyHidDevice { IsListening: true };

    private async Task MonitorLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                int interval;
                try { interval = await RunCycleAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    BetaDiagnostics.WriteError("Monitor.UnhandledCycleError", ex);
                    interval = Disconnect();
                }
                await _wake.WaitAsync(interval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _device.Dispose();
            _cancellation.Dispose();
        }
    }

    private async Task<int> RunCycleAsync(CancellationToken token)
    {
        if (_readerStopped) return Disconnect();
        if (_physicalDisconnected)
        {
            _physicalDisconnected = false;
            if (BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("Monitor.PhysicalDisconnect", new { Model = _device.Name });
            if (!Listening) return Disconnect();
            ResetDisconnectedState();
            UpdateConnectionState(false);
        }

        bool opening = !Listening && !_device.IsConnected;
        if (opening && _lastConnectionState) return Disconnect();
        if (opening)
        {
            bool opened = _device.Connect();
            if (BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("Monitor.ConnectAttempt", new { Model = _device.Name, Connected = opened });
            if (!opened) return IntervalMilliseconds;
            token.ThrowIfCancellationRequested();
        }

        // A live passive reader sleeps indefinitely, including RF-off on the original
        // receiver. Query once on open or on a power-on burst without a battery.
        bool powerOn = _passivePowerOnSignal;
        _passivePowerOnSignal = false;
        bool query = opening || !Listening || !_device.IsConnected &&
            (powerOn || _device.Battery >= 0 || _device is BluetoothFallbackDevice);
        int? battery = query ? await _device.QueryBatteryAsync(token) : _device.Battery;
        token.ThrowIfCancellationRequested();
        if (_readerStopped) return Disconnect();
        if (battery is not (>= 0 and <= 100) || !_device.IsConnected)
        {
            if (query && BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("Monitor.BatteryQueryFailed", new { Model = _device.Name });
            if (!Listening || _device is BluetoothFallbackDevice) return Disconnect();
            ResetDisconnectedState();
            UpdateConnectionState(false);
            return Timeout.Infinite;
        }

        int generation = _device.SessionGeneration;
        bool initialize = !_lastConnectionState || _session != generation;
        if (initialize)
        {
            _session = generation;
            ResetDisconnectedState();
            _lastConnectionState = false;
            UpdateConnectionState(true);
        }
        if (query && BetaDiagnostics.IsDetailedCaptureActive)
            BetaDiagnostics.Write("Monitor.BatteryQuery", new { Model = _device.Name, Battery = battery.Value });
        UpdateBatteryState(battery.Value);

        if (initialize || !Listening)
        {
            bool? charging = await _device.QueryChargeStatusAsync(token);
            if (charging.HasValue && generation == _device.SessionGeneration)
                UpdateChargingState(charging.Value);
            if (!_microphoneStateInitialized && _device.SupportsMicrophoneMuteMonitoring &&
                generation == _device.SessionGeneration)
            {
                bool? muted = await _device.QueryMicrophoneMuteStatusAsync(token);
                if (muted.HasValue && generation == _device.SessionGeneration)
                {
                    _microphoneStateInitialized = true;
                    UpdateMicrophoneMuteState(muted.Value);
                }
            }
        }

        if (Listening)
        {
            if (BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("Monitor.CycleComplete", new { Model = _device.Name, Mode = "ListenOnly", RecoveryIntervalMs = 0 });
            return Timeout.Infinite;
        }

        bool canUseEvents = _device is IEventDrivenHidDevice live &&
            live.SupportsEventDrivenBattery;
        // Only Beta builds opt other receiver families into reduced
        // querying. The opt-in is explicit per verified parser shape:
        // a continuous HID reader without unsolicited battery support
        // must keep its original five-second polling cadence.
        bool betaNotifications = AppReleaseInfo.IsBeta &&
            _device is IBetaBatteryNotificationDevice notifications &&
            notifications.SupportsUnsolicitedBatteryNotifications;
        bool reducedPolling = canUseEvents || betaNotifications;
        int interval = reducedPolling ? 60000 : IntervalMilliseconds;
        if (BetaDiagnostics.IsDetailedCaptureActive)
            BetaDiagnostics.Write("Monitor.CycleComplete", new
            {
                Model = _device.Name,
                Mode = canUseEvents ? "EventDriven" :
                    betaNotifications ? "BetaNotificationAssisted" : "Polling",
                RecoveryIntervalMs = interval
            });
        return interval;
    }

    private int Disconnect()
    {
        _device.Disconnect();
        _readerStopped = _physicalDisconnected = _passivePowerOnSignal = false;
        _wake.Wait(0);
        ResetDisconnectedState();
        UpdateConnectionState(false);
        return IntervalMilliseconds;
    }

    private void Device_PhysicalConnectionChanged(object? sender, bool connected)
    {
        if (BetaDiagnostics.IsDetailedCaptureActive)
            BetaDiagnostics.Write("Monitor.PhysicalConnection", new { Model = _device.Name, Connected = connected });
        if (!connected)
            _physicalDisconnected = true;
        else if (_requestedMode == DeviceMonitoringMode.ListenOnly &&
            _device is IListenOnlyHidDevice)
            _passivePowerOnSignal = true;
        WakeMonitor();
    }

    private void ReaderStopped(object? sender, EventArgs e)
    {
        _readerStopped = true;
        WakeMonitor();
    }

    private void WakeMonitor()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private void Device_BatteryChanged(object? sender, int battery)
    {
        if (BetaDiagnostics.IsDetailedCaptureActive)
            BetaDiagnostics.Write("Monitor.BatteryChanged", new { Model = _device.Name, Battery = battery });
        if (Listening && (!_lastConnectionState || battery < 0 || _session != _device.SessionGeneration))
            WakeMonitor();
        else if (battery is >= 0 and <= 100 && _device.IsConnected)
            UpdateBatteryState(battery);
    }

    // No synchronous UI dispatch from a driver lock. Drop queued work after
    // replacement, RF disconnect, transport promotion or shutdown.
    private void Publish(Action callback)
    {
        if (_disposed) return;
        if (_post == null) { callback(); return; }
        int generation = _device.SessionGeneration;
        try
        {
            _post(() =>
            {
                if (!_disposed && generation == _device.SessionGeneration) callback();
            });
        }
        catch (InvalidOperationException) { } // The UI handle may already be gone.
    }

    private void Device_ChargingChanged(object? sender, bool charging)
    {
        if (BetaDiagnostics.IsDetailedCaptureActive)
            BetaDiagnostics.Write("Monitor.ChargingEvent", new { Model = _device.Name, Charging = charging });
        UpdateChargingState(charging);
    }

    private void Device_MicrophoneMuteChanged(object? sender, bool muted)
    {
        if (BetaDiagnostics.IsDetailedCaptureActive)
            BetaDiagnostics.Write("Monitor.MuteEvent", new { Model = _device.Name, Muted = muted });
        _microphoneStateInitialized = true;
        UpdateMicrophoneMuteState(muted);
    }

    private void Device_MicrophoneMuteStateInvalidated(object? sender, EventArgs e)
    {
        _microphoneStateInitialized = false;
        _lastMicrophoneMuteState = null;
        Publish(() => MicrophoneMuteStateInvalidated?.Invoke(this, EventArgs.Empty));
    }

    private void UpdateBatteryState(int battery)
    {
        if (_lastBattery == battery)
            return;

        _lastBattery = battery;
        Publish(() => BatteryChanged?.Invoke(this, battery));
    }

    private void UpdateChargingState(bool charging)
    {
        if (_lastChargingState == charging)
            return;

        _lastChargingState = charging;
        Publish(() => ChargingChanged?.Invoke(this, charging));
    }

    private void UpdateMicrophoneMuteState(bool muted)
    {
        if (_lastMicrophoneMuteState == muted)
            return;

        _lastMicrophoneMuteState = muted;
        Publish(() => MicrophoneMuteChanged?.Invoke(this, muted));
    }

    private void UpdateConnectionState(bool connected)
    {
        if (_lastConnectionState == connected)
            return;

        _lastConnectionState = connected;
        Publish(() => ConnectionChanged?.Invoke(this, connected));
    }

    private void ResetDisconnectedState()
    {
        _lastBattery = null;
        _lastChargingState = null;
        _lastMicrophoneMuteState = null;
        _microphoneStateInitialized = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _device.BatteryChanged -= Device_BatteryChanged;
        _device.ChargingChanged -= Device_ChargingChanged;
        _device.MicrophoneMuteChanged -= Device_MicrophoneMuteChanged;
        if (_device is IMicrophoneMuteStateInvalidationSource mute)
            mute.MicrophoneMuteStateInvalidated -= Device_MicrophoneMuteStateInvalidated;
        if (_device is IEventDrivenHidDevice events)
            events.PhysicalConnectionChanged -= Device_PhysicalConnectionChanged;
        if (_device is IListenOnlyHidDevice passive)
            passive.HidReaderStopped -= ReaderStopped;

        if (_monitorTask != null)
            _cancellation.Cancel();
        else
        {
            _device.Dispose();
            _cancellation.Dispose();
        }
    }
}
