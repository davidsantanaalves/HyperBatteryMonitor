using System.Diagnostics;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Hid;

namespace HyperXBatteryTray.Devices;

/// <summary>
/// Resolves a model's dedicated receivers and (where supported) TIO child by
/// verifying a battery request on eligible HID collections. One physical
/// endpoint is active at a time. Previously successful collections are tried
/// first, but are never trusted without a fresh response after reconnection.
/// </summary>
internal sealed class ReceiverAwareDevice : IHyperXDevice, IBetaBatteryNotificationDevice, IAutoPowerOffDevice, IMicrophoneMuteStateInvalidationSource, IListenOnlyHidDevice
{
    private const ushort SharedTioReceiverPid = 0x01BF;
    private readonly string _modelName;
    private readonly IReadOnlyList<HyperXDeviceRegistration> _registrations;
    private readonly bool _requiresVerifiedMicrophone;
    private readonly object _lifetimeLock = new();
    private readonly SemaphoreSlim _batteryQueryGate = new(1, 1);
    private IReadOnlyList<ReceiverCandidate> _available = Array.Empty<ReceiverCandidate>();
    private IHyperXDevice? _active;
    private int _activeIndex = -1;
    private volatile bool _verified;
    private volatile bool _disposed;
    private int _generation;
    public int SessionGeneration => Volatile.Read(ref _generation);
    private readonly bool _explicitListenOnly;
    private bool _listenOnlyRequested;

    private sealed record ReceiverCandidate(
        HyperXDeviceRegistration Registration,
        HidConnection.EndpointCandidate Endpoint,
        bool IsDedicated);

    public ReceiverAwareDevice(string modelName, IReadOnlyList<HyperXDeviceRegistration> candidates,
        DeviceMonitoringMode explicitMode = DeviceMonitoringMode.Polling)
    {
        if (candidates.Count == 0)
            throw new ArgumentException("At least one receiver registration is required.", nameof(candidates));
        _modelName = modelName;
        _registrations = candidates;
        _explicitListenOnly = explicitMode == DeviceMonitoringMode.ListenOnly;
        _requiresVerifiedMicrophone = candidates.Any(r =>
            r.Definition.VendorId == 0x03F0 && r.Definition.ProductId == 0x0A8E);
    }

    public string Name => _modelName;
    public ushort VendorId => Volatile.Read(ref _active)?.VendorId ?? _registrations[0].Definition.VendorId;
    public ushort ProductId => Volatile.Read(ref _active)?.ProductId ?? _registrations[0].Definition.ProductId;
    public bool IsConnected => _verified && Volatile.Read(ref _active)?.IsConnected == true;
    public int Battery => _verified || IsListening ? Volatile.Read(ref _active)?.Battery ?? -1 : -1;
    public bool IsCharging => Volatile.Read(ref _active)?.IsCharging == true;
    public bool IsMicrophoneMuted => Volatile.Read(ref _active)?.IsMicrophoneMuted == true;
    public bool IsMicrophoneMuteStateKnown => Volatile.Read(ref _active)?.IsMicrophoneMuteStateKnown == true;
    public bool SupportsMicrophoneMuteMonitoring
    {
        get
        {
            if (_requiresVerifiedMicrophone)
            {
                IHyperXDevice? active = Volatile.Read(ref _active);
                return _verified && active is { VendorId: 0x03F0, ProductId: 0x0A8E,
                    SupportsMicrophoneMuteMonitoring: true } &&
                    ReferenceEquals(active, Volatile.Read(ref _active));
            }
            return Volatile.Read(ref _active)?.SupportsMicrophoneMuteMonitoring ??
                _registrations.Any(r => r.Definition.SupportsMicrophoneMuteMonitoring);
        }
    }

    private IHyperXDevice? Verified(int generation)
    {
        IHyperXDevice? active = Volatile.Read(ref _active);
        return _verified && generation == SessionGeneration && active?.IsConnected == true &&
            ReferenceEquals(active, Volatile.Read(ref _active)) ? active : null;
    }

    public bool SupportsAutoPowerOff =>
        Verified(SessionGeneration) is IAutoPowerOffDevice { SupportsAutoPowerOff: true };

