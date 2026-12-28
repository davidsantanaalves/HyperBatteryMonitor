using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using HyperXBatteryTray.Devices;
using HyperXBatteryTray.Diagnostics;
using HyperXBatteryTray.Monitoring;
using HyperXBatteryTray.Notifications;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Updates;

namespace HyperXBatteryTray;

public sealed class HyperXBatteryMonitorApplicationContext : ApplicationContext
{
    private const string DisconnectedIconFileSuffix = "_disconnected.ico";
    private const string MicrophoneMuteIconFileSuffix = "_mute.ico";
    private const int NotifyIconMaximumTextLength = 127;

    private readonly NotifyIcon _notifyIcon;
    private (string Device, DeviceMonitoringMode Mode, DeviceMonitoringMode Explicit) _monitoring;
    private (bool Low, bool Full, int Threshold) _alerts;
    private (bool, bool, int) AlertPreferences =>
        (_settings.NotifyOnLowBattery, _settings.NotifyWhenFullyCharged, _settings.CriticalBatteryPercent);
    private BatteryMonitor? _batteryMonitor;
    private IHyperXDevice? _device;
    private readonly SettingsManager _settingsManager;
    private readonly AppSettings _settings;
    private readonly NotificationService _notificationService;
    private readonly UpdateCoordinator _updateCoordinator;
    private readonly Control _toastActivationDispatcher = new();
    private readonly BatteryRemainingTimeEstimator _batteryRemainingTimeEstimator;

    private Icon? _currentApplicationIcon;
    private Icon? _alternateIcon;
    private readonly record struct TrayFrame(string? Suffix, int Battery, bool Overlay,
        AdvancedDisplayMode? Advanced = null, Color Color = default);
    private readonly record struct TrayStatus(string Selection, AppLanguage Language, bool Connected,
        int Battery, bool Charging, bool Microphone, bool Known, bool Muted, bool PowerOff,
        int? Minutes, DeviceMonitoringMode Mode, string? Remaining);
    private TrayStatus? _lastStatus;
    private TrayFrame? _currentFrame, _alternateFrame;
    private int _trayPixels;
    private bool _trayDark;
    private SettingsForm? _settingsForm;
    private TrayContextMenuForm? _trayMenu;
    private SingleInstance? _instance;
    private bool _blinkState;
    private bool _isCharging;
    private bool _isMicrophoneMuted;
    private CancellationTokenSource? _autoPowerOffSnapshotCts;
    private int? _autoPowerOffSession;
    private System.Windows.Forms.Timer? _blinkTimer;
    private System.Windows.Forms.Timer? _leftClickTimer;
    private bool _leftClickPending;
    private Point _leftClickScreenLocation;

    internal HyperXBatteryMonitorApplicationContext(SettingsManager manager, AppSettings preferences,
        BatteryHistoryData history)
    {
        InstallationGate.VerifyMonitoring(ApplicationRuntime.UserDataDirectory);
        _settingsManager = manager;
        _settings = preferences;
        _notificationService = new NotificationService();
        _updateCoordinator = new UpdateCoordinator(_settings);
        _batteryRemainingTimeEstimator = new BatteryRemainingTimeEstimator(history);

        _alerts = AlertPreferences;
        _notifyIcon = new NotifyIcon();
        _notifyIcon.MouseUp += NotifyIcon_MouseUp;
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;

        // Toast activation arrives on a background thread, including on cold launch.
        // The hidden WinForms control marshals all Settings navigation to the UI thread.
        _ = _toastActivationDispatcher.Handle;
        UpdateNotificationService.OpenAboutRequested += OnUpdateToastActivated;
        BetaDiagnostics.DetailedCaptureTransitioned += OnDetailedCaptureTransitioned;
        // Inspect legacy records without prompting or delaying monitoring. Resume lives in About.
        Application.Idle += CheckCaptureOnStartup;

        InitializeSelectedDevice();
        UpdateTray();
        _notifyIcon.Visible = true;
        if (string.IsNullOrWhiteSpace(_settings.SelectedDevice))
            Application.Idle += Application_Idle;

        // Run after Program releases the thread-owned startup gate.
        _toastActivationDispatcher.BeginInvoke((MethodInvoker)(() => _ = _updateCoordinator.StartAsync()));
        if (UpdateNotificationService.ConsumePendingOpenAbout())
            OnUpdateToastActivated();
    }

    private void InitializeSelectedDevice()
    {
        string selected = _settings.SelectedDevice;
        var mode = _settings.GetMonitoringMode(selected);
        var explicitMode = _settings.DeviceMonitoringModes.GetValueOrDefault(
            HyperXDeviceManager.GetSelectionModelName(selected));
        // 0FCC needs an explicit opt-in even when the family's default is Listen-only.
        if (_monitoring == (selected, mode, explicitMode)) return;

        DisposeDeviceMonitor();
        _notificationService.ResetState();
        _device = HyperXDeviceManager.CreateDevice(selected, explicitMode);
        _monitoring = (selected, mode, explicitMode);
        _settingsForm?.SetDevice(_device);
        if (_device == null) return;

        _batteryMonitor = new BatteryMonitor(_device, mode,
            callback => _toastActivationDispatcher.BeginInvoke(callback));
        _batteryMonitor.BatteryChanged += BatteryMonitor_BatteryChanged;
        _batteryMonitor.ConnectionChanged += BatteryMonitor_ConnectionChanged;
        _batteryMonitor.ChargingChanged += BatteryMonitor_ChargingChanged;
        _batteryMonitor.MicrophoneMuteChanged += BatteryMonitor_MicrophoneMuteChanged;
        _batteryMonitor.MicrophoneMuteStateInvalidated += BatteryMonitor_MicrophoneMuteStateInvalidated;
        _batteryMonitor.Start();
    }

    private void DisposeDeviceMonitor()
    {
        ResetAutoPowerOffSnapshot();
        if (_batteryMonitor != null)
        {
            _batteryMonitor.BatteryChanged -= BatteryMonitor_BatteryChanged;
            _batteryMonitor.ConnectionChanged -= BatteryMonitor_ConnectionChanged;
            _batteryMonitor.ChargingChanged -= BatteryMonitor_ChargingChanged;
            _batteryMonitor.MicrophoneMuteChanged -= BatteryMonitor_MicrophoneMuteChanged;
            _batteryMonitor.MicrophoneMuteStateInvalidated -= BatteryMonitor_MicrophoneMuteStateInvalidated;
            _batteryMonitor.Dispose();
            _batteryMonitor = null;
        }

        _device = null;
        _isCharging = false;
        _isMicrophoneMuted = false;
        _batteryRemainingTimeEstimator.ResetSession();
    }

