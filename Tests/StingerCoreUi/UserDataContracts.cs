using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HyperXBatteryTray.Monitoring;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Updates;

// Explicit release gate. Never call Program.Main, the real profile constructor or startup registration.
internal sealed partial class UserDataContracts
{
    private const string Preferences = """
        {"SelectedDevice":"HyperX Cloud III","UpdateChannel":1,"BetaDiagnosticsConsentVersion":-5,
         "DeviceMonitoringModes":{"HyperX Cloud III":0},"LastKnownAutoPowerOffMinutes":{"HyperX Cloud III":20}}
        """;
    private const string Other = """{"SelectedDevice":"HyperX Cloud Alpha","UpdateChannel":0}""";
    private const string History = """
        {"Version":2,"Devices":{"HyperX Cloud III":[{"DropPercent":2,"ElapsedSeconds":8640},{"DropPercent":3,"ElapsedSeconds":12960}]}}
        """;
    private readonly string current, legacy;
    private string Settings => Path.Combine(current, "settings.json");
    private string Old => Path.Combine(legacy, "settings.json");
    private string Battery => Path.Combine(current, "battery-history.json");
    private string OldBattery => Path.Combine(legacy, "battery-history.json");
    private string Record => Path.Combine(current, "detailed-capture-session.json");
    private readonly SettingsManager manager;

    private UserDataContracts(DirectoryInfo root, string legacyName = "HyperXBatteryTray")
    {
        current = root.CreateSubdirectory("Hyper Battery Monitor").FullName;
        legacy = root.CreateSubdirectory(legacyName).FullName;
        manager = (SettingsManager)RuntimeHelpers.GetUninitializedObject(typeof(SettingsManager));
        void Bind(string field, string path) =>
            typeof(SettingsManager).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(manager, path);
        Bind("_settingsDirectory", current);
        Bind("_legacySettingsDirectory", legacy);
        Bind("_settingsFile", Settings);
        Bind("_legacySettingsFile", Old);
        Bind("_batteryHistoryFile", Battery);
        Bind("_legacyBatteryHistoryFile", OldBattery);
    }