    public async Task<int?> QueryAutoPowerOffAsync(CancellationToken cancellationToken = default)
    {
        int generation = SessionGeneration;
        if (Verified(generation) is not IAutoPowerOffDevice { SupportsAutoPowerOff: true } control)
            return null;
        int? value = await control.QueryAutoPowerOffAsync(cancellationToken).ConfigureAwait(false);
        return ReferenceEquals(control, Verified(generation)) ? value : null;
    }

    public async Task<bool> SetAutoPowerOffAsync(int minutes, CancellationToken cancellationToken = default)
    {
        int generation = SessionGeneration;
        return Verified(generation) is IAutoPowerOffDevice { SupportsAutoPowerOff: true } control &&
            await control.SetAutoPowerOffAsync(minutes, cancellationToken).ConfigureAwait(false) &&
            ReferenceEquals(control, Verified(generation));
    }

    public bool SupportsUnsolicitedBatteryNotifications => _verified &&
        Volatile.Read(ref _active) is IBetaBatteryNotificationDevice notifications &&
        notifications.SupportsUnsolicitedBatteryNotifications;

    public bool IsListening => (_verified || _available.Count == 1) &&
        Volatile.Read(ref _active) is IListenOnlyHidDevice { IsListening: true };
    public event EventHandler? HidReaderStopped;
    public void EnableListenOnlyMonitoring() => _listenOnlyRequested = true;

    public bool SupportsEventDrivenBattery => _verified &&
        Volatile.Read(ref _active) is IEventDrivenHidDevice events && events.SupportsEventDrivenBattery;
    public event EventHandler<bool>? PhysicalConnectionChanged;
    public event EventHandler<int>? BatteryChanged;
    public event EventHandler<bool>? ChargingChanged;
    public event EventHandler<bool>? MicrophoneMuteChanged;
    public event EventHandler? MicrophoneMuteStateInvalidated;

    public bool Connect() => Connect(null);

    internal bool Connect(IReadOnlyList<string>? snapshot)
    {
        lock (_lifetimeLock)
        {
            if (_disposed) return false;
            if (_active?.IsConnected == true || IsListening) return true;
            ResetSession();
            try { _available = GetCandidates(snapshot ?? HidConnection.EnumerateDevicePaths()); }
            catch (InvalidOperationException ex)
            {
                Debug.WriteLine(ex.Message);
                return false;
            }

            for (int i = 0; i < _available.Count; ++i)
            {
                if (Activate(i)) return true;
            }
            return false;
        }
    }

    private IReadOnlyList<ReceiverCandidate> GetCandidates(IReadOnlyList<string> snapshot)
    {
        List<ReceiverCandidate> candidates = new();
        foreach (HyperXDeviceRegistration registration in _registrations)
        {
            HyperXDeviceDefinition definition = registration.Definition;
            foreach (HidConnection.EndpointCandidate endpoint in
                HidConnection.EnumerateControlEndpoints(definition, snapshot))
            {
                bool isDedicated = definition.ProductId != SharedTioReceiverPid;
                candidates.Add(new ReceiverCandidate(registration, endpoint, isDedicated));
            }
        }

        // Dedicated endpoints always precede TIO. A verified collection on
        // this machine is a priority hint; it still needs a valid battery reply.
        return candidates.OrderByDescending(c => c.IsDedicated)
            .ThenByDescending(c =>
                string.Equals(
                    HidEndpointPreferenceStore.Get(_modelName,
                        c.Registration.Definition.VendorId,
                        c.Registration.Definition.ProductId),
                    c.Endpoint.Collection, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(c.Endpoint.Collection))
            .ToArray();
    }

    private bool Activate(int index)
    {
        ReleaseActive();
        ReceiverCandidate candidate = _available[index];
        IHyperXDevice? device = null;
        try
        {
            device = candidate.Registration.Factory();
            if (device is IListenOnlyHidDevice passive)
            {
                // The family default covers only the original Cloud III. 0FCC needs opt-in.
                if (_listenOnlyRequested && candidate.IsDedicated && _available.Count(c => c.IsDedicated) == 1 &&
                    (device.ProductId != 0x0FCC || _explicitListenOnly) &&
                    device is IBetaBatteryNotificationDevice { SupportsUnsolicitedBatteryNotifications: true })
                    passive.EnableListenOnlyMonitoring();
                passive.HidReaderStopped += Active_HidReaderStopped;
            }
            if (device is ISelectableHidEndpoint selectable)
                selectable.SelectHidEndpoint(candidate.Endpoint.Path);
            if (!device.Connect())
            {
                device.Dispose();
                return false;
            }
            _activeIndex = index;
            Volatile.Write(ref _active, device);
            if (IsListening)
            {
                // A sole reader can receive the first valid RF sample after the initial timeout.
                device.BatteryChanged += Active_BatteryChanged;
                ((IEventDrivenHidDevice)device).PhysicalConnectionChanged += Active_PhysicalConnectionChanged;
            }
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"HID connection failed for '{_modelName}': {ex.Message}");
            device?.Dispose();
            return false;
        }
    }

