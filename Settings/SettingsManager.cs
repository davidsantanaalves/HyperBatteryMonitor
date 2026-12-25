using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HyperXBatteryTray.Devices;
using HyperXBatteryTray.Diagnostics;
using HyperXBatteryTray.Monitoring;
using HyperXBatteryTray.Updates;
using Microsoft.Win32.SafeHandles;
using static HyperXBatteryTray.InstallationGate;

namespace HyperXBatteryTray.Settings;

public sealed class SettingsManager
{
    private const string LegacySettingsDirectoryName = "HyperXBatteryTray";
    private const string SettingsFileName = "settings.json";
    private const string BatteryHistoryFileName = "battery-history.json";
    private readonly string _settingsDirectory;
    private readonly string _settingsFile;
    private readonly string _batteryHistoryFile;
    private readonly string _legacySettingsDirectory;
    private readonly string _legacySettingsFile;
    private readonly string _legacyBatteryHistoryFile;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public SettingsManager()
    {
        string localApplicationData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        _settingsDirectory = ApplicationRuntime.UserDataDirectory;

        _settingsFile = Path.Combine(
            _settingsDirectory,
            SettingsFileName);

        _batteryHistoryFile = Path.Combine(
            _settingsDirectory,
            BatteryHistoryFileName);

        _legacySettingsDirectory = Path.Combine(
            localApplicationData,
            LegacySettingsDirectoryName);

        _legacySettingsFile = Path.Combine(
            _legacySettingsDirectory,
            SettingsFileName);

        _legacyBatteryHistoryFile = Path.Combine(
            _legacySettingsDirectory,
            BatteryHistoryFileName);
    }

    private SafeFileHandle PinRoot()
    {
        string root = Path.GetDirectoryName(_settingsDirectory) ?? throw new Blocked("Missing profile root");
        if (_settingsDirectory != Path.Combine(root, ApplicationRuntime.UserDataDirectoryName) ||
            _settingsFile != Path.Combine(_settingsDirectory, SettingsFileName) ||
            _batteryHistoryFile != Path.Combine(_settingsDirectory, BatteryHistoryFileName) ||
            (!ApplicationRuntime.IsTestMode && (_legacySettingsDirectory != Path.Combine(root, LegacySettingsDirectoryName) ||
                _legacySettingsFile != Path.Combine(_legacySettingsDirectory, SettingsFileName) ||
                _legacyBatteryHistoryFile != Path.Combine(_legacySettingsDirectory, BatteryHistoryFileName))))
            throw new Blocked("Unexpected profile scope");
        return ProfileFile.PinDirectory(root);
    }

    private static SafeFileHandle? PinExisting(string directory) =>
        IsMissing(directory) ? null : ProfileFile.PinDirectory(directory);

