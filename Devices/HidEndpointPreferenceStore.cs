using System.Diagnostics;
using System.Text.Json;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Diagnostics;

namespace HyperXBatteryTray.Devices;

/// <summary>
/// Caches only a validated MI/Col selector per device family and receiver VID/PID.
/// Never stores raw HID paths, instance IDs or serial numbers. Revalidate on every
/// new connection; this is a performance hint, not permission to trust stale data.
/// </summary>
internal static class HidEndpointPreferenceStore
{
    internal const string FileName = "hid-endpoints.json";
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private static Dictionary<string, string>? _entries;

    internal static string? Get(string family, ushort vid, ushort pid)
    {
        lock (Sync)
        {
            EnsureLoaded();
            return _entries!.TryGetValue(Key(family, vid, pid), out string? value)
                ? value : null;
        }
    }

    internal static bool IsCollection(string? value) => value is { Length: 11 } &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^MI_[0-9A-F]{2}&COL[0-9A-F]{2}$");

    internal static void Remember(string family, ushort vid, ushort pid, string collection)
    {
        if (!IsCollection(collection)) return;
        lock (Sync)
        {
            EnsureLoaded();
            string key = Key(family, vid, pid);
            if (_entries!.TryGetValue(key, out string? current) && current == collection)
                return;
            _entries[key] = collection;
            try
            {
                Persist(ApplicationRuntime.UserDataDirectory, key, collection);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not persist HID preference: {ex.Message}");
            }
        }
    }

    private static void Persist(string directory, string key, string collection)
    {
        if (InstallationGate.MonitorOnly) return;
        using var gate = InstallationGate.SerializeWrites();
        using var pin = ProfileFile.PinDirectory(directory);
        string path = Path.Combine(directory, FileName);
        // Merge under the same cross-process gate used by settings and history.
        var latest = Read(path, out var revision);
        _entries = latest;
        if (latest.TryGetValue(key, out string? existing) && existing == collection) return;
        latest[key] = collection;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(latest);
        if (bytes.Length > ProfileFile.MaxBytes) return;
        ProfileFile.Publish(path, bytes, revision, () =>
        {
            if (!BetaDiagnostics.CheckTransitionRecord(directory))
                throw new IOException("Capture record requires recovery");
        });
    }

    internal static string Key(string family, ushort vid, ushort pid) =>
        $"{family}|{vid:X4}:{pid:X4}";

    private static Dictionary<string, string> Read(string path, out FileRevision? revision)
    {
        revision = null;
        if (InstallationGate.IsMissing(path)) return new(StringComparer.Ordinal);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(ProfileFile.Read(path, out revision), JsonOptions)
            ?? throw new InvalidDataException("Invalid HID preferences.");
    }

    private static void EnsureLoaded()
    {
        if (_entries != null) return;
        try
        {
            string directory = ApplicationRuntime.UserDataDirectory;
            using var pin = ProfileFile.PinDirectory(directory);
            _entries = Read(Path.Combine(directory, FileName), out _);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read HID preferences: {ex.Message}");
        }
        _entries ??= new Dictionary<string, string>(StringComparer.Ordinal);
    }
}