    private static bool Unchanged(string path, string text) =>
        File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(text));

    private bool Refused(Action action)
    {
        string root = Directory.GetParent(current)!.FullName;
        var before = Snapshot(root);
        try { action(); return false; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return true;
        }
        finally
        {
            var after = Snapshot(root);
            foreach (var (name, hash) in before)
                if (!after.TryGetValue(name, out var actual) || actual != hash)
                    Console.WriteLine($"  {(actual == null ? "REMOVED" : "CHANGED")} {name}");
        }
    }

    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(root, path), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));

    // Keep opaque bytes alive across maintenance, without a mutex, file handle or cooperative lease.
    internal static void RunPeer()
    {
        string record = Console.ReadLine() ?? throw new EndOfStreamException();
        Console.WriteLine("ready");
        if (Console.ReadLine() == "exit") Console.WriteLine(record);
    }

    private bool WithPeer(string record, Action action, bool related = true, bool cooperating = false)
    {
        var info = new ProcessStartInfo(CreatePeerHost(related))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (cooperating) File.Copy(typeof(SettingsManager).Assembly.Location, Path.ChangeExtension(info.FileName, ".dll"));
        info.ArgumentList.Add(cooperating ? "--gate-cooperator" : "--user-data-peer");
        using var peer = Process.Start(info)!;
        using var input = peer.StandardInput;
        string? Reply() => peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        input.WriteLine(record);
        if (Reply() != "ready") throw new InvalidOperationException("Fixture did not start.");
        bool refused;
        using (Inventory(() => SyntheticOnly(peer.Id)))
        {
            if (related && GateFailure(() => Verify(current)) != "Exit HBM from the tray in all affected sessions")
                throw new InvalidOperationException("Fixture identity not verified.");
            refused = Refused(action);
        }
        input.WriteLine("exit");
        if (Reply() != record || !peer.WaitForExit(10000) || peer.ExitCode != 0)
            throw new InvalidOperationException("Fixture did not retain the record.");
        if (SyntheticOnly(peer.Id).Any()) throw new InvalidOperationException("Peer still visible after exit.");
        return refused;
    }

    internal static int Run()
    {
        using var isolated = Inventory(() => []);
        int failures = 0;
        void Test(string name, Func<UserDataContracts, bool> contract)
        {
            var root = Directory.CreateTempSubdirectory("HBM-NEW07-");
            try
            {
                var fixture = new UserDataContracts(root);
                bool ok = contract(fixture);
                if (!ok) failures++;
                Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
            }
            finally { root.Delete(recursive: true); }
        }

        Test("legacy preferences and ordered history survive a retry", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            File.WriteAllText(f.OldBattery, History);
            f.manager.MigrateLegacyUserData();
            f.manager.MigrateLegacyUserData();
            var s = f.manager.Load();
            var h = new BatteryRemainingTimeEstimator(f.manager.LoadBatteryHistory()).CreateHistorySnapshot();
            return Unchanged(f.Settings, Preferences) && Unchanged(f.Battery, History) &&
                s.UpdateChannelUserSelected && s.UpdateChannel == UpdateChannel.Beta &&
                s.BetaDiagnosticsConsentVersion == -5 &&
                s.GetMonitoringMode(s.SelectedDevice) == DeviceMonitoringMode.Polling &&
                s.GetLastKnownAutoPowerOff(s.SelectedDevice) == 20 &&
                h.Devices.Values.Single().Select(x => x.DropPercent).SequenceEqual([2, 3]);
        });
        Test("missing profile can persist defaults", f =>
        {
            var settings = f.manager.Load();
            f.manager.Save(settings);
            return File.Exists(f.Settings) && !File.Exists(f.Battery);
        });
        Test("different valid settings retain both copies and signal conflict", f =>
        {
            File.WriteAllText(f.Settings, Other);
            File.WriteAllText(f.Old, Preferences);
            return f.Refused(f.manager.MigrateLegacyUserData) && Unchanged(f.Settings, Other) && Unchanged(f.Old, Preferences);
        });
        Test("valid empty history cannot erase legacy samples", f =>
        {
            const string empty = """{"Version":2,"Devices":{}}""";
            File.WriteAllText(f.Battery, empty);
            File.WriteAllText(f.OldBattery, History);
            return f.Refused(f.manager.MigrateLegacyUserData) && Unchanged(f.OldBattery, History) && Unchanged(f.Battery, empty);
        });
        foreach (var (name, json) in new (string, string)[]
        {
            ("truncated", "{"), ("null", "null"), ("empty object", "{}"),
            ("unknown field", """{"Future":true}"""), ("invalid enum", """{"Theme":99}"""),
            ("duplicate consent", """{"BetaDiagnosticsConsentVersion":-5,"BetaDiagnosticsConsentVersion":5}"""),
            ("invalid APO", Preferences.Replace(":20}", ":5}")),
            ("invalid monitoring", Preferences.Replace(":0}", ":99}")),
            ("invalid colors", """{"BatteryColors":[null,null,null]}"""),
            ("oversized", Preferences.PadRight(8 * 1024 * 1024))
        })
        {
            Test("preserve " + name + " destination and legacy preferences", f =>
            {
                File.WriteAllText(f.Old, Preferences);
                File.WriteAllText(f.Settings, json);
                return f.Refused(f.manager.MigrateLegacyUserData) && Unchanged(f.Settings, json) && Unchanged(f.Old, Preferences);
            });
            Test("reject " + name + " source without installing it", f =>
            {
                File.WriteAllText(f.Old, json);
                return f.Refused(f.manager.MigrateLegacyUserData) && Unchanged(f.Old, json) && !File.Exists(f.Settings);
            });
        }
        foreach (var (name, json) in new (string, string)[]
        {
            ("unversioned", History.Replace("\"Version\":2,", "")),
            ("future", History.Replace(":2,", ":3,")), ("empty object", "{}"), ("truncated", "{"),
            ("missing devices", """{"Version":2}"""), ("null list", """{"Version":2,"Devices":{"HyperX Cloud III":null}}"""),
            ("bad drop", History.Replace("DropPercent\":2", "DropPercent\":1")),
            ("implausible rate", History.Replace("8640", "1"))
        })
        {
            Test("load and later save preserve " + name + " history", f =>
            {
                File.WriteAllText(f.Battery, json);
                var history = f.manager.LoadBatteryHistory();
                if (!Unchanged(f.Battery, json)) Console.WriteLine("  CHANGED on load battery-history.json");
                var snapshot = new BatteryRemainingTimeEstimator(history).CreateHistorySnapshot();
                return Unchanged(f.Battery, json) && f.Refused(() => f.manager.SaveBatteryHistory(snapshot)) &&
                    Unchanged(f.Battery, json);
            });
        }
        Test("fallback settings cannot overwrite after a sharing violation", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            AppSettings fallback;
            using (File.Open(f.Settings, FileMode.Open, FileAccess.Read, FileShare.None))
                fallback = f.manager.Load();
            return f.Refused(() => f.manager.Save(fallback)) && Unchanged(f.Settings, Preferences);
        });
        Test("stale settings cannot overwrite a later opt-out", f =>
        {
            File.WriteAllText(f.Settings, Other);
            var stale = f.manager.Load();
            File.WriteAllText(f.Settings, Preferences);
            return f.Refused(() => f.manager.Save(stale)) && Unchanged(f.Settings, Preferences);
        });
        Test("migration preserves interrupted copies", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            File.WriteAllText(f.Old + ".tmp", Other);
            File.WriteAllText(f.Settings + ".migration.tmp", Other);
            f.Refused(f.manager.MigrateLegacyUserData);
            return Unchanged(f.Old + ".tmp", Other) && Unchanged(f.Settings + ".migration.tmp", Other);
        });
        Test("first load preserves pending settings", f =>
        {
            File.WriteAllText(f.Settings + ".tmp", Preferences);
            f.manager.Load();
            return Unchanged(f.Settings + ".tmp", Preferences) && !File.Exists(f.Settings);
        });
        Test("failed copy preserves locked source and retry succeeds", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            using (File.Open(f.Old, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { f.manager.MigrateLegacyUserData(); return false; }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { }
            }
            if (!Unchanged(f.Old, Preferences) || File.Exists(f.Settings)) return false;
            f.manager.MigrateLegacyUserData();
            return Unchanged(f.Settings, Preferences);
        });
        Test("failed replacement preserves destination and source", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            File.WriteAllText(f.Settings, "{");
            using var locked = File.OpenRead(f.Settings);
            return f.Refused(f.manager.MigrateLegacyUserData) && Unchanged(f.Settings, "{") && Unchanged(f.Old, Preferences);
        });
        Test("overlapping profiles stop before migration", f =>
        {
            var nested = new UserDataContracts(Directory.GetParent(f.current)!, @"Hyper Battery Monitor\HyperXBatteryTray");
            File.WriteAllText(nested.Old, Preferences);
            return nested.Refused(nested.manager.MigrateLegacyUserData) && Unchanged(nested.Old, Preferences) &&
                !File.Exists(nested.Settings);
        });
        Test("reset refuses unknown content before deleting either profile", f =>
        {
            string unknown = Path.Combine(f.legacy, "notes.txt");
            File.WriteAllText(unknown, "private");
            File.WriteAllText(f.Settings, Preferences);
            return f.Refused(() => f.manager.DeleteUserData()) && Unchanged(unknown, "private") && Unchanged(f.Settings, Preferences);
        });
        Test("reset recognizes locked exact-version installer only", f =>
        {
            string version = typeof(SettingsManager).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
            string cache = Directory.CreateDirectory(Path.Combine(f.current, "Updates")).FullName;
            string installer = Path.Combine(cache, $"HyperBatteryMonitor-Setup-v{version}.exe");
            File.WriteAllText(installer, "inert");
            File.WriteAllText(f.Settings, Preferences);
            using var locked = File.OpenRead(installer);
            return f.manager.DeleteUserData() && Unchanged(installer, "inert") && !File.Exists(f.Settings);
        });
        Test("reset does not exempt a different locked version", f =>
        {
            string cache = Directory.CreateDirectory(Path.Combine(f.current, "Updates")).FullName;
            string installer = Path.Combine(cache, "HyperBatteryMonitor-Setup-v0.0.1.exe");
            File.WriteAllText(installer, "inert");
            using var locked = File.OpenRead(installer);
            return f.Refused(() => f.manager.DeleteUserData()) && Unchanged(installer, "inert");
        });
        foreach (bool reset in new[] { false, true })
        foreach (bool marker in new[] { false, true })
            Test($"{(reset ? "reset" : "migration")} refuses unverified closure, marker={marker}", f =>
            {
                long start = DateTimeOffset.UtcNow.AddMinutes(-1).UtcTicks;
                string session = JsonSerializer.Serialize(new { SchemaVersion = 1, ConsentVersion = 5,
                    DurationHours = 1, StartedUtcTicks = start, DeadlineUtcTicks = start + TimeSpan.TicksPerHour });
                File.WriteAllText(f.Record, session);
                if (marker) File.WriteAllText(f.Record + ".revoked", "");
                File.WriteAllText(f.Old, Preferences);
                File.WriteAllText(f.Battery, History);
                string log = Path.Combine(Directory.GetParent(f.current)!.FullName, "HBM Logs", "sentinel.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.WriteAllText(log, "private");
                bool refused = f.WithPeer(session, () =>
                {
                    if (reset) f.manager.DeleteUserData();
                    else f.manager.MigrateLegacyUserData();
                });
                return refused && Unchanged(f.Record, session) && Unchanged(f.Old, Preferences) &&
                    Unchanged(f.Battery, History) && Unchanged(log, "private") &&
                    File.Exists(f.Record + ".revoked") == marker;
            });
        return failures == 0 ? 0 : 1;
    }
}
