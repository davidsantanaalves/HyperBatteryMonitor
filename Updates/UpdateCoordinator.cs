using HyperXBatteryTray.Settings;

namespace HyperXBatteryTray.Updates;

internal enum UpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Downloaded,
    InstallationFailed,
    Error,
    StoreManaged
}

internal sealed record UpdateSnapshot(
    UpdateStatus Status, string? Version = null, int Percent = 0,
    bool IsStableRollback = false, UpdateChannel Channel = default,
    AvailableRelease? Offer = null, DownloadedUpdate? Cached = null);

internal sealed record VerifiedInstaller(string Path, DownloadedUpdate Metadata, string ReceiptPath,
    string ReceiptHash, long Checked, long Expires);

/// <summary>
/// Coordinates discovery, downloads, persistence and noninteractive notifications.
/// The separate launcher is started by the application context only after user approval.
/// </summary>
internal sealed class UpdateCoordinator : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan MaximumTimerDelay = TimeSpan.FromDays(24);

    private readonly AppSettings _settings;
    private readonly GitHubReleaseChecker _checker = new();
    private readonly UpdateStateStore _store = new();
    private readonly UpdateDownloader _downloader;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly System.Threading.Timer? _checkTimer;
    private readonly System.Threading.Timer? _reminderTimer;
    private readonly string _installedVersion;
    private readonly bool _storeManaged;
    private AvailableRelease? _available;
    private UpdateChannel _activeChannel;
    private UpdateDownloadMode _activeDownloadMode;
    private string? _lastAvailableNotificationTag;
    private bool _started;
    private bool _disposed;
    private volatile UpdateSnapshot _snapshot;
    private int _reminderRetries;

    internal event Action<UpdateSnapshot>? Changed;

    internal UpdateSnapshot Snapshot => _snapshot;
    // The release was already validated by GitHubReleaseChecker. Expose its
    // release notes without a second unauthenticated browser/web request.
    internal AvailableRelease? ReleaseForSnapshot =>
        _available is { } release &&
        string.Equals(release.Tag, _snapshot.Version, StringComparison.Ordinal)
            ? release
            : null;

    internal bool IsStoreManaged => _storeManaged;
    internal bool CanCheck => _started && !_disposed && !_storeManaged && !InstallationGate.MonitorOnly;
    internal bool IsReminderScheduled => !_storeManaged && _store.Load()?.InstallationDeferred == true;

    internal UpdateCoordinator(AppSettings settings)
    {
        _settings = settings;
        _activeChannel = settings.UpdateChannel;
        _activeDownloadMode = settings.UpdateDownloadMode;
        _lifetimeToken = _shutdown.Token;
        _downloader = new UpdateDownloader(_store);
        _storeManaged = WindowsPackageDetector.IsPackaged();
        _installedVersion = AppReleaseInfo.SemanticVersion;
        _snapshot = new UpdateSnapshot(_storeManaged ? UpdateStatus.StoreManaged : UpdateStatus.Idle);

        if (!_storeManaged)
        {
            _checkTimer = new System.Threading.Timer(_state => { _ = CheckAsync(false); }, null,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _reminderTimer = new System.Threading.Timer(_state => { _ = RemindAsync(); }, null,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    internal async Task StartAsync()
    {
        if (_started || _disposed || _storeManaged || InstallationGate.MonitorOnly)
            return;
        try
        {
            await Task.Run(() =>
            {
                using var gate = InstallationGate.Enter(ApplicationRuntime.UserDataDirectory, startup: true);
                if (_lifetimeToken.IsCancellationRequested) return;
                _store.CleanupAbandonedDownloads();
                if (!_lifetimeToken.IsCancellationRequested)
                    _store.CleanupOrphanedInstallersAfterCleanInstall();
            }, _lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { return; }
        catch (InstallationGate.Blocked) { return; }

        if (_disposed) return;
        _activeChannel = _settings.UpdateChannel;
        _activeDownloadMode = _settings.UpdateDownloadMode;
        _started = true;
        _checkTimer?.Change(CheckInterval, CheckInterval);
        await CheckAsync(false, startup: true);
    }

    internal void PreferencesChanged()
    {
        if (_disposed || _storeManaged || !_started ||
            (_activeChannel == _settings.UpdateChannel &&
             _activeDownloadMode == _settings.UpdateDownloadMode))
            return;

        bool channelChanged = _activeChannel != _settings.UpdateChannel;
        if (channelChanged) Publish(new UpdateSnapshot(UpdateStatus.Checking));
        _activeChannel = _settings.UpdateChannel;
        _activeDownloadMode = _settings.UpdateDownloadMode;
        // Recheck on channel changes. Changing only the download preference to
        // automatic can use an already-validated release discovered this session.
        var selection = Snapshot;
        if (!channelChanged && _settings.UpdateDownloadMode == UpdateDownloadMode.DownloadAutomatically &&
            selection.Status == UpdateStatus.Available && !selection.IsStableRollback)
            _ = DownloadAvailableAsync(selection);
        else
            _ = CheckAsync(false);
    }

    internal async Task CheckAsync(bool manual, bool startup = false)
    {
        if (!CanCheck)
            return;
        try { await _operationGate.WaitAsync(_lifetimeToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            // The cache probe opens files synchronously before its first await.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (_lifetimeToken.IsCancellationRequested) return;
            Publish(new UpdateSnapshot(UpdateStatus.Checking));
            UpdateChannel channel = _settings.UpdateChannel;
            DownloadedUpdate? cached = await _store.GetEligibleAsync(_installedVersion, channel,
                _lifetimeToken).ConfigureAwait(false);
            if (_disposed || channel != _settings.UpdateChannel) return;
            if (cached is not null)
            {
                if (startup && _store.HasInstallationFailure())
                {
                    UpdateNotificationService.InstallationFailed(cached.Tag, _settings.Language);
                    _store.DeferInstallation(DateTimeOffset.UtcNow);
                }
                Publish(CachedSnapshot(cached));
                if (startup && cached.InstallationDeferred && !_store.HasInstallationFailure())
                {
                    UpdateNotificationService.Reminder(cached.Tag, _settings.Language);
                    _store.MarkReminderShown(DateTimeOffset.UtcNow);
                }
                ArmReminder();
            }

            AvailableRelease? release;
            try
            {
                release = await _checker.FindUpdateAsync(_installedVersion, channel,
                    _lifetimeToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or
                System.Text.Json.JsonException or InvalidDataException or TaskCanceledException)
            {
                Publish(cached is not null
                    ? CachedSnapshot(cached)
                    : new UpdateSnapshot(UpdateStatus.Error));
                return;
            }

            if (_disposed || channel != _settings.UpdateChannel) return;
            _available = release;
            if (cached != null && (release == null || !cached.Matches(release)))
                ReleaseTrust.BlockOffline(_store.GetInstallerPath(cached));
            if (release is null)
            {
                Publish(new UpdateSnapshot(UpdateStatus.UpToDate));
                return;
            }

            if (cached is not null && cached.Matches(release))
            {
                Publish(CachedSnapshot(cached));
                return;
            }

            bool isStableRollback = IsStableRollback(release.Version, channel);
            // Never download an older Stable automatically. A channel switch that
            // lowers the installed version always requires deliberate consent.
            if (!isStableRollback &&
                _settings.UpdateDownloadMode == UpdateDownloadMode.DownloadAutomatically)
            {
                await DownloadCoreAsync(release, channel).ConfigureAwait(false);
                return;
            }

            Publish(new UpdateSnapshot(UpdateStatus.Available, release.Tag, 0, isStableRollback, channel, release));
            if (!isStableRollback && !manual && _lastAvailableNotificationTag != release.Tag)
            {
                _lastAvailableNotificationTag = release.Tag;
                UpdateNotificationService.Available(release.Tag, _settings.Language);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Shutdown cancels network I/O and hashing without a user-visible error.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            Publish(new UpdateSnapshot(UpdateStatus.Error));
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal bool IsCurrent(UpdateSnapshot selection) =>
        CanCheck && ReferenceEquals(selection, _snapshot) && selection.Channel == _settings.UpdateChannel;

    internal async Task DownloadAvailableAsync(UpdateSnapshot selection)
    {
        if (!CanCheck)
            return;
        try { await _operationGate.WaitAsync(_lifetimeToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (!IsCurrent(selection) || selection.Offer is not { } release)
                return;
            if (!ReleaseVersion.TryParse(_installedVersion, out ReleaseVersion installed) ||
                !UpdateChannelPolicy.IsEligibleTarget(installed, release.Version,
                    _settings.UpdateChannel))
                return;
            await DownloadCoreAsync(release, selection.Channel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            Publish(new UpdateSnapshot(UpdateStatus.Error));
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal void RemindLater()
    {
        if (!CanCheck ||
            _snapshot.Status is not (UpdateStatus.Downloaded or UpdateStatus.InstallationFailed))
            return;
        try
        {
            _store.DeferInstallation(DateTimeOffset.UtcNow);
            ArmReminder();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Serialize the final cache validation with update checks/downloads. The caller
    /// launches the helper and then performs the normal WinForms ExitThread().
    /// </summary>
    internal async Task<VerifiedInstaller?> PrepareInstallationAsync(UpdateSnapshot selection)
    {
        if (_storeManaged || !ApplicationRuntime.CanInstallUpdates || !IsCurrent(selection))
            return null;
        try { await _operationGate.WaitAsync(_lifetimeToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        try
        {
            DownloadedUpdate? update = await _store.GetEligibleAsync(_installedVersion,
                _settings.UpdateChannel, _lifetimeToken).ConfigureAwait(false);
            if (update is null || selection.Cached is not { } expected ||
                expected.Tag != update.Tag || expected.Sha256 != update.Sha256 || expected.SizeBytes != update.SizeBytes || !IsCurrent(selection))
                return null;

            byte[]? proof = null;
            AvailableRelease? trusted = null;
            try
            {
                trusted = await _checker.FindUpdateAsync(_installedVersion, selection.Channel,
                    _lifetimeToken).ConfigureAwait(false);
                if (trusted is null || !update.Matches(trusted))
                {
                    ReleaseTrust.BlockOffline(_store.GetInstallerPath(update));
                    throw new InvalidDataException("GitHub release no longer matches.");
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == null &&
                ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError &&
                !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
            {
                // No fallback after an HTTP response, TLS failure or missing/invalid proof.
            }
            string path = _store.GetInstallerPath(update);
            try
            {
                if (trusted != null)
                    proof = await _checker.FetchProofAsync(trusted, _lifetimeToken).ConfigureAwait(false);
                if (!IsCurrent(selection)) return null;
                return ReleaseTrust.Project.Authorize(path, update, _installedVersion,
                    selection.Channel, proof, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            catch (InvalidDataException) when (trusted != null)
            {
                ReleaseTrust.BlockOffline(path);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidDataException or OperationCanceledException or HttpRequestException or System.Text.Json.JsonException)
        {
            Publish(new UpdateSnapshot(UpdateStatus.Error));
            return null;
        }
        finally { _operationGate.Release(); }
    }

    internal void ClearInstallationFailure() => _store.ClearInstallationResult();

    private bool IsStableRollback(ReleaseVersion target, UpdateChannel channel) =>
        ReleaseVersion.TryParse(_installedVersion, out ReleaseVersion installed) &&
        UpdateChannelPolicy.IsStableRollback(installed, target, channel);

    private UpdateSnapshot CachedSnapshot(DownloadedUpdate update) =>
        new(_store.HasInstallationFailure() ? UpdateStatus.InstallationFailed :
            UpdateStatus.Downloaded, update.Tag, 0,
            ReleaseVersion.TryParse(update.Tag, out ReleaseVersion target) &&
            IsStableRollback(target, _settings.UpdateChannel), _settings.UpdateChannel, Cached: update);

    private async Task DownloadCoreAsync(AvailableRelease release, UpdateChannel channel)
    {
        if (channel != _settings.UpdateChannel) return;
        bool rollback = IsStableRollback(release.Version, channel);
        Publish(new UpdateSnapshot(UpdateStatus.Downloading, release.Tag, 0, rollback));
        byte[] proof = await _checker.FetchProofAsync(release, _lifetimeToken).ConfigureAwait(false);
        if (_disposed || channel != _settings.UpdateChannel) return;
        DownloadedUpdate downloaded = await _downloader.DownloadAsync(release, ReleaseTrust.Project,
            _installedVersion, channel, proof, new DownloadProgress(this, release.Tag), _lifetimeToken).ConfigureAwait(false);
        if (_disposed || channel != _settings.UpdateChannel) return;
        Publish(CachedSnapshot(downloaded));
        UpdateNotificationService.Downloaded(downloaded.Tag, _settings.Language);
        ArmReminder();
    }

    // Report inline so queued callbacks cannot overwrite a finished download.
    private sealed class DownloadProgress(UpdateCoordinator owner, string tag) : IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value)
        {
            var current = owner.Snapshot;
            if (current.Status == UpdateStatus.Downloading && current.Version == tag)
                owner.Publish(current with { Percent = (int)(value.DownloadedBytes * 100 / value.TotalBytes) });
        }
    }

    private async Task RemindAsync()
    {
        if (_disposed || _storeManaged) return;
        try
        {
            DownloadedUpdate? update = await _store.GetEligibleAsync(_installedVersion,
                _settings.UpdateChannel, _lifetimeToken).ConfigureAwait(false);
            if (update is null)
            {
                RetryReminder();
                return;
            }
            if (update.InstallationDeferred && update.NextReminderAtUtc <= DateTimeOffset.UtcNow)
            {
                UpdateNotificationService.Reminder(update.Tag, _settings.Language);
                _store.MarkReminderShown(DateTimeOffset.UtcNow);
            }
            ArmReminder();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RetryReminder();
        }
    }

    private void RetryReminder()
    {
        if (!_disposed && ++_reminderRetries <= 3)
            _reminderTimer?.Change(TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
    }

    private void ArmReminder()
    {
        if (_disposed || _storeManaged) return;
        _reminderRetries = 0;
        DownloadedUpdate? update = _store.Load();
        TimeSpan due = update?.NextReminderAtUtc is DateTimeOffset next
            ? next - DateTimeOffset.UtcNow
            : Timeout.InfiniteTimeSpan;
        if (update?.NextReminderAtUtc is not null)
        {
            if (due < TimeSpan.FromSeconds(1)) due = TimeSpan.FromSeconds(1);
            if (due > MaximumTimerDelay) due = MaximumTimerDelay;
        }
        _reminderTimer?.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Publish(UpdateSnapshot snapshot)
    {
        if (_disposed) return;
        _snapshot = snapshot;
        Changed?.Invoke(snapshot);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        _checkTimer?.Dispose();
        _reminderTimer?.Dispose();
        _shutdown.Dispose();
        // In-flight tasks hold the gate; do not dispose it during cancellation.
    }
}