    /// <summary>
    /// Probe endpoints sequentially using their existing parser. Reject a
    /// multi-receiver ambiguity if more than one dedicated candidate reports
    /// a valid battery. A TIO dongle is tested only if no dedicated receiver
    /// succeeded, avoiding an unrelated TIO taking precedence.
    /// </summary>
    public async Task<int?> QueryBatteryAsync(CancellationToken cancellationToken = default)
    {
        int generation = SessionGeneration;
        await _batteryQueryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int? firstVerifiedDedicated = null;

            while (!cancellationToken.IsCancellationRequested)
            {
                IHyperXDevice? active;
                int index;
                lock (_lifetimeLock)
                {
                    if (_disposed || generation != _generation) return null;
                    active = _active;
                    index = _activeIndex;
                }

                if (active == null || index < 0) break;
                int? result;
                try
                {
                    result = !_verified && IsListening && active.Battery is >= 0 and <= 100
                        ? active.Battery : await active.QueryBatteryAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Battery validation failed for '{_modelName}': {ex.Message}");
                    result = null;
                }

                cancellationToken.ThrowIfCancellationRequested();
                lock (_lifetimeLock)
                {
                    if (_disposed || generation != _generation || !ReferenceEquals(active, _active))
                        return null;
                    if (!_verified && IsListening && active.Battery is >= 0 and <= 100)
                        result = active.Battery;
                    if (_verified)
                        return result is >= 0 and <= 100 ? result : null;

                    bool anotherDedicated = index + 1 < _available.Count && _available[index + 1].IsDedicated;
                    if (result is >= 0 and <= 100)
                    {
                        if (firstVerifiedDedicated.HasValue)
                        {
                            Debug.WriteLine($"Ambiguous responsive receivers for '{_modelName}'.");
                            ReleaseActive();
                            return null;
                        }
                        if (!anotherDedicated)
                        {
                            Confirm(index);
                            return result;
                        }
                        firstVerifiedDedicated = index;
                    }

                    int next = index + 1;
                    while (next < _available.Count &&
                        (!firstVerifiedDedicated.HasValue || _available[next].IsDedicated) &&
                        !Activate(next)) ++next;
                    if (next >= _available.Count || (firstVerifiedDedicated.HasValue && !_available[next].IsDedicated))
                        break;
                }
            }

            if (firstVerifiedDedicated.HasValue && !cancellationToken.IsCancellationRequested)
            {
                IHyperXDevice? winner;
                int winnerIndex = firstVerifiedDedicated.Value;
                lock (_lifetimeLock)
                {
                    if (generation != _generation || !Activate(winnerIndex)) return null;
                    winner = _active;
                }
                if (winner == null) return null;
                int? rechecked = await winner.QueryBatteryAsync(cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_lifetimeLock)
                {
                    if (generation != _generation || !ReferenceEquals(winner, _active)) return null;
                    if (rechecked is >= 0 and <= 100)
                    {
                        Confirm(winnerIndex);
                        return rechecked;
                    }
                }
            }
            return null;
        }
        finally
        {
            _batteryQueryGate.Release();
        }
    }

    private void Confirm(int index)
    {
        if (_verified || _active == null) return;
        if (!IsListening)
        {
            if (_active is IEventDrivenHidDevice events)
                events.PhysicalConnectionChanged += Active_PhysicalConnectionChanged;
            _active.BatteryChanged += Active_BatteryChanged;
        }
        _verified = true;
        _active.ChargingChanged += Active_ChargingChanged;
        _active.MicrophoneMuteChanged += Active_MicrophoneMuteChanged;
        if (_active is IMicrophoneMuteStateInvalidationSource mute)
            mute.MicrophoneMuteStateInvalidated += Active_MicrophoneMuteStateInvalidated;
        ReceiverCandidate c = _available[index];
        if (c.IsDedicated)
            HidEndpointPreferenceStore.Remember(_modelName,
                c.Registration.Definition.VendorId,
                c.Registration.Definition.ProductId, c.Endpoint.Collection);
    }

    public async Task<bool?> QueryChargeStatusAsync(CancellationToken cancellationToken = default)
    {
        int generation = SessionGeneration;
        if (Verified(generation) is not { } active) return null;
        bool? value = await active.QueryChargeStatusAsync(cancellationToken).ConfigureAwait(false);
        return ReferenceEquals(active, Verified(generation)) ? value : null;
    }

    public async Task<bool?> QueryMicrophoneMuteStatusAsync(CancellationToken cancellationToken = default)
    {
        int generation = SessionGeneration;
        if (Verified(generation) is not { } active) return null;
        bool? value = await active.QueryMicrophoneMuteStatusAsync(cancellationToken).ConfigureAwait(false);
        return ReferenceEquals(active, Verified(generation)) ? value : null;
    }

    private void Active_HidReaderStopped(object? sender, EventArgs e)
    {
        if ((_verified || _available.Count == 1) && ReferenceEquals(sender, Volatile.Read(ref _active)))
            HidReaderStopped?.Invoke(this, e);
    }

    private void Active_PhysicalConnectionChanged(object? sender, bool connected)
    {
        if (!ReferenceEquals(sender, Volatile.Read(ref _active))) return;
        if (!connected) Interlocked.Increment(ref _generation);
        PhysicalConnectionChanged?.Invoke(this, connected);
    }

    private void Active_BatteryChanged(object? sender, int battery)
    {
        if (ReferenceEquals(sender, Volatile.Read(ref _active)))
            BatteryChanged?.Invoke(this, battery);
    }
    private void Active_ChargingChanged(object? sender, bool charging)
    {
        if (ReferenceEquals(sender, Volatile.Read(ref _active)))
            ChargingChanged?.Invoke(this, charging);
    }
    private void Active_MicrophoneMuteChanged(object? sender, bool muted)
    {
        if (ReferenceEquals(sender, Volatile.Read(ref _active)))
            MicrophoneMuteChanged?.Invoke(this, muted);
    }

    private void Active_MicrophoneMuteStateInvalidated(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, Volatile.Read(ref _active)))
            MicrophoneMuteStateInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseActive()
    {
        IHyperXDevice? old = Interlocked.Exchange(ref _active, null);
        _activeIndex = -1;
        _verified = false;
        if (old == null) return;
        if (old is IEventDrivenHidDevice events)
            events.PhysicalConnectionChanged -= Active_PhysicalConnectionChanged;
        if (old is IListenOnlyHidDevice passive)
            passive.HidReaderStopped -= Active_HidReaderStopped;
        old.BatteryChanged -= Active_BatteryChanged;
        old.ChargingChanged -= Active_ChargingChanged;
        old.MicrophoneMuteChanged -= Active_MicrophoneMuteChanged;
        if (old is IMicrophoneMuteStateInvalidationSource mute)
            mute.MicrophoneMuteStateInvalidated -= Active_MicrophoneMuteStateInvalidated;
        old.Dispose();
    }

    private void ResetSession()
    {
        _verified = false;
        Interlocked.Increment(ref _generation);
        ReleaseActive();
        _available = Array.Empty<ReceiverCandidate>();
    }

    public void Disconnect()
    {
        lock (_lifetimeLock) ResetSession();
    }

    public void Dispose()
    {
        lock (_lifetimeLock)
        {
            if (_disposed) return;
            _disposed = true;
            ResetSession();
        }
        // Never dispose the query gate while a QueryBatteryAsync continuation
        // might still need to release it.
    }
}