    private void Application_Idle(object? sender, EventArgs e)
    {
        Application.Idle -= Application_Idle;
        ShowSettings(null, EventArgs.Empty);
    }

    private void SystemEvents_UserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        QueueTrayIconRefresh(refreshTheme: true);

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e) =>
        QueueTrayIconRefresh();

    private void QueueTrayIconRefresh(bool refreshTheme = false)
    {
        if (_toastActivationDispatcher.IsDisposed || !_toastActivationDispatcher.IsHandleCreated)
            return;
        try
        {
            _toastActivationDispatcher.BeginInvoke((MethodInvoker)(() =>
            {
                if (_toastActivationDispatcher.IsDisposed) return;
                RefreshTrayAppearance();
                UpdateTrayIcon();
                if (refreshTheme && _settings.Theme == AppTheme.System && _trayMenu is { IsDisposed: false })
                    _trayMenu.ApplyTheme(_trayDark);
            }));
        }
        catch (InvalidOperationException)
        {
            // Shutdown may race a Windows display-preference notification.
        }
    }

    private static AppTheme GetWindowsTheme()
    {
        try
        {
            using RegistryKey? key =
                Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");

            object? value = key?.GetValue("AppsUseLightTheme");

            if (value is int intValue)
                return intValue == 0
                    ? AppTheme.Dark
                    : AppTheme.Light;
        }
        catch
        {
        }

        return AppTheme.Light;
    }

    private string L(string key) => Localization.Get(key, _settings.Language);
    private AppTheme GetEffectiveTheme() =>
        _settings.Theme == AppTheme.System
            ? GetWindowsTheme()
            : _settings.Theme;



    private void NotifyIcon_MouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            CancelPendingLeftClick();
            ShowTrayContextMenu(Cursor.Position);
            return;
        }

        if (e.Button != MouseButtons.Left)
            return;

        if (_leftClickPending)
        {
            CancelPendingLeftClick();
            ShowSettings(sender, e);
            return;
        }

        StartPendingLeftClick();
    }

    private void StartPendingLeftClick()
    {
        if (_leftClickTimer == null)
        {
            _leftClickTimer = new System.Windows.Forms.Timer();
            _leftClickTimer.Tick += LeftClickTimer_Tick;
        }

        _leftClickTimer.Stop();
        _leftClickScreenLocation = Cursor.Position;
        _leftClickTimer.Interval = Math.Max(1, SystemInformation.DoubleClickTime);
        _leftClickPending = true;
        _leftClickTimer.Start();
    }

    private void LeftClickTimer_Tick(object? sender, EventArgs e)
    {
        CancelPendingLeftClick();
        ShowTrayContextMenu(_leftClickScreenLocation);
    }

    private void CancelPendingLeftClick()
    {
        _leftClickPending = false;
        _leftClickTimer?.Stop();
    }

    private void ShowTrayContextMenu(Point screenLocation)
    {
        if (_trayMenu == null || _trayMenu.IsDisposed)
        {
            _trayMenu = new TrayContextMenuForm(
                _settings,
                _device,
                _isCharging,
                GetCurrentBatteryRemainingTime(),
                _trayDark ? AppTheme.Dark : AppTheme.Light,
                ShowSettings,
                ExitApplication);
            _trayMenu.FormClosed += (_, _) => _trayMenu = null;
        }
        else
        {
            _trayMenu.UpdateDevice(
                _device,
                _isCharging,
                GetCurrentBatteryRemainingTime());
        }

        _trayMenu.ShowAt(screenLocation);
    }

    private void ShowSettings(object? sender, EventArgs e)
    {
        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Show();
            _settingsForm.BringToFront();
            _settingsForm.Activate();
            return;
        }

        _settingsForm = new SettingsForm(
            _settings,
            _device,
            _isCharging,
            GetCurrentBatteryRemainingTime(),
            _updateCoordinator,
            InstallDownloadedUpdateAsync);
        _settingsForm.SettingsApplied += SettingsForm_SettingsApplied;
        _settingsForm.ExitRequested += ExitApplication;
        _settingsForm.DeviceMonitoringModeSaved += SettingsForm_DeviceMonitoringModeSaved;
        _settingsForm.DeviceAutoPowerOffSnapshotChanged += SettingsForm_DeviceAutoPowerOffSnapshotChanged;
        _settingsForm.FormClosed += SettingsForm_FormClosed;
        _settingsForm.Show();
        _settingsForm.BringToFront();
        _settingsForm.Activate();
    }

    private async void CheckCaptureOnStartup(object? sender, EventArgs e)
    {
        Application.Idle -= CheckCaptureOnStartup;
        if (InstallationGate.MonitorOnly)
        {
            _notifyIcon.ShowBalloonTip(10000, L("BetaDiagnosticsDialogTitle"), L("CaptureReadOnly"), ToolTipIcon.Warning);
            return;
        }
        try
        {
            await Task.Run(() =>
            {
                using var gate = InstallationGate.Enter(ApplicationRuntime.UserDataDirectory, startup: true);
                return BetaDiagnostics.GetResumeCandidate();
            });
            if (!_toastActivationDispatcher.IsDisposed && (BetaDiagnostics.RevocationPending ||
                (BetaDiagnostics.ScopeUnavailable && !BetaDiagnostics.ScopeBusy)))
                _notifyIcon.ShowBalloonTip(10000, Localization.Get("BetaDiagnosticsDialogTitle", _settings.Language),
                    Localization.Get(BetaDiagnostics.RevocationPending ? "BetaDiagnosticsCaptureRevokeFailure"
                        : "BetaDiagnosticsCheckFailed", _settings.Language), ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Diagnostics check unavailable: {ex.GetType().Name}");
        }
    }

    private static void QueueCaptureNotification(BetaDiagnostics.DetailedCaptureTransition kind,
        long generation, Action<Action> post, Action notify)
    {
        post(() =>
        {
            if (!BetaDiagnostics.IsCurrentTransition(kind, generation)) return;
            try { notify(); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Diagnostics toast unavailable: {ex.GetType().Name}");
            }
        });
    }

    private void OnDetailedCaptureTransitioned(BetaDiagnostics.DetailedCaptureTransition transition,
        int durationHours, long generation)
    {
        try
        {
            if (_toastActivationDispatcher.IsDisposed || !_toastActivationDispatcher.IsHandleCreated)
                return;

            void NotifyOnUiThread()
            {
                if (_toastActivationDispatcher.IsDisposed)
                    return;
                switch (transition)
                {
                    case BetaDiagnostics.DetailedCaptureTransition.Started:
                        _notificationService.ShowDetailedCaptureStarted(durationHours, _settings.Language);
                        break;
                    case BetaDiagnostics.DetailedCaptureTransition.Resumed:
                        DateTimeOffset? deadline = BetaDiagnostics.DetailedCaptureEndsAtUtc;
                        if (deadline.HasValue)
                            _notificationService.ShowDetailedCaptureResumed(
                                deadline.Value - DateTimeOffset.UtcNow, _settings.Language);
                        break;
                    case BetaDiagnostics.DetailedCaptureTransition.Completed:
                        _notificationService.ShowDetailedCaptureCompleted(_settings.Language,
                            BetaDiagnostics.IsEssentialLoggingEnabled);
                        break;
                    case BetaDiagnostics.DetailedCaptureTransition.Stopped:
                        _notificationService.ShowDetailedCaptureStopped(_settings.Language,
                            BetaDiagnostics.IsEssentialLoggingEnabled);
                        break;
                }
            }

            QueueCaptureNotification(transition, generation,
                callback => _toastActivationDispatcher.BeginInvoke(callback), NotifyOnUiThread);
        }
        catch (InvalidOperationException) { /* Application is shutting down. */ }
    }

    // Opening HBM again shows Settings in the instance that is already running.
    internal void ListenForLaunches(SingleInstance instance)
    {
        _instance = instance;
        instance.Listen(() =>
        {
            try
            {
                _toastActivationDispatcher.BeginInvoke((MethodInvoker)(() =>
                {
                    if (!_toastActivationDispatcher.IsDisposed) ShowSettings(null, EventArgs.Empty);
                }));
            }
            catch (InvalidOperationException) { /* Application is shutting down. */ }
        });
    }

    private void OnUpdateToastActivated()
    {
        if (_toastActivationDispatcher.IsDisposed || !_toastActivationDispatcher.IsHandleCreated)
            return;

        try
        {
            _toastActivationDispatcher.BeginInvoke((MethodInvoker)(() =>
            {
                if (_toastActivationDispatcher.IsDisposed)
                    return;

                UpdateNotificationService.ConsumePendingOpenAbout();
                ShowSettings(null, EventArgs.Empty);
                _settingsForm?.NavigateToAbout();
            }));
        }
        catch (InvalidOperationException)
        {
            // Ignore activations racing with normal application shutdown.
        }
    }

    private void SettingsForm_FormClosed(object? sender, FormClosedEventArgs e)
    {
        if (sender is SettingsForm form)
        {
            form.SettingsApplied -= SettingsForm_SettingsApplied;
            form.ExitRequested -= ExitApplication;
            form.DeviceMonitoringModeSaved -= SettingsForm_DeviceMonitoringModeSaved;
            form.DeviceAutoPowerOffSnapshotChanged -= SettingsForm_DeviceAutoPowerOffSnapshotChanged;
        }
        _settingsForm = null;
    }

    private void SettingsForm_DeviceAutoPowerOffSnapshotChanged(object? sender, EventArgs e)
    {
        _autoPowerOffSnapshotCts?.Cancel();
        UpdateTray();
    }

    private void SettingsForm_DeviceMonitoringModeSaved(object? sender, string model)
    {
        // The modal already persisted only this model's selection. Avoid applying
        // unrelated unsaved settings in the main window.
        if (!HyperXDeviceManager.IsSameDevice(_settings.SelectedDevice, model))
            return;

        SettingsForm_SettingsApplied(sender, EventArgs.Empty);
    }

    private void SettingsForm_SettingsApplied(object? sender, EventArgs e)
    {
        try
        {
            _updateCoordinator.PreferencesChanged();
            InitializeSelectedDevice();
            if (_alerts != AlertPreferences)
            {
                _alerts = AlertPreferences;
                _notificationService.ResetState();
                if (_device is { IsConnected: true } device)
                    _notificationService.Update(_settings.SelectedDevice, device.Battery, true, _isCharging, _settings);
            }
            RefreshTrayAppearance();
            _trayMenu?.ApplyLocalization();
            _trayMenu?.ApplyTheme(_trayDark);
            UpdateTray();
        }
        catch (Exception ex)
        {
            MessageBox.Show(_settingsForm, string.Format(L("SaveError"), ex.Message),
                Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void BatteryMonitor_BatteryChanged(object? sender, int battery)
    {
        UpdateBatteryRemainingTimeState();

        if (_device != null)
        {
            _notificationService.Update(
                _settings.SelectedDevice,
                battery,
                _device.IsConnected,
                _isCharging,
                _settings);
        }

        UpdateTray();
    }

    private void ResetAutoPowerOffSnapshot()
    {
        _autoPowerOffSnapshotCts?.Cancel();
        _autoPowerOffSnapshotCts = null;
        _autoPowerOffSession = null;
        _settings.RuntimeAutoPowerOffMinutes = null;
    }

    private async void StartAutoPowerOffSnapshot()
    {
        if (_device is not IAutoPowerOffDevice { SupportsAutoPowerOff: true } control ||
            _autoPowerOffSession == _device.SessionGeneration ||
            _device.Battery is < 0 or > 100)
            return;

        IHyperXDevice identity = _device;
        int generation = identity.SessionGeneration;
        _autoPowerOffSession = generation;
        CancellationTokenSource cts = new();
        _autoPowerOffSnapshotCts = cts;
        try
        {
            // One setting query per connection, not a recurring polling timer.
            int? value = await control.QueryAutoPowerOffAsync(cts.Token);
            if (!cts.IsCancellationRequested && ReferenceEquals(identity, _device) &&
                generation == identity.SessionGeneration && control.SupportsAutoPowerOff &&
                value is 0 or 10 or 20 or 30)
            {
                _settings.RuntimeAutoPowerOffMinutes = value;
                if (!InstallationGate.MonitorOnly && _settings.RememberVerifiedAutoPowerOff(_settings.SelectedDevice, value.Value))
                {
                    try { _settingsManager.Save(_settings); }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Could not persist verified Auto Power-Off: {ex.Message}");
                    }
                }
                _settingsForm?.RefreshRuntimeStatusSummary();
                UpdateTray();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Unknown stays 'Waiting'; no guessed settings. */ }
        finally
        {
            if (ReferenceEquals(_autoPowerOffSnapshotCts, cts))
                _autoPowerOffSnapshotCts = null;
            cts.Dispose();
        }
    }

    private void BatteryMonitor_ConnectionChanged(object? sender, bool connected)
    {
        if (!connected || (_autoPowerOffSession.HasValue && _autoPowerOffSession != _device?.SessionGeneration))
        {
            ResetAutoPowerOffSnapshot();
            _isCharging = false;
            _isMicrophoneMuted = false;
            _notificationService.ResetState();
        }

        UpdateBatteryRemainingTimeState();

        if (connected && _device != null)
        {
            _notificationService.Update(
                _settings.SelectedDevice,
                _device.Battery,
                true,
                _isCharging,
                _settings);
        }

        UpdateTray();
        if (connected) StartAutoPowerOffSnapshot();
    }

    private void BatteryMonitor_ChargingChanged(
        object? sender,
        bool charging)
    {
        _isCharging = charging;
        UpdateBatteryRemainingTimeState();

        if (_device != null)
        {
            _notificationService.Update(
                _settings.SelectedDevice,
                _device.Battery,
                _device.IsConnected,
                _isCharging,
                _settings);
        }

        UpdateTray();
    }

    private void BatteryMonitor_MicrophoneMuteChanged(
        object? sender,
        bool muted)
    {
        _isMicrophoneMuted = muted;

        if (!muted)
            _blinkState = false;

        _settingsForm?.RefreshRuntimeStatusSummary();
        UpdateTray();
    }

    private void BatteryMonitor_MicrophoneMuteStateInvalidated(object? sender, EventArgs e)
    {
        _isMicrophoneMuted = _device is { IsMicrophoneMuteStateKnown: true, IsMicrophoneMuted: true };
        _blinkState = false;
        _settingsForm?.RefreshRuntimeStatusSummary();
        UpdateTray();
    }

    private void UpdateTray()
    {
        UpdateTrayIcon();
        var remaining = GetCurrentBatteryRemainingTime();
        int battery = _device?.Battery ?? -1;
        bool connected = _device?.IsConnected == true && battery is >= 0 and <= 100;
        var status = new TrayStatus(_settings.SelectedDevice, _settings.Language, connected, battery,
            _isCharging, _device?.SupportsMicrophoneMuteMonitoring == true,
            _device?.IsMicrophoneMuteStateKnown == true, _device?.IsMicrophoneMuted == true,
            connected && _device is IAutoPowerOffDevice { SupportsAutoPowerOff: true }, _settings.RuntimeAutoPowerOffMinutes,
            HyperXDeviceManager.DisplayMode(_settings.GetMonitoringMode(_settings.SelectedDevice), _device),
            connected && !_isCharging ? BatteryRemainingTimeFormatter.Format(remaining, _settings.Language) : null);
        if (_lastStatus == status) return;
        UpdateNotifyIconTooltip(status);
        if (_trayMenu is { Visible: true })
            _trayMenu.UpdateDevice(_device, _isCharging, remaining);
        _lastStatus = status;
    }

    private void UpdateNotifyIconTooltip(TrayStatus snapshot)
    {
        bool selected = !string.IsNullOrWhiteSpace(snapshot.Selection);
        string model = HyperXDeviceManager.GetSelectionModelName(snapshot.Selection);
        string deviceName = selected
            ? Localization.DeviceDisplayName(model, _settings.Language)
            : L("UnknownHeadphones");
        bool connected = selected && snapshot.Connected;
        string batteryValue = L("SidebarWaiting");
        string? shortBatteryValue = null;
        if (connected)
        {
            int percent = snapshot.Battery;
            shortBatteryValue = snapshot.Charging ? $"{percent}% {L("TrayCharging")}" : $"{percent}%";
            string? remaining = snapshot.Remaining;
            batteryValue = remaining == null ? shortBatteryValue : $"{percent}% ({remaining})";
        }
        string status = !selected ? L("SidebarUnknown") : connected ? L("Connected") : L("Disconnected");
        List<string> lines = new(6)
        {
            ApplicationRuntime.TestIndicator + deviceName,
            status
        };
        if (connected)
            lines.Add($"{L("SidebarBattery")}: {batteryValue}");
        bool microphoneSupported = connected &&
            HyperXDeviceManager.SupportsMicrophoneMuteMonitoring(model, _device);
        if (microphoneSupported)
        {
            string microphoneValue = snapshot.Known
                ? (snapshot.Muted ? L("MicrophoneMuted") : L("MicrophoneOpen"))
                : L("SidebarWaiting");
            lines.Add($"{L("SidebarMicrophone")}: {microphoneValue}");
        }
        bool powerOffSupported = connected &&
            HyperXDeviceManager.SupportsAutoPowerOff(model) &&
            snapshot.PowerOff;
        if (powerOffSupported)
        {
            string offValue = snapshot.Minutes switch
            {
                0 => L("AutoPowerOffNever"),
                10 or 20 or 30 => $"{snapshot.Minutes} min",
                _ => L("SidebarWaiting")
            };
            lines.Add($"{L("SidebarAutoPowerOff")}: {offValue}");
        }
        if (selected)
        {
            string mode = L(snapshot.Mode == DeviceMonitoringMode.ListenOnly
                ? "MonitoringModeListenOnly" : "MonitoringModePolling");
            lines.Add($"{L("SidebarMonitoringMode")}: {mode}");
        }

        string tooltip = string.Join("\n", lines);
        if (tooltip.Length > NotifyIconMaximumTextLength && shortBatteryValue != null)
        {
            // Prefer reducing only the estimated-time suffix before dropping rows.
            lines[2] = $"{L("SidebarBattery")}: {shortBatteryValue}";
            tooltip = string.Join("\n", lines);
        }
        while (tooltip.Length > NotifyIconMaximumTextLength && lines.Count > 3)
        {
            // The native Windows NotifyIcon text is capped at 127 UTF-16 chars.
            // Drop the last optional line, never truncate a translated word.
            lines.RemoveAt(lines.Count - 1);
            tooltip = string.Join("\n", lines);
        }
        if (tooltip.Length > NotifyIconMaximumTextLength)
            tooltip = tooltip[..NotifyIconMaximumTextLength];
        if (_notifyIcon.Text != tooltip) _notifyIcon.Text = tooltip;
    }

    private void UpdateBatteryRemainingTimeState()
    {
        int battery = _device?.Battery ?? -1;
        bool connected = _device?.IsConnected == true;

        // Bluetooth runtime percentages must not contaminate the historical HID
        // discharge model: nominal battery life differs between transports.
        bool isBluetooth = _device is BluetoothFallbackDevice fallback && fallback.IsUsingBluetooth;
        bool historyChanged = _batteryRemainingTimeEstimator.Observe(
            _settings.SelectedDevice,
            battery,
            connected && !isBluetooth,
            _isCharging);

        if (historyChanged && !InstallationGate.MonitorOnly)
        {
            try
            {
                _batteryRemainingTimeEstimator.SaveHistory(_settingsManager);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Could not save battery history: {ex.Message}");
            }
        }

        _settingsForm?.SetBatteryStatus(_isCharging, GetCurrentBatteryRemainingTime());
    }

    private TimeSpan? GetCurrentBatteryRemainingTime() =>
        _device is BluetoothFallbackDevice fallback && fallback.IsUsingBluetooth
            ? null
            : _batteryRemainingTimeEstimator.EstimateRemaining(
                _settings.SelectedDevice,
                _device?.Battery ?? -1,
                _device?.IsConnected == true,
                _isCharging);

    private void RefreshTrayAppearance()
    {
        int pixels = GetTrayIconPixelSize();
        bool dark = GetEffectiveTheme() == AppTheme.Dark;
        if (pixels == _trayPixels && dark == _trayDark) return;
        _trayPixels = pixels;
        _trayDark = dark;
        _currentFrame = _alternateFrame = null;
        _alternateIcon?.Dispose();
        _alternateIcon = null;
    }

    private void BlinkTick(object? sender, EventArgs e)
    {
        _blinkState = !_blinkState;
        UpdateTrayIcon();
    }

    private void UpdateTrayIcon()
    {
        if (_trayPixels == 0) RefreshTrayAppearance();
        bool connected = _device?.IsConnected == true && !string.IsNullOrWhiteSpace(_settings.SelectedDevice);
        int battery = connected ? _device!.Battery : -1;
        bool charging = _isCharging && connected && battery >= 0;
        bool indicator = _settings.DisplayMode == BatteryDisplayMode.BatteryIndicator;
        bool mute = ShouldShowMicrophoneMuteIcon();
        // Static and charging-indicator icons already show the critical alternate frame.
        bool blink = mute || (_settings.BlinkOnCriticalBattery && battery >= 0 &&
            battery <= _settings.CriticalBatteryPercent &&
            _settings.DisplayMode != BatteryDisplayMode.StaticIcon && !(indicator && charging));
        if (blink && _blinkTimer == null)
        {
            _blinkTimer = new System.Windows.Forms.Timer { Interval = 600 };
            _blinkTimer.Tick += BlinkTick;
            _blinkTimer.Start();
        }
        else if (!blink && _blinkTimer != null)
        {
            _blinkTimer.Dispose();
            _blinkTimer = null;
            _blinkState = false;
        }

        TrayFrame frame;
        if (_blinkState && mute)
            frame = new(MicrophoneMuteIconFileSuffix, 0, false);
        else if (battery is < 0 or > 100)
            frame = new(DisconnectedIconFileSuffix, 0, false);
        else if (_blinkState || _settings.DisplayMode == BatteryDisplayMode.StaticIcon)
            frame = new(".ico", 0, charging, charging && _settings.DisplayMode == BatteryDisplayMode.Advanced
                ? _settings.AdvancedDisplayMode : null);
        else if (indicator)
            frame = new(charging ? "_charging.ico" : battery switch
            {
                >= 50 => "_green.ico",
                >= 30 => "_yellow.ico",
                >= 15 => "_orange.ico",
                _ => "_red.ico"
            }, 0, false);
        else
            frame = new(null, battery, charging, _settings.AdvancedDisplayMode, GetBatteryColor(battery));

        // Keep just the displayed icon and the opposite phase while blinking.
        if (!blink)
        {
            _alternateIcon?.Dispose();
            _alternateIcon = null;
            _alternateFrame = null;
        }
        if (_currentFrame == frame) return;
        Icon? next = null;
        try
        {
            if (_alternateFrame == frame)
            {
                next = _alternateIcon;
                _alternateIcon = null;
                _alternateFrame = null;
            }
            else
            {
                next = CreateTrayIcon(frame);
            }
            _notifyIcon.Icon = next;
            _alternateIcon?.Dispose();
            if (blink)
            {
                _alternateIcon = _currentApplicationIcon;
                _alternateFrame = _currentFrame;
            }
            else
                _currentApplicationIcon?.Dispose();
            _currentApplicationIcon = next;
            _currentFrame = frame;
        }
        catch
        {
            next?.Dispose();
        }
    }

    private Icon CreateTrayIcon(TrayFrame frame)
    {
        Icon icon;
        if (frame.Suffix != null)
            icon = LoadIconFile(GetThemePrefix() + frame.Suffix);
        else
        {
            int battery = frame.Battery;
            Color color = frame.Color;
            icon = frame.Advanced switch
            {
                AdvancedDisplayMode.BatteryGradient => CreateRenderedIcon(color, null, true),
                AdvancedDisplayMode.BatteryIndicator => CreateRenderedIcon(color, battery, false),
                AdvancedDisplayMode.PercentageText => CreatePercentageOverlayIcon(battery, color),
                _ => LoadIconFile(GetThemePrefix() + ".ico")
            };
        }
        if (!frame.Overlay) return icon;
        using (icon) return CreateChargingOverlayIcon(icon, frame.Advanced);
    }

    private bool ShouldShowMicrophoneMuteIcon() =>
        _settings.ShowMicrophoneMuteInSystray &&
        _isMicrophoneMuted &&
        _device?.IsConnected == true &&
        _device.IsMicrophoneMuteStateKnown &&
        _device.SupportsMicrophoneMuteMonitoring;

    private string GetThemePrefix() => _trayDark ? "dark" : "light";

    // Use the DPI of the Windows notification-area taskbar, not the Settings
    // window (which may be on another monitor with a different scale factor).
    private static int GetTrayIconPixelSize()
    {
        try
        {
            IntPtr taskbar = FindWindowNative("Shell_TrayWnd", null);
            uint dpi = taskbar != IntPtr.Zero ? GetDpiForWindowNative(taskbar) : 0;
            if (dpi == 0)
                dpi = 96;
            int pixels = GetSystemMetricsForDpiNative(49, dpi); // SM_CXSMICON
            if (pixels > 0)
                return Math.Clamp(pixels, 16, 256);
        }
        catch (EntryPointNotFoundException) { /* Windows fallback below */ }
        catch (DllNotFoundException) { /* Windows fallback below */ }
        return Math.Max(16, SystemInformation.SmallIconSize.Width);
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowNative(string? className, string? windowName);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint GetDpiForWindowNative(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "GetSystemMetricsForDpi")]
    private static extern int GetSystemMetricsForDpiNative(int index, uint dpi);

    internal static int GetSourceIconSize(int targetPixels)
    {
        ReadOnlySpan<int> sizes = [16, 24, 32, 48, 64, 128, 256];
        foreach (int nativeSize in sizes)
            if (targetPixels <= nativeSize)
                return nativeSize;
        return 256;
    }

    private Icon LoadIconFile(string fileName, int? sourceSize = null)
    {
        string path = AssetPaths.GetThemeIconPath(
            _trayDark, fileName);
        try
        {
            if (File.Exists(path))
            {
                int pixels = sourceSize ?? _trayPixels;
                return new Icon(path, new Size(pixels, pixels));
            }
        }
        catch { /* Preserve existing associated-icon fallback. */ }
        return Icon.ExtractAssociatedIcon(Application.ExecutablePath)
            ?? new Icon(SystemIcons.Application, SystemIcons.Application.Size);
    }

    private static void ConfigureTrayGraphics(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    // The shipped .ico contains native 16/24/32/48/64/128/256 px frames.
    // Select a native frame >= the requested output and downsample, never
    // enlarge a 16x16 bitmap when Windows' taskbar DPI needs 20/24/32+ px.
    private static Bitmap RasterizeIcon(Icon source, int outputPixels)
    {
        int size = GetSourceIconSize(outputPixels);
        using Icon? native = source.Width == size && source.Height == size
            ? null : new Icon(source, new Size(size, size));
        using Bitmap nativeBitmap = (native ?? source).ToBitmap();
        Bitmap bitmap = new(outputPixels, outputPixels, PixelFormat.Format32bppArgb);
        try
        {
            using Graphics graphics = Graphics.FromImage(bitmap);
            ConfigureTrayGraphics(graphics);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.Clear(Color.Transparent);
            graphics.DrawImage(nativeBitmap,
                new Rectangle(0, 0, outputPixels, outputPixels),
                new Rectangle(0, 0, nativeBitmap.Width, nativeBitmap.Height),
                GraphicsUnit.Pixel);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private Bitmap RenderThemeBitmap(int pixels)
    {
        using Icon source = LoadIconFile($"{GetThemePrefix()}.ico", GetSourceIconSize(pixels));
        return RasterizeIcon(source, pixels);
    }

    private Icon CreateChargingOverlayIcon(Icon baseIcon, AdvancedDisplayMode? mode)
    {
        int pixels = _trayPixels;
        using Bitmap bitmap = new(pixels, pixels, PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        ConfigureTrayGraphics(graphics);
        graphics.Clear(Color.Transparent);
        using Bitmap iconBitmap = RasterizeIcon(baseIcon, pixels);
        // All bolt geometry is authored at logical 16x16; scale its strokes
        // and paths together with the original headset bitmap.
        graphics.ScaleTransform(pixels / 16f, pixels / 16f);
        graphics.DrawImage(iconBitmap, 0, 0, 16, 16);

        switch (mode)
        {
            case AdvancedDisplayMode.BatteryIndicator: DrawChargingBoltInsideBattery(graphics); break;
            case AdvancedDisplayMode.PercentageText: DrawChargingBoltAfterPercentage(graphics); break;
            case AdvancedDisplayMode.BatteryGradient: DrawChargingBoltCentered(graphics); break;
            default: DrawChargingBoltOnRight(graphics); break;
        }

        graphics.ResetTransform();
        return BitmapToIcon(bitmap);
    }

	private void DrawChargingBoltCentered(Graphics graphics)
	{
		using var path = new GraphicsPath();

		path.AddPolygon(new[]
		{
			new PointF(10.0f, 1.5f),
			new PointF(5.4f, 7.3f),
			new PointF(7.8f, 7.3f),
			new PointF(6.1f, 14.5f),
			new PointF(11.1f, 6.2f),
			new PointF(8.7f, 6.2f)
		});

		using var outlineBrush = new SolidBrush(
			Color.FromArgb(235, 0, 0, 0));

		graphics.FillPath(outlineBrush, path);

		using var innerPath = new GraphicsPath();

		innerPath.AddPolygon(new[]
		{
			new PointF(9.4f, 2.8f),
			new PointF(6.8f, 6.6f),
			new PointF(8.5f, 6.6f),
			new PointF(7.3f, 11.8f),
			new PointF(10.0f, 6.8f),
			new PointF(8.4f, 6.8f)
		});

		using var chargingBrush = new SolidBrush(Color.LimeGreen);

		graphics.FillPath(chargingBrush, innerPath);
	}

	private void DrawChargingBoltOnRight(Graphics graphics)
	{
		using var path = new GraphicsPath();

		path.AddPolygon(new[]
		{
			new PointF(15.5f, 0.5f),
			new PointF(8.8f, 8.0f),
			new PointF(11.9f, 8.0f),
			new PointF(9.5f, 15.5f),
			new PointF(17.0f, 6.0f),
			new PointF(13.6f, 6.0f)
		});

		using var outlineBrush = new SolidBrush(
			Color.FromArgb(235, 0, 0, 0));

		graphics.FillPath(outlineBrush, path);

		using var innerPath = new GraphicsPath();

		innerPath.AddPolygon(new[]
		{
			new PointF(14.8f, 2.2f),
			new PointF(10.5f, 7.2f),
			new PointF(13.0f, 7.2f),
			new PointF(11.2f, 12.8f),
			new PointF(15.5f, 6.8f),
			new PointF(13.2f, 6.8f)
		});

		using var chargingBrush = new SolidBrush(Color.LimeGreen);

		graphics.FillPath(chargingBrush, innerPath);
	}

	private void DrawChargingBoltInsideBattery(Graphics graphics)
	{
		using var path = new GraphicsPath();

		path.AddPolygon(new[]
		{
			new PointF(15.5f, 2.0f),
			new PointF(10.5f, 8.0f),
			new PointF(12.9f, 8.0f),
			new PointF(11.0f, 14.5f),
			new PointF(16.8f, 6.0f),
			new PointF(13.9f, 6.0f)
		});

		using var outlineBrush = new SolidBrush(
			Color.FromArgb(235, 0, 0, 0));

		graphics.FillPath(outlineBrush, path);

		using var innerPath = new GraphicsPath();

		innerPath.AddPolygon(new[]
		{
			new PointF(14.8f, 3.0f),
			new PointF(11.5f, 7.5f),
			new PointF(13.5f, 7.5f),
			new PointF(12.2f, 12.0f),
			new PointF(15.3f, 6.8f),
			new PointF(13.5f, 6.8f)
		});

		using var chargingBrush = new SolidBrush(Color.LimeGreen);

		graphics.FillPath(chargingBrush, innerPath);
	}

	private void DrawChargingBoltAfterPercentage(Graphics graphics)
	{
		using var path = new GraphicsPath();

		path.AddPolygon(new[]
		{
			new PointF(15.8f, 2.5f),
			new PointF(12.8f, 7.0f),
			new PointF(14.3f, 7.0f),
			new PointF(13.0f, 12.5f),
			new PointF(16.5f, 7.0f),
			new PointF(14.9f, 7.0f)
		});

		using var outlineBrush = new SolidBrush(
			Color.FromArgb(235, 0, 0, 0));

		graphics.FillPath(outlineBrush, path);

		using var innerPath = new GraphicsPath();

		innerPath.AddPolygon(new[]
		{
			new PointF(15.3f, 3.5f),
			new PointF(13.5f, 6.5f),
			new PointF(14.8f, 6.5f),
			new PointF(13.9f, 10.3f),
			new PointF(15.7f, 6.7f),
			new PointF(14.5f, 6.7f)
		});

		using var chargingBrush = new SolidBrush(Color.LimeGreen);

		graphics.FillPath(chargingBrush, innerPath);
	}

    private Icon CreateRenderedIcon(Color batteryColor, int? battery, bool colorizeHeadset)
    {
        int pixels = _trayPixels;
        if (colorizeHeadset && !battery.HasValue)
        {
            using Bitmap headset = RenderThemeBitmap(pixels);
            // Recolor per-pixel while keeping the high-resolution icon's
            // original alpha coverage (including its antialiased edges).
            for (int y = 0; y < headset.Height; y++)
            for (int x = 0; x < headset.Width; x++)
            {
                Color sourcePixel = headset.GetPixel(x, y);
                if (sourcePixel.A != 0)
                    headset.SetPixel(x, y, Color.FromArgb(sourcePixel.A,
                        batteryColor.R, batteryColor.G, batteryColor.B));
            }
            return BitmapToIcon(headset);
        }

        using Bitmap composite = new(pixels, pixels, PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(composite);
        ConfigureTrayGraphics(graphics);
        graphics.Clear(Color.Transparent);
        using Bitmap headsetBitmap = RenderThemeBitmap(pixels);
        graphics.ScaleTransform(pixels / 16f, pixels / 16f);
        // Preserve the headset-left/battery-right composition and margins.
        graphics.DrawImage(headsetBitmap, 0, 0, 11, 16);
        if (battery.HasValue)
            DrawBattery(graphics, 9, 1, 7, 14, battery.Value, batteryColor);
        graphics.ResetTransform();
        return BitmapToIcon(composite);
    }

    private Icon CreatePercentageOverlayIcon(int battery, Color textColor)
    {
        int pixels = _trayPixels;
        using Bitmap bitmap = new(pixels, pixels, PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        ConfigureTrayGraphics(graphics);
        graphics.Clear(Color.Transparent);
        using Bitmap iconBitmap = RenderThemeBitmap((int)Math.Ceiling(pixels * 18f / 16f));
        graphics.ScaleTransform(pixels / 16f, pixels / 16f);
        graphics.DrawImage(iconBitmap, -1, -1, 18, 18);

        using Font font = new("Segoe UI", 5.5f, FontStyle.Bold, GraphicsUnit.Point);
        string text = $"{battery}%";
        SizeF size = graphics.MeasureString(text, font);
        float backgroundWidth = Math.Min(15f, size.Width + 4f);
        const float backgroundHeight = 8f;
        float backgroundX = (16f - backgroundWidth) / 2f;
        float backgroundY = (16f - backgroundHeight) / 2f;
        Color backgroundColor = _trayDark
            ? Color.FromArgb(205, 20, 20, 22) : Color.FromArgb(215, 245, 245, 245);
        using SolidBrush backgroundBrush = new(backgroundColor);
        using GraphicsPath backgroundPath = new();
        const float radius = 2f;
        float diameter = radius * 2f;
        backgroundPath.AddArc(backgroundX, backgroundY, diameter, diameter, 180, 90);
        backgroundPath.AddArc(backgroundX + backgroundWidth - diameter, backgroundY,
            diameter, diameter, 270, 90);
        backgroundPath.AddArc(backgroundX + backgroundWidth - diameter,
            backgroundY + backgroundHeight - diameter, diameter, diameter, 0, 90);
        backgroundPath.AddArc(backgroundX, backgroundY + backgroundHeight - diameter,
            diameter, diameter, 90, 90);
        backgroundPath.CloseFigure();
        graphics.FillPath(backgroundBrush, backgroundPath);
        float x = backgroundX + (backgroundWidth - size.Width) / 2f;
        float y = backgroundY + (backgroundHeight - size.Height) / 2f - 0.8f;
        using SolidBrush outlineBrush = new(_trayDark
            ? Color.Black : Color.White);
        graphics.DrawString(text, font, outlineBrush, x - 0.7f, y);
        graphics.DrawString(text, font, outlineBrush, x + 0.7f, y);
        graphics.DrawString(text, font, outlineBrush, x, y - 0.7f);
        graphics.DrawString(text, font, outlineBrush, x, y + 0.7f);
        using SolidBrush brush = new(textColor);
        graphics.DrawString(text, font, brush, x, y);
        graphics.ResetTransform();
        return BitmapToIcon(bitmap);
    }

    private void DrawBattery(
        Graphics graphics,
        int x,
        int y,
        int width,
        int height,
        int percentage,
        Color fillColor)
    {
        Color outlineColor =
            _trayDark
                ? Color.FromArgb(248, 248, 248)
                : Color.FromArgb(70, 70, 70);

        // Strong, compact outline comparable to the reference tray glyph.
        const float outlineWidth = 1.55f;

        using var pen =
            new Pen(
                outlineColor,
                outlineWidth);

        pen.Alignment = PenAlignment.Center;

        DrawRoundedRectangle(
            graphics,
            pen,
            x,
            y + 2,
            width,
            height - 2,
            1.2f);

        using var terminal =
            new SolidBrush(outlineColor);

        FillRoundedRectangle(
            graphics,
            terminal,
            x + 1,
            y,
            width - 2,
            2.5f,
            0.8f);

        // Opaque dark interior for the unfilled portion of the battery.
        // This is deliberately not transparent: the tray background must
        // never show through the empty charge area.
        Color emptyColor =
            _trayDark
                ? Color.FromArgb(38, 38, 40)
                : Color.FromArgb(55, 55, 58);

        using var empty = new SolidBrush(emptyColor);
        FillRoundedRectangle(
            graphics,
            empty,
            x + 1.2f,
            y + 3.2f,
            width - 2.4f,
            height - 4.2f,
            0.7f);

        int innerHeight =
            Math.Max(
                0,
                (height - 6) *
                Math.Clamp(percentage, 0, 100) /
                100);

        if (innerHeight > 0)
        {
            using var fill =
                new SolidBrush(fillColor);

            graphics.FillRectangle(
                fill,
                x + 1.2f,
                y + height - 1.1f - innerHeight,
                width - 2.4f,
                innerHeight);
        }
    }

    private static void DrawRoundedRectangle(
        Graphics graphics,
        Pen pen,
        float x,
        float y,
        float width,
        float height,
        float radius)
    {
        using var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        graphics.DrawPath(pen, path);
    }

    private static void FillRoundedRectangle(
        Graphics graphics,
        Brush brush,
        float x,
        float y,
        float width,
        float height,
        float radius)
    {
        using var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        graphics.FillPath(brush, path);
    }

    private static Icon BitmapToIcon(Bitmap bitmap)
    {
        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIconNative(hIcon);
        }
    }

    [DllImport("user32.dll", EntryPoint = "DestroyIcon", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIconNative(IntPtr hIcon);

    private Color GetBatteryColor(int battery)
    {
        battery = Math.Clamp(battery, 0, 100);

        // Both profile normalization and the validated editor keep thresholds descending.
        var colors = _settings.BatteryColors;

        if (colors.Count == 0)
            return Color.LimeGreen;

        // The first configured range whose threshold is at or below the
        // current battery level is the active color.
        int activeIndex = -1;
        for (int i = 0; i < colors.Count; i++)
        {
            if (battery >= colors[i].MinimumPercent)
            {
                activeIndex = i;
                break;
            }
        }

        if (activeIndex < 0)
            activeIndex = colors.Count - 1;

        Color activeColor = colors[activeIndex].Color;

        if (!_settings.UseGradient ||
            _settings.GradientPercent <= 0 ||
            activeIndex >= colors.Count - 1)
        {
            return activeColor;
        }

        BatteryColorSettings lower = colors[activeIndex + 1];
        int transition = Math.Clamp(_settings.GradientPercent, 0, 50);
        int start = colors[activeIndex].MinimumPercent;
        int end = Math.Max(lower.MinimumPercent, start - transition);

        if (battery >= end && battery < start)
        {
            double t = (start - battery) / (double)Math.Max(1, start - end);
            return Blend(activeColor, lower.Color, t);
        }

        return activeColor;
    }

    private static Color Blend(Color first, Color second, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (int)Math.Round(first.R + (second.R - first.R) * t),
            (int)Math.Round(first.G + (second.G - first.G) * t),
            (int)Math.Round(first.B + (second.B - first.B) * t));
    }
    private async Task<bool> InstallDownloadedUpdateAsync(UpdateSnapshot selection)
    {
        if (InstallationGate.MonitorOnly || !ApplicationRuntime.CanInstallUpdates)
            return false;

        try { InstallationGate.Verify(ApplicationRuntime.UserDataDirectory); }
        catch (InstallationGate.Blocked) { return false; }
        VerifiedInstaller? installer = await _updateCoordinator.PrepareInstallationAsync(selection);
        if (installer is null || !await UpdateInstallerLauncher.TryStartAsync(installer, () => _updateCoordinator.IsCurrent(selection)))
            return false;

        // The launcher verifies the installer again after this process has exited.
        // ExitThreadCore disposes the updater, forms, tray icons, timers and HID.
        ExitThread();
        return true;
    }

    private void ExitApplication(object? sender, EventArgs e) => ExitThread();

    protected override void ExitThreadCore()
    {
        _instance?.Dispose(); // A launch from now on must start a new process, not signal this one.
        BetaDiagnostics.DetailedCaptureTransitioned -= OnDetailedCaptureTransitioned;
        Application.Idle -= CheckCaptureOnStartup;
        Application.Idle -= Application_Idle;
        UpdateNotificationService.OpenAboutRequested -= OnUpdateToastActivated;
        _toastActivationDispatcher.Dispose();
        _updateCoordinator.Dispose();
        _settingsForm?.Close();
        _blinkTimer?.Stop();
        _blinkTimer?.Dispose();
        _blinkTimer = null;
        _leftClickTimer?.Stop();
        _leftClickTimer?.Dispose();
        _leftClickTimer = null;

        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        _notifyIcon.MouseUp -= NotifyIcon_MouseUp;
        _trayMenu?.Close();
        _trayMenu?.Dispose();
        _trayMenu = null;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentApplicationIcon?.Dispose();
        _currentApplicationIcon = null;

        DisposeDeviceMonitor();
        _notificationService.ResetState();
        _alternateIcon?.Dispose();
        base.ExitThreadCore();
    }
}