    private static bool Pending(string path)
    {
        string folder = Path.GetDirectoryName(path)!;
        if (IsMissing(folder)) return false;
        using var pin = ProfileFile.PinDirectory(folder);
        return Directory.EnumerateFileSystemEntries(folder, Path.GetFileName(path) + ".*")
            .Any(p => p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                      p.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
    }

    private static void RequireSettled(string path, string legacy)
    {
        if (Pending(path)) throw new Blocked("Pending profile recovery");
        if (ApplicationRuntime.IsTestMode) return;
        using var old = PinExisting(Path.GetDirectoryName(legacy)!);
        if (old != null && (!IsMissing(legacy) || Pending(legacy)))
            throw new Blocked("Legacy profile requires reconciliation");
    }

    public AppSettings Load() => LoadSettings(startup: false);

    private AppSettings LoadSettings(bool startup)
    {
        try
        {
            using var root = PinRoot();
            using var profile = PinExisting(_settingsDirectory);
            if (profile != null && !IsMissing(_settingsFile))
            {
                var settings = ParseSettings(ProfileFile.Read(_settingsFile, out var revision));
                settings.Revision = revision;
                return settings;
            }
            if (MonitorOnly)
            {
                if (!ApplicationRuntime.IsTestMode && !Pending(_settingsFile))
                {
                    using var old = PinExisting(_legacySettingsDirectory);
                    if (old != null && !Pending(_legacySettingsFile) && !IsMissing(_legacySettingsFile))
                        return ParseSettings(ProfileFile.Read(_legacySettingsFile, out _));
                }
                throw new Blocked("No verified settings");
            }

            RequireSettled(_settingsFile, _legacySettingsFile);
            AppSettings defaults = AppSettings.CreateDefault();
            defaults.Language = DetectWindowsLanguage();
            defaults.IsNewSettingsProfile = true;
            defaults.ThemeConfigured = startup;
            defaults.Revision = SaveFile(_settingsFile, _legacySettingsFile, defaults, null);
            return defaults;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (MonitorOnly) throw new Blocked("Current settings need recovery");
            Debug.WriteLine($"Settings unavailable: {ex.Message}");
            return AppSettings.CreateDefault(); // Unbound fallback cannot be saved or authorize startup.
        }
    }

    internal AppSettings LoadForStartup()
    {
        var settings = LoadSettings(startup: true);
        if (!MonitorOnly)
        {
            if (settings.Revision == null) throw new Blocked("Current settings need recovery");
            RequireSettled(_settingsFile, _legacySettingsFile);
        }
        return settings;
    }

    internal void SaveConsent(AppSettings settings, bool enable)
    {
        using var root = PinRoot();
        using var profile = ProfileFile.PinDirectory(_settingsDirectory);
        var current = ParseSettings(ProfileFile.Read(_settingsFile, out var revision));
        if (revision != settings.Revision) throw new IOException("Preferences changed during consent.");
        current.Revision = revision;
        current.BetaDiagnosticsConsentVersion = enable ? BetaDiagnostics.ConsentVersion : -BetaDiagnostics.ConsentVersion;
        Save(current);
        settings.Revision = current.Revision;
        settings.BetaDiagnosticsConsentVersion = current.BetaDiagnosticsConsentVersion;
    }

    internal bool HasCurrentConsent(AppSettings settings)
    {
        if (settings.BetaDiagnosticsConsentVersion != BetaDiagnostics.ConsentVersion || settings.Revision == null)
            return false;
        try
        {
            using var root = PinRoot();
            using var profile = ProfileFile.PinDirectory(_settingsDirectory);
            RequireSettled(_settingsFile, _legacySettingsFile);
            var current = ParseSettings(ProfileFile.Read(_settingsFile, out var revision));
            return revision == settings.Revision && current.BetaDiagnosticsConsentVersion == BetaDiagnostics.ConsentVersion;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Save(AppSettings settings)
    {
        if (MonitorOnly) throw new IOException(Localization.Get("CaptureReadOnly", settings.Language));
        settings.Revision = SaveFile(_settingsFile, _legacySettingsFile, settings,
            settings.Revision ?? throw new IOException("Reload settings before saving."));
    }

    public BatteryHistoryData LoadBatteryHistory()
    {
        try
        {
            using var root = PinRoot();
            using var profile = PinExisting(_settingsDirectory);
            if (profile != null && !IsMissing(_batteryHistoryFile))
            {
                var history = ParseHistory(ProfileFile.Read(_batteryHistoryFile, out var revision));
                history.Revision = revision;
                return history;
            }
            if (MonitorOnly && !ApplicationRuntime.IsTestMode && !Pending(_batteryHistoryFile))
            {
                using var old = PinExisting(_legacySettingsDirectory);
                if (old != null && !Pending(_legacyBatteryHistoryFile) && !IsMissing(_legacyBatteryHistoryFile))
                    return ParseHistory(ProfileFile.Read(_legacyBatteryHistoryFile, out _));
            }
            RequireSettled(_batteryHistoryFile, _legacyBatteryHistoryFile);
            var empty = BatteryHistoryData.CreateCurrent();
            if (!MonitorOnly) empty.MissingPath = _batteryHistoryFile;
            return empty;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Battery history unavailable, preserving storage: {ex.Message}");
            return BatteryHistoryData.CreateCurrent();
        }
    }

    public void SaveBatteryHistory(BatteryHistoryData history)
    {
        if (MonitorOnly || (history.Revision == null && history.MissingPath != _batteryHistoryFile))
            throw new IOException("Battery history is read-only until a verified reload.");
        history.Revision = SaveFile(_batteryHistoryFile, _legacyBatteryHistoryFile, history, history.Revision);
        history.MissingPath = null;
    }

    private FileRevision SaveFile<T>(string path, string legacy, T value, FileRevision? expected)
    {
        using var transition = InstallationGate.SerializeWrites();
        using var root = PinRoot();
        RequireSettled(path, legacy);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        Validate(path, bytes);
        if (MonitorOnly || !BetaDiagnostics.CheckTransitionRecord(_settingsDirectory))
            throw new Blocked("Capture record requires recovery");
        if (expected == null) Directory.CreateDirectory(_settingsDirectory);
        using var profile = ProfileFile.PinDirectory(_settingsDirectory);
        if (expected != null)
        {
            var previous = ProfileFile.Read(path, out var revision);
            if (revision != expected) throw new IOException("Profile changed. Reload before saving.");
            if (previous.AsSpan().SequenceEqual(bytes)) return revision;
        }
        return ProfileFile.Publish(path, bytes, expected, () =>
        {
            if (MonitorOnly || !BetaDiagnostics.CheckTransitionRecord(_settingsDirectory))
                throw new Blocked("Capture record requires recovery");
        });
    }

    private static T Parse<T>(byte[] bytes, Action<JsonElement, T> validate) where T : class
    {
        if (bytes.Length > ProfileFile.MaxBytes) throw new InvalidDataException("Profile too large.");
        try
        {
            ReadOnlyMemory<byte> json = bytes;
            if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Any())
                throw new InvalidDataException("Empty or invalid document.");
            if (typeof(T) == typeof(BatteryHistoryData) &&
                (!root.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number ||
                 !version.TryGetInt32(out int schema) || schema != BatteryHistoryData.CurrentVersion))
                throw new InvalidDataException("Unsupported battery history version.");
            T value = root.Deserialize<T>(JsonOptions) ?? throw new InvalidDataException("Missing data.");
            validate(root, value);
            return value;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed or unsupported profile.", ex); }
    }

    private static AppSettings ParseSettings(byte[] bytes) => Parse<AppSettings>(bytes, (root, settings) =>
    {
        bool channel = root.TryGetProperty(nameof(settings.UpdateChannel), out _);
        if (!root.TryGetProperty(nameof(settings.UpdateChannelUserSelected), out _) && channel)
            settings.UpdateChannelUserSelected = true;

        if (root.TryGetProperty(nameof(settings.RuntimeAutoPowerOffMinutes), out _) ||
            settings.SelectedDevice == null || (settings.SelectedDevice.Length != 0 &&
                !HyperXDeviceManager.IsSupportedDeviceName(settings.SelectedDevice)) ||
            !Enum.IsDefined(settings.Theme) || !Enum.IsDefined(settings.Language) ||
            !Enum.IsDefined(settings.DisplayMode) || !Enum.IsDefined(settings.AdvancedDisplayMode) ||
            !Enum.IsDefined(settings.UpdateChannel) || (settings.UpdateChannelUserSelected && !channel) ||
            !Enum.IsDefined(settings.UpdateDownloadMode) || settings.GradientPercent is < 0 or > 50 ||
            settings.CriticalBatteryPercent is < 1 or > 100 ||
            settings.BetaDiagnosticsConsentVersion is < -BetaDiagnostics.ConsentVersion or > BetaDiagnostics.ConsentVersion ||
            settings.BatteryColors is not { Count: 3 } ||
            settings.BatteryColors.Any(c => c == null || string.IsNullOrWhiteSpace(c.Name) ||
                c.MinimumPercent is < 0 or > 100) ||
            settings.BatteryColors.Select(c => c.MinimumPercent).Distinct().Count() != 3 ||
            (root.TryGetProperty(nameof(settings.BatteryColors), out var colors) &&
                colors.EnumerateArray().Any(c => !c.TryGetProperty("Argb", out _) ||
                    !c.TryGetProperty("MinimumPercent", out _) || c.TryGetProperty("Color", out _))) ||
            settings.DeviceMonitoringModes == null || settings.LastKnownAutoPowerOffMinutes == null)
            throw new InvalidDataException("Unsupported settings.");

        int modes = settings.DeviceMonitoringModes.Count, power = settings.LastKnownAutoPowerOffMinutes.Count;
        Normalize(settings);
        if (settings.DeviceMonitoringModes.Count != modes || settings.LastKnownAutoPowerOffMinutes.Count != power)
            throw new InvalidDataException("Unsupported or ambiguous device preference.");
    });

    private static BatteryHistoryData ParseHistory(byte[] bytes) => Parse<BatteryHistoryData>(bytes, (root, history) =>
    {
        if (!root.TryGetProperty("Devices", out _) || history.Devices == null)
            throw new InvalidDataException("Missing devices.");
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, samples) in history.Devices)
        {
            string key = HyperXDeviceManager.NormalizeSupportedDeviceName(name);
            if (!seen.Add(key) || HyperXDeviceManager.GetNominalBatteryLifeHours(key) is not double hours ||
                samples == null || samples.Count > BatteryRemainingTimeEstimator.MaximumSamplesPerDevice ||
                samples.Any(s => s == null || !BatteryRemainingTimeEstimator.IsPlausibleSample(
                    s.DropPercent, s.ElapsedSeconds, hours)))
                throw new InvalidDataException("Unsupported device or discharge sample.");
        }
    });

    private static void Validate(string path, byte[] bytes)
    {
        if (Path.GetFileName(path) == SettingsFileName) ParseSettings(bytes);
        else ParseHistory(bytes);
    }

    public void MigrateLegacyUserData() => MigrateLegacyUserData(startup: false);

    internal void MigrateLegacyUserData(bool startup)
    {
        if (ApplicationRuntime.IsTestMode) return;
        // Program already holds the startup gate. No second inventory for an absent source.
        if (startup && IsMissing(_legacySettingsDirectory)) return;

        using var gate = InstallationGate.Enter(_settingsDirectory, startup);
        using var root = PinRoot();
        using var legacy = PinExisting(_legacySettingsDirectory);
        if (legacy == null) return;
        using var existing = PinExisting(_settingsDirectory);

        // Check both pairs before publishing either. A completed copy is safe to revisit after interruption.
        List<(string Source, string Target, FileRevision SourceId, FileRevision? TargetId)> plan = [];
        foreach (var (source, target) in new[] { (_legacySettingsFile, _settingsFile),
            (_legacyBatteryHistoryFile, _batteryHistoryFile) })
        {
            if (Pending(source) || Pending(target)) throw new Blocked("Pending profile recovery");
            if (IsMissing(source)) continue;
            var data = ProfileFile.Read(source, out var original);
            Validate(source, data);
            FileRevision? destination = null;
            if (!IsMissing(target))
            {
                var other = ProfileFile.Read(target, out destination);
                if (!data.AsSpan().SequenceEqual(other)) throw new Blocked("Conflicting profiles");
            }
            plan.Add((source, target, original, destination));
        }

        void VerifyStep() => InstallationGate.Verify(_settingsDirectory, startup);
        if (plan.Count != 0)
        {
            VerifyStep();
            Directory.CreateDirectory(_settingsDirectory);
            using var profile = ProfileFile.PinDirectory(_settingsDirectory);
            foreach (var (source, target, original, destination) in plan)
            {
                if (Pending(source) || Pending(target)) throw new Blocked("Pending profile recovery");
                using var input = ProfileFile.Open(source, delete: true);
                var bytes = ProfileFile.Read(input, source, out var now);
                if (now != original) throw new Blocked("Legacy data changed");
                var written = destination ?? ProfileFile.Publish(target, bytes, null, VerifyStep, migration: true);
                using var copy = ProfileFile.Open(target);
                VerifyStep();
                var installed = ProfileFile.Read(copy, target, out var verified);
                if (verified != written || !installed.AsSpan().SequenceEqual(bytes) || Pending(source) || Pending(target))
                    throw new Blocked("Migration incomplete");
                ProfileFile.DeleteVerified(input, source);
            }
        }

        VerifyStep();
        if (!Directory.EnumerateFileSystemEntries(_legacySettingsDirectory).Any())
        {
            legacy.Dispose();
            Directory.Delete(_legacySettingsDirectory);
        }
    }

    // Explicit clean only. Preflight both trees and retain the exact handles authorized for deletion.
    public bool DeleteUserData()
    {
        using var gate = InstallationGate.Enter(_settingsDirectory);
        using var root = PinRoot();
        string cache = Path.Combine(_settingsDirectory, "Updates");
        string? locked = null;
        DownloadedUpdate? update = null;
        string? verifiedName = null;
        List<(string Path, SafeFileHandle Handle)> files = [];
        List<(string Path, SafeFileHandle Handle)> directories = [];
        try
        {
            Inspect(_settingsDirectory);
            if (!ApplicationRuntime.IsTestMode) Inspect(_legacySettingsDirectory);
            // A plausible name alone cannot authorize deletion of an executable.
            foreach (var (path, file) in files.Where(item => item.Path.EndsWith(".exe", StringComparison.Ordinal)))
            {
                if (update == null || path != verifiedName || RandomAccess.GetLength(file) != update.SizeBytes)
                    throw new IOException("Unverified installer cache.");
                using var stream = new FileStream(new SafeFileHandle(file.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Installer cache mismatch.");
            }
            foreach (var (path, file) in files)
            {
                Verify(_settingsDirectory);
                ProfileFile.DeleteVerified(file, path);
                file.Dispose();
                if (!IsMissing(path)) throw new IOException("Profile removal incomplete.");
            }
            foreach (var (path, directory) in directories)
            {
                Verify(_settingsDirectory);
                if (locked != null && (path == cache || path == _settingsDirectory))
                {
                    string only = path == cache ? locked : cache;
                    if (!Directory.EnumerateFileSystemEntries(path).SequenceEqual([only]))
                        throw new IOException("Unexpected clean residue.");
                    continue;
                }
                directory.Dispose();
                Directory.Delete(path);
                if (!IsMissing(path)) throw new IOException("Profile removal incomplete.");
            }
            return locked != null;
        }
        finally
        {
            foreach (var (_, file) in files) file.Dispose();
            foreach (var (_, directory) in directories) directory.Dispose();
        }

        void Inspect(string directory)
        {
            using var pin = PinExisting(directory);
            if (pin == null) return;
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (path == cache)
                {
                    Inspect(cache);
                    continue;
                }
                string name = Path.GetFileName(path);
                bool installer = directory == cache && name.StartsWith("HyperBatteryMonitor-Setup-v",
                    StringComparison.Ordinal) && name.EndsWith(".exe", StringComparison.Ordinal) &&
                    ReleaseVersion.TryParse(name["HyperBatteryMonitor-Setup-v".Length..^4], out var version) &&
                    name == UpdateStateStore.GetInstallerFileName(version);
                bool metadata = directory == cache && name == "downloaded-update.json";
                if (installer && (locked != null || files.Any(f => f.Path.EndsWith(".exe", StringComparison.Ordinal))))
                    throw new IOException("Ambiguous installer cache.");
                bool failure = directory == cache && name == "install-result.txt";
                bool receipt = directory == _settingsDirectory && name is ReleaseTrust.StableFile or ReleaseTrust.BetaFile;
                bool hints = directory == _settingsDirectory && name == HidEndpointPreferenceStore.FileName;
                bool sessionLock = directory == _settingsDirectory && name == "detailed-capture-session.json.lock";
                if (!installer && !metadata && !failure && !hints && !sessionLock && !receipt &&
                    (directory == cache || name is not (SettingsFileName or BatteryHistoryFileName)))
                    throw new IOException("Unrecognized profile entry. Clean cancelled.");
                SafeFileHandle file;
                try { file = ProfileFile.Open(path, delete: true); }
                catch (IOException ex) when (installer && (ex.HResult & 0xffff) is 32 or 33 &&
                    name == $"HyperBatteryMonitor-Setup-v{AppReleaseInfo.SemanticVersion}.exe")
                {
                    using var check = ProfileFile.Open(path);
                    locked = path;
                    continue;
                }
                files.Add((path, file));
                if (installer) continue;
                var bytes = ProfileFile.Read(file, path, out _,
                    failure ? 32 : receipt ? 8192 : metadata ? UpdateStateStore.MetadataLimit : ProfileFile.MaxBytes);
                if (receipt) ReleaseTrust.ValidateReceipt(path, bytes);
                else if (failure)
                {
                    if (!bytes.AsSpan().SequenceEqual("failed"u8)) throw new IOException("Unknown update result.");
                }
                else if (hints)
                {
                    Parse<Dictionary<string, string>>(bytes, (_, entries) =>
                    {
                        if (entries.Any(pair => !HyperXDeviceManager.IsKnownEndpoint(pair.Key) ||
                            !HidEndpointPreferenceStore.IsCollection(pair.Value)))
                            throw new InvalidDataException("Unknown HID preference.");
                    });
                }
                else if (sessionLock)
                {
                    if (bytes.Length != 0) throw new IOException("Unexpected lock contents.");
                }
                else if (metadata)
                {
                    update = Parse<DownloadedUpdate>(bytes, (_, data) =>
                        verifiedName = new UpdateStateStore(_settingsDirectory).GetInstallerPath(data));
                }
                else Validate(path, bytes);
            }
            directories.Add((directory, ProfileFile.PinDirectory(directory)));
        }
    }

    private static AppLanguage DetectWindowsLanguage()
    {
        return Localization.DetectLanguage(CultureInfo.CurrentUICulture);
    }

    private static void Normalize(AppSettings settings)
    {
        if (settings.SelectedDevice == null)
            settings.SelectedDevice = string.Empty;

        if (!string.IsNullOrWhiteSpace(settings.SelectedDevice))
        {
            settings.SelectedDevice =
                HyperXDeviceManager.NormalizeSupportedDeviceName(
                    settings.SelectedDevice);
        }

        if (!string.IsNullOrWhiteSpace(settings.SelectedDevice) &&
            !HyperXDeviceManager.IsSupportedDeviceName(settings.SelectedDevice))
        {
            settings.SelectedDevice = string.Empty;
        }

        settings.DeviceMonitoringModes ??= new Dictionary<string, DeviceMonitoringMode>();
        // Drop unknown models/enum values but retain valid per-model preferences.
        settings.DeviceMonitoringModes = settings.DeviceMonitoringModes
            .Where(entry => HyperXDeviceManager.SupportsListenOnlyMonitoring(entry.Key) &&
                Enum.IsDefined(entry.Value))
            .GroupBy(entry => HyperXDeviceManager.GetSelectionModelName(entry.Key),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Value,
                StringComparer.OrdinalIgnoreCase);

        // Only verified, supported device settings can be used as last-known UI state.
        settings.LastKnownAutoPowerOffMinutes ??= new Dictionary<string, int>();
        settings.LastKnownAutoPowerOffMinutes = settings.LastKnownAutoPowerOffMinutes
            .Where(entry => HyperXDeviceManager.SupportsAutoPowerOff(entry.Key) &&
                entry.Value is 0 or 10 or 20 or 30)
            .GroupBy(entry => HyperXDeviceManager.GetSelectionModelName(entry.Key),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Value,
                StringComparer.OrdinalIgnoreCase);

        settings.GradientPercent =
            Math.Clamp(
                settings.GradientPercent,
                0,
                50);

        settings.CriticalBatteryPercent =
            Math.Clamp(
                settings.CriticalBatteryPercent,
                1,
                100);

        if (settings.BatteryColors == null ||
            settings.BatteryColors.Count != 3)
        {
            settings.BatteryColors =
                AppSettings.CreateDefault().BatteryColors;
        }

        foreach (BatteryColorSettings color
                 in settings.BatteryColors)
        {
            color.MinimumPercent =
                Math.Clamp(
                    color.MinimumPercent,
                    0,
                    100);
        }

        settings.BatteryColors =
            settings.BatteryColors
                .OrderByDescending(
                    color => color.MinimumPercent)
                .ToList();

        if (!Enum.IsDefined(settings.Language))
            settings.Language = AppLanguage.English;

        if (!Enum.IsDefined(settings.Theme))
            settings.Theme = AppTheme.System;

        if (!Enum.IsDefined(settings.DisplayMode))
            settings.DisplayMode = BatteryDisplayMode.StaticIcon;

        if (!Enum.IsDefined(settings.AdvancedDisplayMode))
            settings.AdvancedDisplayMode = AdvancedDisplayMode.BatteryGradient;

        if (!Enum.IsDefined(settings.UpdateChannel))
            settings.UpdateChannelUserSelected = false;

        if (!settings.UpdateChannelUserSelected)
            settings.UpdateChannel = AppReleaseInfo.DefaultUpdateChannel;

        if (!Enum.IsDefined(settings.UpdateDownloadMode))
            settings.UpdateDownloadMode = UpdateDownloadMode.NotifyBeforeDownload;
    }
}
