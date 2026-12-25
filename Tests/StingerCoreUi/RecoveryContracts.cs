using System.Diagnostics;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using HyperXBatteryTray.Monitoring;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Updates;

internal sealed partial class UserDataContracts
{
    private static readonly Type Diagnostics = Gate.Assembly.GetType("HyperXBatteryTray.Diagnostics.BetaDiagnostics")!;
    private static void BindStorage(string? root) =>
        Diagnostics.GetProperty("StorageRootOverride", Private)!.SetValue(null, root);
    private static object? Call(string method, params object?[] args)
    {
        try { return Diagnostics.GetMethod(method, Private)!.Invoke(null, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    private static bool Rejected(Action action)
    {
        try { action(); return false; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
    }

    private static bool Consent(UserDataContracts f, AppSettings s) =>
        (bool)typeof(SettingsManager).GetMethod("HasCurrentConsent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.manager, [s])!;

    internal static int ConfirmInFreshProcess(string id, long deadline)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return 2;
        string dir = Path.Combine(Path.GetTempPath(), id);
        if (File.ReadAllText(Path.Combine(dir, "fixture")) != id) return 2;
        BindStorage(dir);
        bool Active() => (bool)Diagnostics.GetProperty("IsDetailedCaptureActive", Private)!.GetValue(null)!;
        bool Resume(object offer, bool yes) => ((Task<bool>)Call("TryResumeDetailedCapture", offer, yes)!).Result;
        if (Active() || Call("GetResumeCandidate") is not object offer || Active() || Resume(offer, false) ||
            Active() || !Resume(offer, true) || !Active() ||
            (long)Diagnostics.GetField("_detailedUntilUtcTicks", Private)!.GetValue(null)! != deadline ||
            !(bool)Call("StopDetailedCapture")! || Active()) return 1;
        Call("Stop");
        return 0;
    }

    internal static int RunRecovery()
    {
        using var empty = Inventory(() => []);
        int failures = 0;
        void Test(string name, Func<UserDataContracts, bool> test)
        {
            var root = Directory.CreateTempSubdirectory("HBM-data-");
            bool ok;
            try { ok = test(new(root)); }
            catch (Exception ex) { Console.WriteLine(ex); ok = false; }
            finally { BindStorage(null); root.Delete(true); }
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }

        Test("HID preference writes merge peer entries and preserve malformed files", f =>
        {
            var store = Gate.Assembly.GetType("HyperXBatteryTray.Devices.HidEndpointPreferenceStore")!;
            var persist = store.GetMethod("Persist", Private)!;
            string path = Path.Combine(f.current, "hid-endpoints.json");
            void Save() => persist.Invoke(null, [f.current, "Cloud|03F0:05B7", "MI_00&COL01"]);
            File.WriteAllText(path, """{"Other|03F0:0FCC":"MI_01&COL02"}""");
            Save();
            var merged = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path))!;
            if (merged.Count != 2 || merged["Other|03F0:0FCC"] != "MI_01&COL02" ||
                merged["Cloud|03F0:05B7"] != "MI_00&COL01") return false;
            File.WriteAllText(path, "{");
            try { Save(); return false; }
            catch (TargetInvocationException ex) when (ex.InnerException is JsonException)
            {
                return Unchanged(path, "{") && Directory.GetFiles(f.current).Length == 1;
            }
        });
        Test("first startup binds theme and preferences in the initial revision", f =>
        {
            var first = (AppSettings)typeof(SettingsManager).GetMethod("LoadForStartup",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.manager, null)!;
            var second = f.manager.Load();
            if (!first.ThemeConfigured || !second.ThemeConfigured) return false;
            first.NotifyOnLowBattery = false;
            f.manager.Save(first);
            return Rejected(() => f.manager.Save(second)) && !f.manager.Load().NotifyOnLowBattery;
        });
        Test("bound settings survive consecutive atomic saves and reject an older snapshot", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            var first = f.manager.Load();
            var stale = f.manager.Load();
            first.NotifyOnLowBattery = false;
            f.manager.Save(first);
            first.ThemeConfigured = true;
            f.manager.Save(first);
            var actual = f.manager.Load();
            return !actual.NotifyOnLowBattery && actual.ThemeConfigured && actual.UpdateChannelUserSelected &&
                actual.UpdateChannel == UpdateChannel.Beta && actual.BetaDiagnosticsConsentVersion == -5 &&
                actual.GetLastKnownAutoPowerOff(actual.SelectedDevice) == 20 &&
                Rejected(() => f.manager.Save(stale)) && Directory.GetFiles(f.current).Length == 1;
        });
        Test("same bytes at a different file identity do not authorize save", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            var s = f.manager.Load();
            File.Move(f.Settings, f.Settings + ".previous");
            File.WriteAllText(f.Settings, Preferences);
            return Rejected(() => f.manager.Save(s)) && Unchanged(f.Settings, Preferences);
        });
        Test("denied settings never grant consent or a writable fallback", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            var file = new FileInfo(f.Settings);
            var original = file.GetAccessControl().GetSecurityDescriptorBinaryForm();
            var deny = file.GetAccessControl();
            deny.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData,
                AccessControlType.Deny));
            AppSettings settings;
            try
            {
                file.SetAccessControl(deny);
                if (!Rejected(() => File.ReadAllBytes(f.Settings))) return false;
                settings = f.manager.Load();
            }
            finally
            {
                deny.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                file.SetAccessControl(deny);
            }
            return !Consent(f, settings) && Rejected(() => f.manager.Save(settings)) && Unchanged(f.Settings, Preferences);
        });
        Test("failed atomic replacement retains previous bytes and flushed recovery stage", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            var s = f.manager.Load();
            s.ThemeConfigured = true;
            using var reader = File.OpenRead(f.Settings);
            if (!Rejected(() => f.manager.Save(s))) return false;
            string pending = Directory.GetFiles(f.current, "settings.json.*.tmp").Single();
            return Unchanged(f.Settings, Preferences) &&
                JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(pending))!.ThemeConfigured &&
                Rejected(() => f.manager.Save(s)) && File.Exists(pending);
        });
        foreach (string suffix in new[] { ".tmp", ".migration.tmp", ".123.bak" })
            Test("recovery copy blocks new history " + suffix, f =>
            {
                File.WriteAllText(f.Battery + suffix, History);
                var h = f.manager.LoadBatteryHistory();
                return Rejected(() => f.manager.SaveBatteryHistory(h)) && !File.Exists(f.Battery) &&
                    Unchanged(f.Battery + suffix, History);
            });
        Test("first history write and ordered snapshots reject stale history", f =>
        {
            var h = f.manager.LoadBatteryHistory();
            h.Devices = JsonSerializer.Deserialize<BatteryHistoryData>(History)!.Devices;
            var estimator = new BatteryRemainingTimeEstimator(h);
            var stale = estimator.CreateHistorySnapshot();
            f.manager.SaveBatteryHistory(h);
            h.Devices.Values.Single().Reverse();
            f.manager.SaveBatteryHistory(h);
            return Rejected(() => f.manager.SaveBatteryHistory(stale)) &&
                f.manager.LoadBatteryHistory().Devices.Values.Single().Select(s => s.DropPercent).SequenceEqual([3, 2]);
        });
        Test("locked history cannot be replaced after the lock clears", f =>
        {
            File.WriteAllText(f.Battery, History);
            BatteryHistoryData h;
            using (File.Open(f.Battery, FileMode.Open, FileAccess.Read, FileShare.None))
                h = f.manager.LoadBatteryHistory();
            return Rejected(() => f.manager.SaveBatteryHistory(h)) && Unchanged(f.Battery, History);
        });
        foreach (var (kind, data) in new[] { ("oversized", History.PadRight(1048577)),
            ("nested unknown", History.Replace("\"DropPercent\":2", "\"Extra\":0,\"DropPercent\":2")),
            ("duplicate key", History.Replace("\"Version\":2", "\"Version\":3,\"Version\":2")),
            ("alias collision", History.Replace("\"Devices\":{", "\"Devices\":{\"HyperX Cloud III Wireless\":[],")),
            ("invalid rate", History.Replace("8640", "1e999")) })
            Test(kind + " history refuses migration before settings publication", f =>
            {
                File.WriteAllText(f.OldBattery, data);
                File.WriteAllText(f.Old, Preferences);
                return Rejected(f.manager.MigrateLegacyUserData) && Unchanged(f.OldBattery, data) &&
                    Unchanged(f.Old, Preferences) && !File.Exists(f.Settings);
            });
        Test("mixed known and future settings stay intact without admission", f =>
        {
            string json = "{\"Future\":1," + Preferences[1..];
            File.WriteAllText(f.Settings, json);
            return Rejected(() => f.manager.Save(f.manager.Load())) && Unchanged(f.Settings, json);
        });
        Test("equivalent migration retry preserves exact BOM and unrelated legacy files", f =>
        {
            string data = "\uFEFF" + Preferences;
            File.WriteAllText(f.Old, data);
            File.WriteAllText(f.Settings, data);
            File.WriteAllText(f.Old + ".notes", "keep");
            f.manager.MigrateLegacyUserData();
            return Unchanged(f.Settings, data) && Unchanged(f.Old + ".notes", "keep") && !File.Exists(f.Old);
        });
        Test("destination appears between staging and publication", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            using var late = Inventory(() =>
            {
                if (Directory.GetFiles(f.current, "*.tmp").Any()) File.WriteAllText(f.Settings, Other);
                return [];
            });
            return Rejected(f.manager.MigrateLegacyUserData) && Unchanged(f.Old, Preferences) &&
                Unchanged(f.Settings, Other) && Unchanged(Directory.GetFiles(f.current, "*.tmp").Single(), Preferences);
        });
        Test("explicit clean removes only validated current and legacy files", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            File.WriteAllText(f.Settings, Other);
            File.WriteAllText(f.Battery, History);
            string log = Path.Combine(Directory.GetParent(f.current)!.FullName, "sentinel.jsonl");
            File.WriteAllText(log, "keep");
            return !f.manager.DeleteUserData() && !Directory.Exists(f.current) && !Directory.Exists(f.legacy) &&
                Unchanged(log, "keep");
        });
        Test("clean recognizes only verified HID hints and failure marker", f =>
        {
            string marker = Path.Combine(Directory.CreateDirectory(Path.Combine(f.current, "Updates")).FullName,
                "install-result.txt");
            string hints = Path.Combine(f.current, "hid-endpoints.json");
            File.WriteAllText(marker, "failed");
            File.WriteAllText(hints, """{"Other|03F0:05B7":"MI_03&COL01"}""");
            if (!Rejected(() => f.manager.DeleteUserData()) || !Unchanged(marker, "failed")) return false;
            const string valid = """{"HyperX Cloud III|03F0:05B7":"MI_03&COL01"}""";
            File.WriteAllText(hints, valid);
            File.WriteAllText(marker, "unknown");
            if (!Rejected(() => f.manager.DeleteUserData()) || !Unchanged(hints, valid)) return false;
            File.WriteAllText(marker, "failed");
            return !f.manager.DeleteUserData() && !Directory.Exists(f.current);
        });
        Test("clean rejects an unowned installer even with an exact filename", f =>
        {
            string cache = Directory.CreateDirectory(Path.Combine(f.current, "Updates")).FullName;
            string file = Path.Combine(cache, "HyperBatteryMonitor-Setup-v2.5.0.exe");
            File.WriteAllText(file, "sentinel");
            File.WriteAllText(f.Settings, Preferences);
            return Rejected(() => f.manager.DeleteUserData()) && Unchanged(file, "sentinel") &&
                Unchanged(f.Settings, Preferences);
        });
        Test("clean validates cached metadata and companion hash before removal", f =>
        {
            string cache = Directory.CreateDirectory(Path.Combine(f.current, "Updates")).FullName;
            string file = Path.Combine(cache, "HyperBatteryMonitor-Setup-v2.5.0.exe");
            File.WriteAllText(file, "inert");
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            File.WriteAllText(Path.Combine(cache, "downloaded-update.json"), JsonSerializer.Serialize(new
            {
                Tag = "v2.5.0", Sha256 = digest, SizeBytes = 5, DownloadedAtUtc = DateTimeOffset.UtcNow,
                InstallationDeferred = false, NextReminderAtUtc = (DateTimeOffset?)null
            }));
            File.WriteAllText(file, "other");
            if (!Rejected(() => f.manager.DeleteUserData()) || !Unchanged(file, "other")) return false;
            File.WriteAllText(file, "inert");
            return !f.manager.DeleteUserData() && !Directory.Exists(f.current);
        });
        Test("clean refuses malformed known names before removing valid data", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            File.WriteAllText(f.OldBattery, "private");
            return Rejected(() => f.manager.DeleteUserData()) && Unchanged(f.Settings, Preferences) &&
                Unchanged(f.OldBattery, "private");
        });
        Test("clean fails truthfully on late inventory loss", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            File.WriteAllText(f.Old, Other);
            using var late = Inventory(() => File.Exists(f.Settings) ? [] : throw new IOException());
            return Rejected(() => f.manager.DeleteUserData()) && !File.Exists(f.Settings) && Unchanged(f.Old, Other);
        });
        Test("relative profile and path aliases cannot authorize mutation", f =>
        {
            File.WriteAllText(f.Old, Preferences);
            foreach (string path in new[] { "relative", Path.Combine(f.current, "..", "Hyper Battery Monitor") })
            {
                typeof(SettingsManager).GetField("_settingsDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(f.manager, path);
                if (!Rejected(f.manager.MigrateLegacyUserData) || !Rejected(() => f.manager.DeleteUserData())) return false;
            }
            return Unchanged(f.Old, Preferences);
        });
        Test("consent save preserves disk preferences and cannot recreate a stale profile", f =>
        {
            File.WriteAllText(f.Settings, Preferences);
            var settings = f.manager.Load();
            settings.SelectedDevice = "HyperX Cloud Alpha";
            var save = typeof(SettingsManager).GetMethod("SaveConsent", BindingFlags.Instance | BindingFlags.NonPublic)!;
            save.Invoke(f.manager, [settings, true]);
            if (!Consent(f, settings) || f.manager.Load().SelectedDevice != "HyperX Cloud III") return false;
            File.Delete(f.Settings);
            try { save.Invoke(f.manager, [settings, false]); return false; }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException) { return !File.Exists(f.Settings); }
        });
        Test("monitor-only permits essential events without detailed admission", f =>
        {
            BindStorage(f.current);
            File.WriteAllText(f.Settings, Preferences.Replace("-5", "5"));
            File.WriteAllText(f.Record, "{");
            using var gate = (IDisposable)InvokeGate("Enter", f.current, false, true)!;
            if (!Consent(f, f.manager.Load())) return false;
            Call("Start");
            try
            {
                Call("Write", "Synthetic.CheckFailed", null);
                Call("Write", "HID.RawReport", new { Hex = "PRIVATE" });
                if (((Task<bool>)Call("StartDetailedCapture", 1, true)!).Result) return false;
            }
            finally { Call("Stop"); }
            string log = File.ReadAllText(Directory.GetFiles(Path.Combine(f.current, "HBM Logs"), "*.jsonl").Single());
            return log.Contains("Synthetic.CheckFailed") && !log.Contains("PRIVATE") && Unchanged(f.Record, "{");
        });
        Test("monitor-only reads current history and rechecks essential opt-in", f =>
        {
            File.WriteAllText(f.Settings, Preferences.Replace("-5", "5"));
            File.WriteAllText(f.Battery, History);
            File.WriteAllText(f.Record, "{");
            using var gate = (IDisposable)InvokeGate("Enter", f.current, false, true)!;
            var s = f.manager.Load();
            if (!Consent(f, s) || f.manager.LoadBatteryHistory().Devices.Count != 1) return false;
            File.WriteAllText(f.Settings, Preferences);
            return !Consent(f, s) && !Consent(f, f.manager.Load()) && Rejected(() => f.manager.Save(s));
        });
        Test("monitor-only recovers a sole validated legacy profile in memory", f =>
        {
            File.WriteAllText(f.Record, "{");
            File.WriteAllText(f.Old, Preferences);
            File.WriteAllText(f.OldBattery, History);
            using var gate = (IDisposable)InvokeGate("Enter", f.current, false, true)!;
            var s = f.manager.Load();
            return s.SelectedDevice == "HyperX Cloud III" && f.manager.LoadBatteryHistory().Devices.Count == 1 &&
                !Consent(f, s) && !File.Exists(f.Settings) && !File.Exists(f.Battery) && Unchanged(f.Old, Preferences);
        });
        Test("unverified profile cannot enter offline reconciliation", f =>
        {
            using var gate = (IDisposable)InvokeGate("Enter", f.current, false, true)!;
            BindStorage(f.current);
            return Rejected(() => Call("ReconcileIsolatedLegacy"));
        });

        foreach (string kind in new[] { "eligible", "revoked", "expired", "locked", "ambiguous", "marker",
            "duplicate", "identity", "inconsistent", "peer", "late denial", "truncated", "oversized", "future",
            "concurrent read", "concurrent read revoked" })
            Test("isolated legacy " + kind, f =>
            {
                long start = DateTimeOffset.UtcNow.AddMinutes(kind == "expired" ? -61 : -1).UtcTicks;
                long end = start + TimeSpan.TicksPerHour;
                string json = JsonSerializer.Serialize(new { SchemaVersion = 1, ConsentVersion = 5, DurationHours = 1,
                    StartedUtcTicks = start, DeadlineUtcTicks = end });
                json = kind switch
                {
                    "duplicate" => "{\"ConsentVersion\":-5," + json[1..],
                    "identity" => "{\"SessionId\":0," + json[1..],
                    "inconsistent" => json.Replace(end.ToString(), (end + 1).ToString()),
                    "truncated" => "{",
                    "oversized" => json.PadRight(4097),
                    "future" => json.Replace("Version\":1", "Version\":3"),
                    _ => json
                };
                string id = Guid.NewGuid().ToString("N");
                string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), id)).FullName;
                string path = Path.Combine(dir, "detailed-capture-session.json");
                string marker = path + ".revoked";
                void Reconcile() => Call("ReconcileIsolatedLegacy");
                try
                {
                    File.WriteAllText(Path.Combine(dir, "fixture"), id);
                    File.WriteAllText(path, json);
                    if (kind == "ambiguous") File.WriteAllText(path + ".tmp", "keep");
                    if (kind is "revoked" or "concurrent read revoked") File.WriteAllText(marker, "");
                    if (kind == "marker") File.WriteAllText(marker, "keep");
                    BindStorage(dir);
                    if (kind.StartsWith("concurrent read", StringComparison.Ordinal))
                    {
                        int attempts = 0;
                        using var reader = Inventory(() =>
                        {
                            try { _ = File.ReadAllText(path); throw new InvalidOperationException("Legacy read admitted"); }
                            catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { attempts++; }
                            return [];
                        });
                        Reconcile();
                        return attempts >= 2 && Unchanged(Directory.GetFiles(dir, "*.bak").Single(), json) &&
                            (File.Exists(marker) ? !File.Exists(path) :
                                JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.GetProperty("SchemaVersion").GetInt32() == 2);
                    }
                    if (kind == "peer") return f.WithPeer(json, Reconcile) && Unchanged(path, json);
                    if (kind == "late denial")
                    {
                        using var changed = Inventory(() => Directory.GetFiles(dir, "*.tmp").Any()
                            ? throw new UnauthorizedAccessException() : []);
                        return Rejected(Reconcile) && Directory.GetFiles(dir, "*.tmp").Length == 1 &&
                            Unchanged(path, json) && Call("GetResumeCandidate") == null;
                    }
                    if (kind == "locked")
                    {
                        using (File.OpenRead(path))
                            if (!Rejected(Reconcile)) return false;
                        return Unchanged(path, json) && Call("GetResumeCandidate") == null;
                    }
                    if (kind is not ("eligible" or "expired" or "revoked"))
                        return Rejected(Reconcile) && Unchanged(path, json) &&
                            (kind != "marker" || Unchanged(marker, "keep")) &&
                            (kind != "ambiguous" || Unchanged(path + ".tmp", "keep"));
                    Reconcile();
                    if (!Unchanged(Directory.GetFiles(dir, "*.bak").Single(), json)) return false;
                    if (kind != "eligible")
                        return !File.Exists(path) && (kind != "revoked" || File.Exists(marker)) &&
                            Call("GetResumeCandidate") == null;

                    var data = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path))!;
                    if (data["SchemaVersion"] != 2 || data["SessionId"] <= 0 || data["StartedUtcTicks"] != start ||
                        data["DeadlineUtcTicks"] != end || data["DurationHours"] != 1 || data["ConsentVersion"] != 5 ||
                        (bool)Diagnostics.GetProperty("IsEnabled", Private)!.GetValue(null)!) return false;
                    var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                    if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                        info.ArgumentList.Add(typeof(UserDataContracts).Assembly.Location);
                    info.ArgumentList.Add("--confirm-recovery");
                    info.ArgumentList.Add(id);
                    info.ArgumentList.Add(end.ToString());
                    using var child = Process.Start(info)!;
                    return child.WaitForExit(15000) && child.ExitCode == 0 && !File.Exists(path);
                }
                finally { BindStorage(null); Directory.Delete(dir, true); }
            });
        return failures == 0 ? 0 : 1;
    }
}
