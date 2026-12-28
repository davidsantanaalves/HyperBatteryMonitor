using System.Diagnostics;
using System.Reflection;
using System.Text;
using HyperXBatteryTray.Settings;

internal sealed partial class UserDataContracts
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type Gate = typeof(SettingsManager).Assembly.GetType("HyperXBatteryTray.InstallationGate", true)!;
    private static readonly FieldInfo Find = Gate.GetField("Find", Private)!;

    // Limit the inventory to our children. The production code opens the real process, token and image.
    private sealed class Restore(object previous) : IDisposable
    {
        public void Dispose() => Find.SetValue(null, previous);
    }

    private static IDisposable Inventory(Func<IEnumerable<(int, string)>> find)
    {
        var restore = new Restore(Find.GetValue(null)!);
        Find.SetValue(null, find);
        return restore;
    }

    private static IEnumerable<(int, string)> SyntheticOnly(int pid) =>
        ((IEnumerable<(int, string)>)InvokeGate("Snapshot")!).Where(item => item.Item1 == pid).ToArray();

    private static string CreatePeerHost(bool related)
    {
        var dir = Directory.CreateTempSubdirectory("HBM-gate-host-");
        string source = typeof(UserDataContracts).Assembly.Location;
        string exe = Path.Combine(dir.FullName, "HyperBatteryMonitor.exe");
        foreach (string suffix in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            string path = Path.ChangeExtension(source, suffix);
            File.Copy(path, Path.Combine(dir.FullName, Path.GetFileName(path)));
        }
        string dependency = typeof(SettingsManager).Assembly.Location;
        File.Copy(dependency, Path.Combine(dir.FullName, Path.GetFileName(dependency)));
        byte[] host = File.ReadAllBytes(Path.ChangeExtension(source, ".exe"));
        // Only the UTF-16 version resource changes. The UTF-8 entry assembly is still the console runner.
        if (related)
        {
            byte[] from = Encoding.Unicode.GetBytes("StingerCoreUi.Tests");
            byte[] to = Encoding.Unicode.GetBytes("HyperBatteryMonitor");
            if (from.Length != to.Length) throw new InvalidOperationException();
            while (host.AsSpan().IndexOf(from) is int offset && offset >= 0)
                to.CopyTo(host, offset);
        }
        File.WriteAllBytes(exe, host);
        return exe;
    }

    private static object? InvokeGate(string method, params object[] args) =>
        Gate.GetMethod(method, Private)!.Invoke(null, args);

    private static void Verify(string profile, bool startup = false)
    {
        try { InvokeGate("Verify", profile, startup); }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException cause) { throw cause; }
    }

    private static string? GateFailure(Action action)
    {
        try { action(); return null; }
        catch (Exception ex) when (ex.GetBaseException().GetType().DeclaringType == Gate)
        {
            return ex.GetBaseException().Message;
        }
    }

    internal static void CooperativePeer()
    {
        using var signal = (Mutex)InvokeGate("RegisterStartup")!;
        RunPeer();
    }

    internal static int CheckPair()
    {
        var f = new UserDataContracts(Directory.CreateTempSubdirectory("HBM-pair-"));
        File.WriteAllText(f.Old, Preferences);
        File.WriteAllText(f.OldBattery, History);
        return f.WithPeer("cooperative", () =>
        {
            Verify(f.current, startup: true);
            if (GateFailure(f.manager.MigrateLegacyUserData) == null) throw new InvalidOperationException();
            var migrate = typeof(SettingsManager).GetMethod("MigrateLegacyUserData", BindingFlags.Instance | BindingFlags.NonPublic)!;
            migrate.Invoke(f.manager, [true]);
            if (!Unchanged(f.Settings, Preferences) || !Unchanged(f.Battery, History) || Directory.Exists(f.legacy))
                throw new InvalidOperationException();
        }, cooperating: true) ? 1 : 0;
    }

    internal static int RunGate()
    {
        using var empty = Inventory(() => []);
        var root = Directory.CreateTempSubdirectory("HBM-gate-");
        var f = new UserDataContracts(root);
        int failures = 0;
        void Test(string name, Func<bool> check)
        {
            bool ok;
            try { ok = check(); }
            catch (Exception ex) { Console.WriteLine(ex); ok = false; }
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }

        Test("second launch exits and activates the running instance", () =>
        {
            var single = Gate.Assembly.GetType("HyperXBatteryTray.SingleInstance", true)!;
            var tryStart = single.GetMethod("TryStart", Private)!;
            (bool Run, IDisposable? Instance) Start(string name)
            {
                object?[] args = [name, null];
                return ((bool)tryStart.Invoke(null, args)!, (IDisposable?)args[1]);
            }
            string name = (string)Gate.Assembly.GetType("HyperXBatteryTray.ApplicationRuntime", true)!
                .GetProperty("ActivationName", Private)!.GetValue(null)!;
            var first = Start(name);
            if (!first.Run || first.Instance == null) throw new InvalidOperationException("Exit HBM before this test.");
            using var shown = new AutoResetEvent(false);
            using (first.Instance)
            {
                // Real entry point: a launch before the first instance is ready must not be lost.
                int exit = -1;
                var launch = new Thread(() => exit = (int)Gate.Assembly.EntryPoint!.Invoke(null, [Array.Empty<string>()])!)
                    { IsBackground = true };
                launch.SetApartmentState(ApartmentState.STA);
                launch.Start();
                if (!launch.Join(10000) || exit != 0) return false;
                single.GetMethod("Listen", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(first.Instance, [(Action)(() => shown.Set())]);
                if (!shown.WaitOne(5000)) return false;
                var repeated = Start(name);
                if (repeated.Run || repeated.Instance != null || !shown.WaitOne(5000)) return false;
            }
            // After the first instance leaves, the next launch starts normally.
            var next = Start(name);
            using (next.Instance) return next.Run && next.Instance != null && !shown.WaitOne(200);
        });
        Test("maintenance requires the same unelevated interactive desktop", () =>
        {
            bool Matches(string id, int session, int elevated) =>
                (bool)InvokeGate("MatchesDesktop", id, session, elevated, "A", 1)!;
            return Matches("A", 1, 0) && !Matches("B", 1, 0) && !Matches("A", 2, 0) &&
                !Matches("A", 1, 1) && !Matches("A", 0, 0);
        });
        Test("fresh profile, verified empty inventory", () =>
            GateFailure(f.manager.MigrateLegacyUserData) == null && !File.Exists(f.Settings));
        Directory.CreateDirectory(f.legacy);
        File.WriteAllText(f.Old, Preferences);
        File.WriteAllText(f.OldBattery, History);
        string log = Path.Combine(root.CreateSubdirectory("HBM Logs").FullName, "private.jsonl");
        File.WriteAllText(log, "sentinel");
        var before = Snapshot(root.FullName);
        bool Preserved() => before.OrderBy(k => k.Key).SequenceEqual(Snapshot(root.FullName).OrderBy(k => k.Key));
        Test("unrelated same-name host is not asked to exit", () =>
            !f.WithPeer("opaque", () => Verify(f.current), related: false));
        Test("noncooperating portable peer blocks normal startup without record", () =>
            f.WithPeer("opaque", () =>
            {
                string? reason = GateFailure(() => Verify(f.current, startup: true));
                if (reason != "Exit HBM from the tray in all affected sessions") throw new InvalidOperationException(reason);
                Verify(f.current, startup: true);
            }) && Preserved());
        Test("manual cancel leaves every byte intact without record", () =>
            f.WithPeer("opaque", f.manager.MigrateLegacyUserData) && Preserved());
        Test("PID reuse after snapshot is rejected", () =>
        {
            return !(bool)InvokeGate("PredatesSnapshot", 101L, 100L)! &&
                (bool)InvokeGate("PredatesSnapshot", 99L, 100L)!;
        });
        Test("different name behind a stable handle is rejected", () =>
            f.WithPeer("opaque", () =>
            {
                var captured = ((Func<IEnumerable<(int, string)>>)Find.GetValue(null)!)().Single();
                using var changed = Inventory(() => [(captured.Item1, "HyperXBatteryTray")]);
                if (GateFailure(() => Verify(f.current)) != "Image changed") throw new InvalidOperationException();
                Verify(f.current);
            }) && Preserved());
        Test("legacy peer appears after first clear inventory", () =>
            f.WithPeer("opaque", () =>
            {
                var peers = (Func<IEnumerable<(int, string)>>)Find.GetValue(null)!;
                int attempts = 0;
                using var delayed = Inventory(() => ++attempts == 1 ? [] : peers());
                f.manager.MigrateLegacyUserData();
            }) && Preserved());
        Test("unresolvable process handle", () =>
        {
            using var denied = Inventory(() => [(0, "HyperBatteryMonitor")]);
            return GateFailure(() => f.manager.DeleteUserData()) != null && Preserved();
        });
        Test("access denied prevents direct reset", () =>
        {
            using var denied = Inventory(() => throw new UnauthorizedAccessException());
            return GateFailure(() => f.manager.DeleteUserData()) != null && Preserved();
        });
        Test("incomplete inventory after first name", () =>
        {
            static IEnumerable<(int, string)> Fail()
            {
                yield return (Environment.ProcessId, "HyperBatteryMonitor");
                throw new IOException();
            }
            using var failed = Inventory(Fail);
            return GateFailure(f.manager.MigrateLegacyUserData) != null && Preserved();
        });
        Test("timeout does not authorize a write", () =>
        {
            using var release = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            using var slow = Inventory(() => { release.Wait(5000); done.Set(); throw new IOException(); });
            var reason = GateFailure(f.manager.MigrateLegacyUserData);
            release.Set();
            return done.Wait(4000) && reason == "Inventory timed out" && Preserved();
        });
        foreach (bool reset in new[] { true, false })
            Test("direct maintenance returns nonzero on denial, reset=" + reset, () =>
            {
                using var deny = Inventory(() => throw new UnauthorizedAccessException());
                var main = Gate.Assembly.GetType("HyperXBatteryTray.Program")!;
                int result = (int)main.GetMethod("RunUserDataMaintenance", Private)!.Invoke(null, [f.manager, reset])!;
                return result == 9 && Preserved();
            });
        foreach (int session in new[] { 1, 7 })
        {
            Test("same profile in session " + session + " requires exit for maintenance", () =>
                GateFailure(() => InvokeGate("RequireScope", "A", "A", session, false, (Func<bool>)(() => true))) != null);
            Test("verified current copies can coexist in session " + session, () =>
                GateFailure(() => InvokeGate("RequireScope", "A", "A", session, true, (Func<bool>)(() => true))) == null);
        }
        Test("different SID with unresolved shared files", () =>
            GateFailure(() => InvokeGate("RequireScope", "A", "B", 3, true, (Func<bool>)(() => true))) == "Unresolved shared scope");
        Test("unknown session cannot qualify", () =>
            GateFailure(() => InvokeGate("RequireScope", "A", "A", -1, true, (Func<bool>)(() => true))) != null);
        Test("two matching runner hosts allow startup and refuse maintenance", () =>
        {
            var info = new ProcessStartInfo(CreatePeerHost(true))
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            info.ArgumentList.Add("--gate-pair");
            using var parent = Process.Start(info)!;
            return parent.WaitForExit(20000) && parent.ExitCode == 0;
        });
        Test("cooperative signal alone does not prove identity", () =>
            f.WithPeer("opaque", () =>
            {
                int pid = ((Func<IEnumerable<(int, string)>>)Find.GetValue(null)!)().Single().Item1;
                using var child = Process.GetProcessById(pid);
                string name = (string)InvokeGate("PeerName", pid, child.StartTime.ToUniversalTime().ToFileTimeUtc(), child.SessionId)!;
                using var spoof = new Mutex(false, name);
                Verify(f.current, startup: true);
            }) && Preserved());
        Test("record alone stays blocked with no peer", () =>
        {
            File.WriteAllText(f.Record, """{"SchemaVersion":1}""");
            bool blocked = GateFailure(() => f.manager.DeleteUserData()) == "Legacy or unverifiable capture record" &&
                Unchanged(f.Record, """{"SchemaVersion":1}""");
            File.Delete(f.Record);
            return blocked && Preserved();
        });
        string? InterruptedStage() => Directory.EnumerateFiles(f.current, "settings.json.*.migration.tmp").SingleOrDefault();
        Test("late inventory failure retains source and staging bytes", () =>
        {
            using var failed = Inventory(() => InterruptedStage() != null ? throw new IOException() : []);
            return GateFailure(f.manager.MigrateLegacyUserData) != null &&
                InterruptedStage() is string stage && Unchanged(stage, Preferences) && !File.Exists(f.Settings) &&
                Unchanged(f.Old, Preferences) && Unchanged(f.OldBattery, History);
        });
        Test("voluntary exit and re-enumeration permit retry", () =>
        {
            File.Delete(InterruptedStage()!);
            if (!f.WithPeer("opaque", f.manager.MigrateLegacyUserData) || !Preserved()) return false;
            f.manager.MigrateLegacyUserData();
            return Unchanged(f.Settings, Preferences) && Unchanged(f.Battery, History) && Unchanged(log, "sentinel");
        });
        Test("abandoned private mutex denies entry and releases ownership for retry", () =>
        {
            using var mutex = new Mutex();
            var thread = new Thread(() => mutex.WaitOne());
            thread.Start();
            if (!thread.Join(3000) || GateFailure(() => InvokeGate("Acquire", mutex)) != "Transition abandoned")
                return false;
            return Task.Run(() =>
            {
                InvokeGate("Acquire", mutex);
                mutex.ReleaseMutex();
                return true;
            }).GetAwaiter().GetResult();
        });
        Test("startup peer policy cannot authorize conflicting or pending profile replacement", () =>
        {
            var other = new UserDataContracts(Directory.CreateTempSubdirectory("HBM-conflict-"));
            var migrate = typeof(SettingsManager).GetMethod("MigrateLegacyUserData", BindingFlags.Instance | BindingFlags.NonPublic)!;
            File.WriteAllText(other.Old, Preferences);
            File.WriteAllText(other.Settings, Other);
            if (GateFailure(() => migrate.Invoke(other.manager, [true])) == null || !Unchanged(other.Settings, Other))
                return false;
            File.Move(other.Settings, other.Settings + ".migration.tmp");
            return GateFailure(() => migrate.Invoke(other.manager, [true])) != null &&
                Unchanged(other.Settings + ".migration.tmp", Other) && Unchanged(other.Old, Preferences);
        });
        IDisposable EnterMonitor() => (IDisposable)InvokeGate("Enter", f.current, false, true)!;
        bool ReadOnly() => (bool)Gate.GetProperty("MonitorOnly", Private)!.GetValue(null)!;
        Test("monitoring never ignores an incomplete inventory", () =>
        {
            using var bad = Inventory(() => throw new UnauthorizedAccessException());
            return GateFailure(() => EnterMonitor().Dispose()) != null && !ReadOnly();
        });
        var diagnostics = Gate.Assembly.GetType("HyperXBatteryTray.Diagnostics.BetaDiagnostics", true)!;
        diagnostics.GetProperty("StorageRootOverride", Private)!.SetValue(null, f.current);
        foreach (var (kind, content) in new[] { ("legacy", """{"SchemaVersion":1}"""), ("malformed", "{"),
            ("locked", """{"SchemaVersion":2,"SessionId":42}""") })
        {
            Test(kind + " capture permits read-only monitoring and blocks mutation", () =>
            {
                File.WriteAllText(f.Record, content);
                File.WriteAllText(f.Settings + ".tmp", Other);
                var initial = Snapshot(root.FullName);
                using (var locked = kind == "locked" ? File.Open(f.Record, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                using (EnterMonitor())
                {
                    InvokeGate("VerifyMonitoring", f.current);
                    var settings = f.manager.Load();
                    if (!ReadOnly() || settings.SelectedDevice != "HyperX Cloud III" || settings.BetaDiagnosticsConsentVersion != -5 ||
                        GateFailure(() => Verify(f.current, startup: true)) == null ||
                        GateFailure(f.manager.MigrateLegacyUserData) == null || GateFailure(() => f.manager.DeleteUserData()) == null ||
                        diagnostics.GetMethod("GetResumeCandidate", Private)!.Invoke(null, null) != null ||
                        ((Task<bool>)diagnostics.GetMethod("StartDetailedCapture", Private)!.Invoke(null, [1, true])!).Result)
                        return false;
                    try { f.manager.Save(settings); return false; }
                    catch (IOException) { }
                    var history = f.manager.LoadBatteryHistory();
                    if (!history.Devices.Values.Single().Select(s => s.DropPercent).SequenceEqual([2, 3])) return false;
                    try { f.manager.SaveBatteryHistory(history); return false; }
                    catch (IOException) { }
                }
                return initial.OrderBy(p => p.Key).SequenceEqual(Snapshot(root.FullName).OrderBy(p => p.Key));
            });
        }
        Test("read-only About explains recovery without exposing updater actions", () =>
        {
            File.WriteAllText(f.Record, "{");
            using var gate = EnterMonitor();
            var settings = Program.OfflineProfile(f.manager.Load());
            using var form = new SettingsForm(settings);
            _ = form.Handle;
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(SettingsForm).GetMethod("ShowPage", flags)!.Invoke(form, ["About"]);
            var page = (Control)typeof(SettingsForm).GetField("_activePageLayout", flags)!.GetValue(form)!;
            return ReadOnly() && page.Controls.OfType<Label>().Any(label =>
                label.Text == Localization.Get("CaptureReadOnly", settings.Language)) &&
                typeof(SettingsForm).GetField("_updatesCheckButton", flags)!.GetValue(form) == null;
        });
        Test("unreadable current preferences need recovery before monitoring", () =>
        {
            File.WriteAllText(f.Record, "{");
            using var gate = EnterMonitor();
            using var locked = File.Open(f.Settings, FileMode.Open, FileAccess.Read, FileShare.None);
            return ReadOnly() && GateFailure(() => f.manager.Load()) != null && Unchanged(f.Settings + ".tmp", Other);
        });
        Test("repeated entry after verified recovery is writable, no stale hold", () =>
        {
            File.Delete(f.Record);
            File.Delete(f.Settings + ".tmp");
            for (int i = 0; i < 3; i++)
            {
                using var gate = EnterMonitor();
                if (ReadOnly()) return false;
                Verify(f.current);
            }
            return Unchanged(f.Settings, Preferences) && Unchanged(f.Battery, History);
        });
        Test("pending current session keeps monitoring independent and requires explicit consent", () =>
        {
            long start = DateTimeOffset.UtcNow.AddMinutes(-1).UtcTicks;
            long end = start + TimeSpan.TicksPerHour;
            string content = System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 2, SessionId = 42,
                ConsentVersion = 5, DurationHours = 1, StartedUtcTicks = start, DeadlineUtcTicks = end });
            File.WriteAllText(f.Record, content);
            using var gate = EnterMonitor();
            var offer = diagnostics.GetMethod("GetResumeCandidate", Private)!.Invoke(null, null);
            bool ok = !ReadOnly() && f.manager.Load().SelectedDevice == "HyperX Cloud III" && offer != null &&
                !((Task<bool>)diagnostics.GetMethod("TryResumeDetailedCapture", Private)!.Invoke(null, [offer, false])!).Result &&
                !(bool)diagnostics.GetProperty("IsDetailedCaptureActive", Private)!.GetValue(null)! &&
                Unchanged(f.Record, content);
            File.Delete(f.Record);
            return ok;
        });
        return failures == 0 ? 0 : 1;
    }
}
