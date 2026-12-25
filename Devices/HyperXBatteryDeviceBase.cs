using HyperXBatteryTray.Diagnostics;
using HyperXBatteryTray.Hid;

namespace HyperXBatteryTray.Devices;

public abstract class HyperXBatteryDeviceBase : IHyperXDevice, ISelectableHidEndpoint, IBetaBatteryNotificationDevice, IAutoPowerOffDevice, IListenOnlyHidDevice
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);

    private readonly HidConnection _connection = new();
    private string? _selectedHidEndpoint;

    void ISelectableHidEndpoint.SelectHidEndpoint(string path) =>
        _selectedHidEndpoint = path;
    private readonly object _batteryRequestLock = new();
    private readonly object _chargeStatusRequestLock = new();
    private readonly object _microphoneMuteRequestLock = new();
    private readonly object _autoPowerOffRequestLock = new();
    private readonly SemaphoreSlim _autoPowerOffGate = new(1, 1);

    private readonly object _readerGate = new();
    private CancellationTokenSource? _readerCancellation;
    private Task? _readerTask;
    private Task _readerCleanup = Task.CompletedTask;
    private TaskCompletionSource<int>? _batteryRequest;
    private TaskCompletionSource<bool>? _chargeStatusRequest;
    private TaskCompletionSource<bool>? _microphoneMuteRequest;
    private TaskCompletionSource<int>? _autoPowerOffRequest;

    private readonly object _reportRequestLock = new();
    private TaskCompletionSource<byte[]>? _reportRequest;
    private Func<byte[], bool>? _reportMatcher;

    private volatile int _battery = -1;
    private bool _isCharging;
    private bool _isMicrophoneMuted;
    private bool _isMicrophoneMuteStateKnown;
    private volatile bool _isConnected;
    public bool ListenOnlyMonitoring { get; private set; }

    private int _generation;
    public int SessionGeneration => Volatile.Read(ref _generation);

    public bool IsListening => ListenOnlyMonitoring && _isConnected &&
        _readerTask is { IsCompleted: false };
    public virtual bool SupportsEventDrivenBattery => ListenOnlyMonitoring;

    protected void ReportPhysicalConnection(bool connected) =>
        PhysicalConnectionChanged?.Invoke(this, connected);
    public event EventHandler<bool>? PhysicalConnectionChanged;
    public event EventHandler? HidReaderStopped;

    public void EnableListenOnlyMonitoring()
    {
        if (!UsesContinuousReader || !SupportsUnsolicitedBatteryNotifications)
            throw new InvalidOperationException("HID notifications are not supported by this driver.");
        ListenOnlyMonitoring = true;
    }

    protected void ReportPassiveDisconnect()
    {
        if (!ListenOnlyMonitoring)
        {
            Disconnect();
            return;
        }
        Interlocked.Increment(ref _generation);
        CancelPendingRequests();
        SetBatteryUnavailable();
        UpdateChargingState(false);
        _isMicrophoneMuted = false;
        _isMicrophoneMuteStateKnown = false;
        PhysicalConnectionChanged?.Invoke(this, false);
    }

    protected HyperXBatteryDeviceBase(HyperXDeviceDefinition definition)
    {
        Definition = definition;
    }

    protected HyperXDeviceDefinition Definition { get; }

    protected HidConnection Connection => _connection;

    protected virtual bool UsesContinuousReader => false;

    // Opt-in per protocol; a continuous reader alone does not imply that a
    // headset sends unsolicited battery notifications.
    public virtual bool SupportsUnsolicitedBatteryNotifications => false;

    public virtual bool SupportsAutoPowerOff => false;

    protected virtual byte[]? CreateAutoPowerOffQueryCommand() => null;
    protected virtual byte[]? CreateAutoPowerOffSetCommand(int minutes) => null;

    protected virtual bool TryParseAutoPowerOffReport(byte[] report, out int minutes)
    {
        minutes = -1;
        return false;
    }

    protected static bool IsAutoPowerOffValue(int minutes) =>
        minutes is 0 or 10 or 20 or 30;

    public string Name => Definition.Name;

    public ushort VendorId => Definition.VendorId;

    public ushort ProductId => Definition.ProductId;

    public bool IsConnected => _isConnected && (!ListenOnlyMonitoring || Battery >= 0);

    public int Battery => _battery;

    public bool IsCharging => _isCharging;

    public bool IsMicrophoneMuted => _isMicrophoneMuted;

    public bool IsMicrophoneMuteStateKnown => _isMicrophoneMuteStateKnown;

    public bool SupportsMicrophoneMuteMonitoring =>
        Definition.SupportsMicrophoneMuteMonitoring;

    public event EventHandler<int>? BatteryChanged;

    public event EventHandler<bool>? ChargingChanged;

    public event EventHandler<bool>? MicrophoneMuteChanged;

    public bool Connect()
    {
        if (_isConnected) return true;
        if (_readerTask is { IsCompleted: false }) return false;

        string? devicePath = _selectedHidEndpoint ?? HidConnection.FindDevice(Definition);

        if (string.IsNullOrWhiteSpace(devicePath))
            return false;

        try
        {
            if (!_connection.Open(devicePath, UsesContinuousReader))
                return false;

            _isConnected = true;
            _isMicrophoneMuted = false;
            _isMicrophoneMuteStateKnown = false;

            if (UsesContinuousReader)
            {
                var owner = new CancellationTokenSource();
                _readerCancellation = owner;
                _readerTask = Task.Run(() => ReaderLoopAsync(owner));
            }

            return true;
        }
        catch
        {
            _connection.Close();
            _readerCancellation?.Dispose();
            _readerCancellation = null;
            _isConnected = false;
            return false;
        }
    }

    public virtual void Disconnect()
    {
        lock (_readerGate)
        {
            _isConnected = false;
            Interlocked.Increment(ref _generation);
            if (_readerCancellation is { IsCancellationRequested: false }) _readerCleanup = _readerCancellation.CancelAsync();
            CancelPendingRequests();
            _connection.Close();
            UpdateChargingState(false);
            ResetMicrophoneMuteState();
            SetBatteryUnavailable();
        }
    }

    public virtual async Task<int?> QueryBatteryAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_isConnected)
            return null;

        if (!UsesContinuousReader)
            return await QueryBatteryDirectAsync(cancellationToken);

        var response = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_batteryRequestLock)
        {
            _batteryRequest = response;
        }

        try
        {
            _connection.Write(CreateBatteryCommand());
            return await WaitForResponseAsync(response, cancellationToken);
        }
        catch (IOException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            lock (_batteryRequestLock)
            {
                if (ReferenceEquals(_batteryRequest, response))
                    _batteryRequest = null;
            }
        }
    }

    public virtual async Task<bool?> QueryChargeStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_isConnected)
            return null;

        byte[]? command = CreateChargeStatusCommand();

        if (command is null)
            return null;

        if (!UsesContinuousReader)
            return await QueryChargeStatusDirectAsync(command, cancellationToken);

        var response = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_chargeStatusRequestLock)
        {
            _chargeStatusRequest = response;
        }

        try
        {
            _connection.Write(command);
            return await WaitForResponseAsync(response, cancellationToken);
        }
        catch (IOException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            lock (_chargeStatusRequestLock)
            {
                if (ReferenceEquals(_chargeStatusRequest, response))
                    _chargeStatusRequest = null;
            }
        }
    }

    public virtual async Task<bool?> QueryMicrophoneMuteStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_isConnected)
            return null;

        byte[]? command = CreateMicrophoneMuteCommand();

        if (command is null)
            return null;

        if (!UsesContinuousReader)
            return await QueryMicrophoneMuteDirectAsync(command, cancellationToken);

        var response = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_microphoneMuteRequestLock)
        {
            _microphoneMuteRequest = response;
        }

        try
        {
            _connection.Write(command);
            return await WaitForResponseAsync(response, cancellationToken);
        }
        catch (IOException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            lock (_microphoneMuteRequestLock)
            {
                if (ReferenceEquals(_microphoneMuteRequest, response))
                    _microphoneMuteRequest = null;
            }
        }
    }

    public async Task<int?> QueryAutoPowerOffAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsAutoPowerOff || !IsConnected || !UsesContinuousReader)
            return null;

        int generation = SessionGeneration;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await _autoPowerOffGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (generation != SessionGeneration) return null;
            int? value = await QueryAutoPowerOffCoreAsync(cancellationToken).ConfigureAwait(false);
            return generation == SessionGeneration ? value : null;
        }
        finally
        {
            _autoPowerOffGate.Release();
        }
    }

    public async Task<bool> SetAutoPowerOffAsync(int minutes,
        CancellationToken cancellationToken = default)
    {
        if (!IsAutoPowerOffValue(minutes) || !SupportsAutoPowerOff || !IsConnected)
            return false;

        byte[]? command = CreateAutoPowerOffSetCommand(minutes);
        if (command == null)
            return false;

        int generation = SessionGeneration;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await _autoPowerOffGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_readerGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsConnected || generation != SessionGeneration) return false;
                if (BetaDiagnostics.IsDetailedCaptureActive)
                    BetaDiagnostics.Write("HID.AutoPowerOff.WriteRequested", new
                    { Model = Name, Minutes = minutes });
                Connection.WriteConfigurationReport(command);
            }
            // Only the final readback proves persistence; no blind retransmission.
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                await Task.Delay(attempt == 1 ? 250 : 350, cancellationToken).ConfigureAwait(false);
                if (generation != SessionGeneration) return false;
                int? confirmed = await QueryAutoPowerOffCoreAsync(cancellationToken).ConfigureAwait(false);
                if (BetaDiagnostics.IsDetailedCaptureActive)
                    BetaDiagnostics.Write("HID.AutoPowerOff.WriteVerification", new
                    { Model = Name, RequestedMinutes = minutes, ActualMinutes = confirmed, Attempt = attempt });
                if (confirmed == minutes) return generation == SessionGeneration;
            }
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BetaDiagnostics.WriteError("HID.AutoPowerOff.WriteException", ex);
            return false;
        }
        finally
        {
            _autoPowerOffGate.Release();
        }
    }

    private async Task<int?> QueryAutoPowerOffCoreAsync(CancellationToken cancellationToken)
    {
        byte[]? command = CreateAutoPowerOffQueryCommand();
        if (command == null || !IsConnected)
            return null;

        var pending = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_autoPowerOffRequestLock)
        {
            _autoPowerOffRequest = pending;
        }
        try
        {
            Connection.Write(command);
            int? value = await WaitForResponseAsync(pending, cancellationToken)
                .ConfigureAwait(false);
            if (BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("HID.AutoPowerOff.Read", new
                { Model = Name, Minutes = value, Responded = value.HasValue });
            return value;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BetaDiagnostics.WriteError("HID.AutoPowerOff.ReadException", ex);
            return null;
        }
        finally
        {
            lock (_autoPowerOffRequestLock)
            {
                if (ReferenceEquals(_autoPowerOffRequest, pending))
                    _autoPowerOffRequest = null;
            }
        }
    }

    // Opt-in request correlation for protocols whose responses contain multiple states.
    // The existing continuous reader remains the only input-report reader.
    protected async Task<byte[]?> QueryReportAsync(
        byte[] command,
        Func<byte[], bool> matchesResponse,
        CancellationToken cancellationToken)
    {
        if (!_isConnected || !UsesContinuousReader)
            return null;

        var response = new TaskCompletionSource<byte[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_reportRequestLock)
        {
            if (_reportRequest != null)
                throw new InvalidOperationException("A HID status request is already pending.");

            _reportRequest = response;
            _reportMatcher = matchesResponse;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(QueryTimeout);
        try
        {
            if (!await SendReportAsync(command, timeout.Token).ConfigureAwait(false))
                return null;

            return await response.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            lock (_reportRequestLock)
            {
                if (ReferenceEquals(_reportRequest, response))
                {
                    _reportRequest = null;
                    _reportMatcher = null;
                }
            }
        }
    }

    protected virtual Task<bool> SendReportAsync(byte[] command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connection.Write(command);
        return Task.FromResult(true);
    }

    protected virtual byte[] CreateBatteryCommand()
    {
        return CreateCommand(Definition.BatteryCommandBytes);
    }

    protected virtual byte[]? CreateChargeStatusCommand()
    {
        return null;
    }

    protected virtual byte[]? CreateMicrophoneMuteCommand()
    {
        return null;
    }

    protected static byte[] CreateCommand(byte[] commandBytes)
    {
        return (byte[])commandBytes.Clone();
    }

    protected virtual bool TryParseBatteryReport(
        byte[] report,
        out int battery,
        out bool isResponse)
    {
        battery = -1;
        isResponse = true;

        if (Definition.BatteryByteIndex < 0 ||
            Definition.BatteryByteIndex >= report.Length)
        {
            return false;
        }

        battery = report[Definition.BatteryByteIndex];
        return battery is >= 0 and <= 100;
    }

    protected virtual bool TryParseChargeStatusReport(
        byte[] report,
        out bool isCharging,
        out bool isResponse)
    {
        isCharging = false;
        isResponse = false;
        return false;
    }

    protected virtual bool TryParseMicrophoneMuteReport(
        byte[] report,
        out bool isMuted,
        out bool isResponse)
    {
        isMuted = false;
        isResponse = false;
        return false;
    }

    private async Task ReaderLoopAsync(CancellationTokenSource owner)
    {
        CancellationToken token = owner.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                byte[]? report = await _connection.ReadAsync(token).ConfigureAwait(false);
                if (report is not { Length: > 0 }) break;
                lock (_readerGate)
                {
                    if (token.IsCancellationRequested) break;
                    ProcessInputReport(report);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BetaDiagnostics.WriteError(
                ex is IOException ? "HID.ReaderIoError" : "HID.ReaderError", ex);
        }
        finally
        {
            bool failed;
            lock (_readerGate)
            {
                failed = !token.IsCancellationRequested;
                _readerCancellation = null;
            }
            try
            {
                await _readerCleanup.ConfigureAwait(false);
                if (failed)
                {
                    try { Disconnect(); }
                    finally { HidReaderStopped?.Invoke(this, EventArgs.Empty); }
                }
            }
            catch (Exception ex)
            {
                BetaDiagnostics.WriteError("HID.ReaderStoppedHandlerError", ex);
            }
            finally { owner.Dispose(); }
        }
    }

    protected void CompleteReportRequest(byte[] report)
    {
        lock (_reportRequestLock)
        {
            if (_reportMatcher?.Invoke(report) == true)
                _reportRequest?.TrySetResult(report);
        }
    }

    protected virtual void ProcessInputReport(byte[] report)
    {
        if (TryParseBatteryReport(
                report,
                out int battery,
                out bool batteryResponse))
        {
            UpdateBattery(battery);

            if (batteryResponse)
            {
                lock (_batteryRequestLock)
                {
                    _batteryRequest?.TrySetResult(battery);
                }
            }
        }

        if (TryParseChargeStatusReport(
                report,
                out bool isCharging,
                out bool chargeResponse))
        {
            UpdateChargingState(isCharging);

            if (chargeResponse)
            {
                lock (_chargeStatusRequestLock)
                {
                    _chargeStatusRequest?.TrySetResult(isCharging);
                }
            }
        }

        if (TryParseMicrophoneMuteReport(
                report,
                out bool isMuted,
                out bool microphoneMuteResponse))
        {
            UpdateMicrophoneMuteState(isMuted);

            if (microphoneMuteResponse)
            {
                lock (_microphoneMuteRequestLock)
                {
                    _microphoneMuteRequest?.TrySetResult(isMuted);
                }
            }
        }

        if (TryParseAutoPowerOffReport(report, out int minutes) &&
            IsAutoPowerOffValue(minutes))
        {
            lock (_autoPowerOffRequestLock)
                _autoPowerOffRequest?.TrySetResult(minutes);
        }
    }

    private async Task<int?> QueryBatteryDirectAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            _connection.Write(CreateBatteryCommand());

            byte[]? response = await ReadResponseAsync(cancellationToken);

            if (response is null ||
                !TryParseBatteryReport(
                    response,
                    out int battery,
                    out _))
            {
                return null;
            }

            UpdateBattery(battery);
            return battery;
        }
        catch (IOException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool?> QueryChargeStatusDirectAsync(
        byte[] command,
        CancellationToken cancellationToken)
    {
        try
        {
            _connection.Write(command);
            byte[]? response = await ReadResponseAsync(cancellationToken);

            if (response is null ||
                !TryParseChargeStatusReport(
                    response,
                    out bool isCharging,
                    out _))
            {
                return null;
            }

            UpdateChargingState(isCharging);
            return isCharging;
        }
        catch (IOException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool?> QueryMicrophoneMuteDirectAsync(
        byte[] command,
        CancellationToken cancellationToken)
    {
        try
        {
            _connection.Write(command);
            byte[]? response = await ReadResponseAsync(cancellationToken);

            if (response is null ||
                !TryParseMicrophoneMuteReport(
                    response,
                    out bool isMuted,
                    out _))
            {
                return null;
            }

            UpdateMicrophoneMuteState(isMuted);
            return isMuted;
        }
        catch (IOException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> ReadResponseAsync(
        CancellationToken cancellationToken)
    {
        using var timeoutCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        timeoutCancellation.CancelAfter(QueryTimeout);

        return await _connection.ReadAsync(
            timeoutCancellation.Token);
    }

    private static async Task<T?> WaitForResponseAsync<T>(
        TaskCompletionSource<T> response,
        CancellationToken cancellationToken)
        where T : struct
    {
        try { return await response.Task.WaitAsync(QueryTimeout, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    protected void UpdateBattery(int battery)
    {
        if (_battery == battery)
            return;

        bool powerOn = ListenOnlyMonitoring && _battery < 0 && battery is >= 0 and <= 100;
        _battery = battery;
        if (powerOn && ProductId != 0x05B7) ReportPhysicalConnection(true);
        BatteryChanged?.Invoke(this, battery);
    }

    protected void UpdateChargingState(bool isCharging)
    {
        if (_isCharging == isCharging)
            return;

        _isCharging = isCharging;
        ChargingChanged?.Invoke(this, isCharging);
    }

    protected void UpdateMicrophoneMuteState(bool isMuted)
    {
        bool stateChanged =
            !_isMicrophoneMuteStateKnown ||
            _isMicrophoneMuted != isMuted;

        _isMicrophoneMuted = isMuted;
        _isMicrophoneMuteStateKnown = true;

        if (stateChanged)
            MicrophoneMuteChanged?.Invoke(this, isMuted);
    }

    // Opt-in reset for an auxiliary listener that lost events while the main
    // connection remains healthy. Does not manufacture an "unmuted" event.
    protected bool ResetMicrophoneMuteState()
    {
        bool wasKnown = _isMicrophoneMuteStateKnown;
        _isMicrophoneMuted = false;
        _isMicrophoneMuteStateKnown = false;
        return wasKnown;
    }

    private void SetBatteryUnavailable()
    {
        if (_battery == -1)
            return;

        _battery = -1;
        BatteryChanged?.Invoke(this, -1);
    }

    private void CancelPendingRequests()
    {
        lock (_reportRequestLock)
        {
            _reportRequest?.TrySetCanceled();
            _reportRequest = null;
            _reportMatcher = null;
        }

        lock (_batteryRequestLock)
        {
            _batteryRequest?.TrySetCanceled();
            _batteryRequest = null;
        }

        lock (_chargeStatusRequestLock)
        {
            _chargeStatusRequest?.TrySetCanceled();
            _chargeStatusRequest = null;
        }

        lock (_microphoneMuteRequestLock)
        {
            _microphoneMuteRequest?.TrySetCanceled();
            _microphoneMuteRequest = null;
        }
        lock (_autoPowerOffRequestLock)
        {
            _autoPowerOffRequest?.TrySetCanceled();
            _autoPowerOffRequest = null;
        }
    }

    public void Dispose()
    {
        Disconnect();
        _connection.Dispose();
    }
}
