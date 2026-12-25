using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using HyperXBatteryTray.Hid;
using HyperXBatteryTray.Settings;

internal static class HidDiagnosticsContracts
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const string Failed = "HID.OpenFailed";
    private static readonly Type Diagnostics = typeof(HidConnection).Assembly
        .GetType("HyperXBatteryTray.Diagnostics.BetaDiagnostics", true)!;
    private static FieldInfo Field(string name) => Diagnostics.GetField(name, Static)!;

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void RunPeer(string id, string mode)
    {
        Check(Guid.TryParseExact(id, "N", out _), "synthetic id");
        string dir = Path.Combine(Path.GetTempPath(), "HBM-peer-" + id);
        Check(Directory.Exists(dir) && File.ReadAllText(Path.Combine(dir, "fixture")) == id, "test scope");
        Diagnostics.GetProperty("StorageRootOverride", Static)!.SetValue(null, dir);
        object? Call(string method, params object?[] args) => Diagnostics.GetMethod(method, Static)!.Invoke(null, args);
        bool Active() => (bool)Diagnostics.GetProperty("IsDetailedCaptureActive", Static)!.GetValue(null)!;
        if (mode == "owner")
        {
            Check(((Task<bool>)Call("StartDetailedCapture", 1, true)!).GetAwaiter().GetResult(), "child owner");
            Console.WriteLine("ready");
            Check(Console.ReadLine() == "exit" && Active(), "non-owner stopped peer");
            // Returning with a live lease exercises OS release without orderly diagnostics shutdown.
            return;
        }
        if (mode == "abandon")
        {
            Check(((Task<bool>)Call("StartDetailedCapture", 1, true)!).GetAwaiter().GetResult(), "child start");
            string session = Path.Combine(dir, "detailed-capture-session.json");
            using (File.OpenRead(session))
            using (new FileStream(session + ".revoked", FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose))
                Check(!(bool)Call("StopDetailedCapture")! && !Active(), "child false stop");
            Call("Stop");
            return;
        }
        object? offer = Call("GetResumeCandidate");
        Check(offer != null && !Active() && !(bool)Diagnostics.GetProperty("IsEnabled", Static)!.GetValue(null)!,
            "silent activation after process loss");
        Check(!((Task<bool>)Call("TryResumeDetailedCapture", offer, false)!).GetAwaiter().GetResult() &&
            !Active(), "declined fresh-process consent");
        Call("Stop");
        Console.WriteLine("stopped");
    }

    private static Process Peer(string id, string mode)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(HidDiagnosticsContracts).Assembly.Location);
        info.ArgumentList.Add("--diagnostics-peer");
        info.ArgumentList.Add(id);
        info.ArgumentList.Add(mode);
        return Process.Start(info)!;
    }

    internal static void Run()
    {
        // Supply only the in-memory queue. Never start a writer or touch a persisted session.
        var channel = Field("_channel");
        var essential = Field("_essentialLoggingEnabled");
        var until = Field("_detailedUntilUtcTicks");
        var repeats = (Dictionary<string, (DateTimeOffset LastWritten, long Suppressed)>)
            Field("EssentialRepeats").GetValue(null)!;
        Check(channel.GetValue(null) == null && !(bool)essential.GetValue(null)! &&
            (long)until.GetValue(null)! == 0 && repeats.Count == 0, "diagnostics already active");
        var entry = channel.FieldType.GetGenericArguments()[0];
        var queue = typeof(Channel).GetMethods().Single(m => m.Name == "CreateUnbounded" &&
            m.GetParameters().Length == 0).MakeGenericMethod(entry).Invoke(null, null)!;
        var reader = channel.FieldType.GetProperty("Reader")!.GetValue(queue)!;
        var tryRead = reader.GetType().GetMethod("TryRead")!;
        bool Read(out object? item)
        {
            object?[] args = [null];
            bool found = (bool)tryRead.Invoke(reader, args)!;
            item = args[0];
            return found;
        }
        JsonElement Take(string name)
        {
            Check(Read(out var item), "missing " + name);
            var json = (string)entry.GetProperty("Json")!.GetValue(item)!;
            var root = JsonSerializer.Deserialize<JsonElement>(json);
            Check(root.GetProperty("Event").GetString() == name, "unexpected event");
            return root.GetProperty("Details");
        }
        void Pass(string name)
        {
            Check(!Read(out _), "extra diagnostic in " + name);
            Console.WriteLine("PASS HID privacy " + name);
        }

        using var hid = new HidConnection();
        var write = Diagnostics.GetMethod("Write", Static)!.CreateDelegate<Action<string, object?>>();
        var trace = typeof(HidConnection).GetMethod("TraceReport", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<string, string, string, byte[], int, Exception>>(hid);
        var fallback = typeof(HidConnection).GetMethod("TraceOutputReportFallback", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<byte[], int>>(hid);
        const string secret = @"\\?\HID#VID_FAKE#SERIAL_PRIVATE";
        var failure = Diagnostics.GetNestedType("HidOpenFailure", BindingFlags.NonPublic)!;
        object Prepare(string stage) => Activator.CreateInstance(failure, secret, stage, 5)!;
        byte[] bytes = [0xAB, 0xCD, 0xEF];
        var error = new Win32Exception(5, @"C:\Private\secret");
        void Raw()
        {
            trace("RX", "Synthetic", "Error", bytes, 2, error);
            fallback(bytes, 5);
        }
        void VerifyOpen(string path, string stage, int code)
        {
            repeats.Clear();
            try { hid.Open(path); throw new InvalidOperationException("unexpected open"); }
            catch (Win32Exception ex) { Check(ex.NativeErrorCode == code && !hid.IsOpen, stage); }
            Check(Take(Failed).GetRawText() == JsonSerializer.Serialize(new { Stage = stage, ErrorCode = code }),
                "unsafe " + stage);
            Pass(stage + " and native exception");
        }

        try
        {
            write(Failed, Prepare("WriteHandle"));
            Check(repeats.Count == 0, "declined event reached suppression");
            // Pending reader stands in for the live worker on this memory-only queue.
            Field("_worker").SetValue(null, new TaskCompletionSource().Task);
            Field("_ready").SetValue(null, Task.FromResult(true));
            channel.SetValue(null, queue);
            write(Failed, Prepare("WriteHandle"));
            Pass("no consent");

            essential.SetValue(null, true);
            // An absent file fails GENERIC_WRITE. A write-only share denies GENERIC_READ.
            string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            VerifyOpen(path, "WriteHandle", 2);
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Write);
            try { VerifyOpen(path, "ReadHandle", 32); }
            finally { file.Dispose(); File.Delete(path); }

            write(Failed, Prepare("ReadHandle"));
            var previous = repeats[Failed];
            Check(previous.Suppressed == 1, "repeat not suppressed");
            repeats[Failed] = (DateTimeOffset.MinValue, previous.Suppressed);
            write(Failed, Prepare("WriteHandle"));
            Check(Take(Failed).GetRawText() ==
                """{"LastOccurrence":{"Stage":"WriteHandle","ErrorCode":5},"SuppressedRepeats":1}""", "repeat details");
            Pass("sanitized repeat summary");

            repeats.Clear();
            write(Failed, Prepare(secret));
            write(Failed, new { Stage = "ReadHandle", ErrorCode = 5, LastOccurrence = new { Path = secret } });
            Check(repeats.Count == 0, "invalid payload affected suppression");
            Pass("reject unexpected stage and payload");

            using var cloud = new HyperXBatteryTray.Devices.Cloud3WirelessDevice();
            var report = cloud.GetType().GetMethod("ProcessInputReport", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<Action<byte[]>>(cloud);
            byte[] connected = [0x66, 0x0B, 1];
            bool notified = false;
            cloud.PhysicalConnectionChanged += (_, value) => notified = value;
            report(connected);
            notified = false;
            long start = GC.GetAllocatedBytesForCurrentThread();
            report(connected);
            Check(GC.GetAllocatedBytesForCurrentThread() == start && notified, "essential selector allocation or lost event");
            Pass("Cloud III connection delivered without detailed formatting");

            Raw();
            long before = GC.GetAllocatedBytesForCurrentThread();
            Raw();
            Check(GC.GetAllocatedBytesForCurrentThread() == before, "inactive report allocation");
            Pass("inactive raw and fallback skip formatting");

            until.SetValue(null, DateTimeOffset.UtcNow.AddHours(1).UtcTicks);
            write(Failed, Prepare("ReadHandle"));
            var detail = Take(Failed);
            Check(detail.GetProperty("Path").GetString() == secret &&
                detail.GetProperty("Stage").GetString() == "ReadHandle" &&
                detail.GetProperty("ErrorCode").GetInt32() == 5, "detailed failure");
            Raw();
            var raw = Take("HID.RawReport");
            var native = Take("HID.OutputReportFallback");
            Check(raw.GetProperty("Hex").GetString() == "ABCD" && raw.GetProperty("Win32Error").GetInt32() == 5 &&
                raw.GetProperty("Exception").GetString() == "Win32Exception" &&
                native.GetProperty("Hex").GetString() == "ABCDEF" && native.GetProperty("Win32Error").GetInt32() == 5,
                "detailed reports");
            Pass("authorized paths and reports");

            essential.SetValue(null, false);
            write(Failed, Prepare("WriteHandle"));
            Check(Take(Failed).GetProperty("Path").GetString() == secret, "temporary consent");
            Pass("temporary capture without essential consent");

            report(connected);
            Check(Take("HID.UnsolicitedReport").GetProperty("Selector").GetString() == "0B" &&
                Take("HID.ConnectionNotification").GetProperty("Selector").GetString() == "66:0B", "selectors");
            Pass("temporary capture preserves Cloud III selectors");

            var prepared = Prepare("ReadHandle");
            essential.SetValue(null, true);
            until.SetValue(null, 0L);
            write(Failed, prepared);
            write("HID.RawReport", new { Hex = "ABCD" });
            write("HID.OutputReportFallback", new { Hex = "ABCDEF" });
            Check(Take(Failed).GetRawText() == """{"Stage":"ReadHandle","ErrorCode":5}""", "revoked failure");
            Pass("authorization lost between preparation and recording");
        }
        finally
        {
            until.SetValue(null, 0L);
            channel.SetValue(null, null);
            Field("_worker").SetValue(null, null);
            Field("_ready").SetValue(null, null);
            essential.SetValue(null, false);
            repeats.Clear();
        }

        Task.Run(RunLifecycleAsync).GetAwaiter().GetResult();
        var dialogType = Diagnostics.Assembly.GetType("HyperXBatteryTray.Diagnostics.BetaConsentDialog", true)!;
        DateTimeOffset end = DateTimeOffset.UtcNow.AddMinutes(30);
        foreach (var language in Localization.SupportedLanguages)
        {
            using var dialog = (Form)Activator.CreateInstance(dialogType, BindingFlags.NonPublic |
                BindingFlags.Instance, null, [language, AppTheme.Dark, false, 1, end], null)!;
            var layout = dialog.Controls.OfType<TableLayoutPanel>().Single();
            var body = ((Panel)layout.GetControlFromPosition(0, 1)!).Controls.OfType<RichTextBox>().Single();
            var footer = (FlowLayoutPanel)layout.GetControlFromPosition(0, 2)!;
            var buttons = footer.Controls.OfType<Button>().ToArray();
            Check(body.ReadOnly && body.TabStop && body.Text.Contains(end.UtcDateTime.ToString("u")) &&
                body.Text.Contains("HID") && dialog.AcceptButton == dialog.CancelButton &&
                dialog.CancelButton is Button { DialogResult: DialogResult.Cancel } &&
                buttons.Count(b => b.DialogResult == DialogResult.OK) == 1 &&
                buttons.Sum(b => b.MinimumSize.Width + b.Margin.Horizontal) <=
                    dialog.ClientSize.Width - layout.Padding.Horizontal, "resume consent " + language);
        }
        Console.WriteLine("PASS Diagnostics 11 localized resume dialogs, keyboard default and UTC disclosure");
    }

    private sealed class Deferred(Action duringSerialization)
    {
        public string Value
        {
            get { duringSerialization(); return "PRIVATE"; }
        }
    }

    private sealed class ControlledStream : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim? HoldDisposal;
        internal ControlledStream(bool holdDisposal)
        {
            if (holdDisposal) HoldDisposal = new();
        }
        internal int FailFlush;
        internal int Flushes;
        internal int Disposals;

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            // Preserve the original data-flush barriers after the empty startup flush.
            if (Length == 0)
            {
                if (FailFlush == -1) throw new IOException("startup flush");
                return;
            }
            Flushes++;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
            if (Flushes == 4097) Drained.TrySetResult();
            if (Flushes == FailFlush) throw new IOException("synthetic flush failure");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposals++;
                Disposing.TrySetResult();
                HoldDisposal?.Wait(TimeSpan.FromSeconds(12));
            }
            base.Dispose(disposing);
        }
    }

    private static readonly List<string> Transitions = new();
    private static readonly List<Action> Posted = new();
    private static readonly List<string> Delivered = new();
    private static void Observe<T>(T kind, int hours, long generation)
    {
        bool locked = Monitor.IsEntered(Field("Gate").GetValue(null)!) ||
            Monitor.IsEntered(Field("SessionGate").GetValue(null)!);
        Transitions.Add(locked ? "locked" : $"{kind}:{hours}");
        typeof(HidConnection).Assembly.GetType("HyperXBatteryTray.HyperXBatteryMonitorApplicationContext", true)!
            .GetMethod("QueueCaptureNotification", Static)!.Invoke(null,
                [kind, generation, (Action<Action>)Posted.Add, (Action)(() => Delivered.Add(kind!.ToString()!))]);
    }

    private static async Task RunLifecycleAsync()
    {
        T Call<T>(string name) where T : Delegate => Diagnostics.GetMethod(name, Static)!.CreateDelegate<T>();
        bool Flag(string name) => (bool)Diagnostics.GetProperty(name, Static)!.GetValue(null)!;
        bool Active() => Flag("IsDetailedCaptureActive");
        bool Enabled() => Flag("IsEnabled");
        long Deadline() => (long)Field("_detailedUntilUtcTicks").GetValue(null)!;
        Task? Worker() => (Task?)Field("_worker").GetValue(null);
        var start = Call<Action>("Start");
        var shutdown = Call<Action>("Stop");
        var disable = Call<Action>("DisableEssentialLogging");
        var begin = Call<Func<int, bool, Task<bool>>>("StartDetailedCapture");
        bool capture(int hours, bool temporary) => begin(hours, temporary).GetAwaiter().GetResult();
        var retry = Call<Func<Task<bool>>>("RetryWriterAsync");
        var stop = Call<Func<bool>>("StopDetailedCapture");
        object? Candidate() => Diagnostics.GetMethod("GetResumeCandidate", Static)!.Invoke(null, null);
        bool Confirm(object? offered, bool yes = true) => ((Task<bool>)Diagnostics
            .GetMethod("TryResumeDetailedCapture", Static)!.Invoke(null, [offered, yes])!).GetAwaiter().GetResult();
        bool resume() => Confirm(Candidate());
        var maintain = Call<Func<Task<(bool Deleted, bool Restored)>>>("ClearLogsAsync");
        async Task<bool> clear() => await maintain() == (true, true);
        var write = Call<Action<string, object?>>("Write");
        var timer = Call<Action<object?>>("OnDetailedDeadlineReached");
        var completed = Call<Action<Task>>("WriterCompleted");
        var storage = Diagnostics.GetProperty("StorageRootOverride", Static)!;
        var open = Field("OpenLog");
        var originalOpen = open.GetValue(null);
        var timeout = Field("DrainTimeout");
        var originalTimeout = timeout.GetValue(null);
        var changed = Diagnostics.GetEvent("DetailedCaptureTransitioned", Static)!;
        var handler = typeof(HidDiagnosticsContracts).GetMethod(nameof(Observe), Static)!
            .MakeGenericMethod(Diagnostics.GetNestedType("DetailedCaptureTransition", Static)!)
            .CreateDelegate(changed.EventHandlerType!);
        var root = Directory.CreateTempSubdirectory("HBM-contracts-");
        var bound = TimeSpan.FromSeconds(10);
        string session = "", folder = "";
        void Setup()
        {
            Check(!Enabled() && Deadline() == 0 && !Flag("RevocationPending") &&
                !Flag("HasEssentialConsent"), "leaked lifecycle state");
            Transitions.Clear();
            Posted.Clear();
            Delivered.Clear();
            string dir = root.CreateSubdirectory(Path.GetRandomFileName()).FullName;
            storage.SetValue(null, dir);
            session = Path.Combine(dir, "detailed-capture-session.json");
            folder = Path.Combine(dir, "HBM Logs");
            Check(Equals(Diagnostics.GetProperty("LogsFolder", Static)!.GetValue(null), folder) &&
                Equals(Diagnostics.GetProperty("CaptureSessionPath", Static)!.GetValue(null), session),
                "storage isolation");
        }
        JsonElement[] Entries() => Directory.EnumerateFiles(folder, "HBM-*.jsonl")
            .SelectMany(File.ReadLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        void Expire()
        {
            long elapsed = DateTimeOffset.UtcNow.AddMinutes(-1).UtcTicks;
            Field("_detailedUntilUtcTicks").SetValue(null, elapsed);
            write("Monitor.UnhandledCycleError", new { Value = "PRIVATE" });
            timer(elapsed);
            timer(elapsed);
        }
        static void Pass(string name) => Console.WriteLine("PASS Diagnostics " + name);
        ControlledStream Block(int fail = 0, bool holdDisposal = false)
        {
            ControlledStream stream = new(holdDisposal) { FailFlush = fail };
            open.SetValue(null, (Func<string, Stream>)(_ => stream));
            return stream;
        }
        void UseFiles() => open.SetValue(null, originalOpen);
        // Elevated tokens can default file ownership to Administrators. Create fixtures as HBM creates its logs.
        Stream CreateLog(string path) => ((Func<string, Stream>)originalOpen!)(path);
        void WriteLog(string path, string text)
        {
            using var writer = new StreamWriter(CreateLog(path));
            writer.Write(text);
        }
        void CheckOrder(params string[] expected) =>
            Check(Transitions.SequenceEqual(expected), string.Join(", ", Transitions));

        changed.GetAddMethod(true)!.Invoke(null, [handler]);
        try
        {
            foreach (bool manual in new[] { false, true })
            {
                Setup();
                if (manual) start();
                Check(capture(1, !manual) && File.Exists(session) && Active(), "capture");
                var failure = Activator.CreateInstance(Diagnostics.GetNestedType("HidOpenFailure", Static)!,
                    @"\\?\HID#SYNTHETIC#TEST", "WriteHandle", 5);
                write(Failed, failure);
                if (manual) Check(stop(), "manual revocation");
                else Expire();
                write(Failed, failure);
                write("HID.RawReport", new { Hex = "AABB" });
                write("HID.OutputReportFallback", new { Hex = "AABB" });
                Check(!File.Exists(session) && !Active() && Enabled() == manual &&
                    Flag("IsEssentialLoggingEnabled") == manual, "end state");
                shutdown();
                CheckOrder("Started:1", manual ? "Stopped:0" : "Completed:1");
                var entries = Entries();
                Check(entries.Length == (manual ? 4 : 3) &&
                    entries[0].GetProperty("Event").GetString() == "Diagnostics.DetailedCaptureStarted" &&
                    entries[1].GetProperty("Details").GetProperty("Path").GetString() == @"\\?\HID#SYNTHETIC#TEST" &&
                    entries[2].GetProperty("Event").GetString() ==
                        (manual ? "Diagnostics.DetailedCaptureStopped" : "Diagnostics.DetailedCaptureCompleted"),
                    "authorized queue and transition");
                if (manual) Check(entries[3].GetProperty("Event").GetString() == Failed &&
                    entries[3].GetProperty("Details").GetRawText() == """{"Stage":"WriteHandle","ErrorCode":5}""",
                    "essential projection");
                Pass(manual ? "manual stop to essential" : "temporary expiry to off");
            }

            Setup();
            Check(!capture(1, false) && !capture(0, true) && !capture(25, true) && !Enabled(), "consent");
            start();
            Check(capture(24, false), "maximum duration");
            long original = Deadline();
            disable();
            Check(Active() && !Flag("HasEssentialConsent") && Deadline() == original, "independent grant");
            write("HID.RawReport", new { Hex = "1234" });
            Check(stop(), "stop independent");
            write("Process.UnhandledException", new { Value = "PRIVATE" });
            shutdown();
            Check(Entries().Length == 3 && !Enabled() && !File.Exists(session), "post-stop event");
            Pass("consent bounds and independent temporary capture");

            Setup();
            start();
            Check(capture(1, false), "first session");
            long old = Deadline();
            bool replaced = false;
            write("HID.RawReport", new Deferred(() => replaced = stop() && capture(3, false)));
            timer(old);
            Check(replaced && Active() && Deadline() != old, "stale timer or locked serialization");
            write("HID.RawReport", new Deferred(() => Field("_detailedUntilUtcTicks")
                .SetValue(null, DateTimeOffset.UtcNow.AddSeconds(-1).UtcTicks)));
            timer(Deadline());
            shutdown();
            CheckOrder("Started:1", "Stopped:0", "Started:3", "Completed:3");
            Check(Entries().Length == 4 && !Entries().Any(e => e.ToString().Contains("PRIVATE")), "stale grant");
            Pass("serialization across stop, new grant, stale timer and deadline");

            Setup();
            Check(capture(1, true), "writer replacement");
            original = Deadline();
            Task first = Worker()!;
            bool cleared = false;
            write("HID.RawReport", new Deferred(() => cleared = clear().GetAwaiter().GetResult()));
            completed(first);
            Check(cleared && first.IsCompleted && Worker() != first && Deadline() == original && Active(),
                "stale worker completion");
            write("HID.RawReport", new { Hex = "new" });
            Check(stop(), "replacement stop");
            shutdown();
            Check(Entries().Length == 2 && Entries()[0].ToString().Contains("new"), "stale admission");
            Pass("clear, writer replacement and stale completion during serialization");

            Setup();
            var timed = Block(2, holdDisposal: true);
            Check(capture(1, true), "timed writer");
            original = Deadline();
            first = Worker()!;
            timed.Release.SetResult();
            await timed.Entered.Task.WaitAsync(bound);
            write("HID.RawReport", new { Hex = "pending" });
            await timed.Disposing.Task.WaitAsync(bound);
            Check(!Enabled() && Worker() == first && !first.IsCompleted, "accepting during failed disposal");
            timed.HoldDisposal!.Set();
            try { await first.WaitAsync(bound); throw new InvalidOperationException("expected flush fault"); }
            catch (IOException) { }
            timed.HoldDisposal.Dispose();
            Check(SpinWait.SpinUntil(() => Worker() == null, bound) && !Enabled() && !Active() &&
                !Flag("HasEssentialConsent") && Deadline() == original &&
                timed.Disposals == 1 && timed.Flushes >= 2, "fault or disposal");
            UseFiles();
            Check(await clear() && Active() && Deadline() == original, "explicit recovery");
            Check(stop(), "timed stop");
            shutdown();
            Pass("timed flush fault, disposal, status and explicit recovery");

            Setup();
            start();
            first = Worker()!;
            var channel = Field("_channel");
            var writer = channel.FieldType.GetProperty("Writer")!.GetValue(channel.GetValue(null))!;
            Check((bool)writer.GetType().GetMethod("TryComplete")!.Invoke(writer, [null])!, "complete");
            await first.WaitAsync(bound);
            Check(!Enabled() && Flag("HasEssentialConsent") && !Flag("IsEssentialLoggingEnabled"), "status");
            start();
            completed(first);
            Check(Enabled() && Worker() != first, "explicit restart");
            shutdown();
            Pass("unexpected worker completion and essential restart");

            Setup();
            ControlledStream blocked = Block();
            Check(capture(3, true), "timeout setup");
            await blocked.Entered.Task.WaitAsync(bound);
            original = Deadline();
            first = Worker()!;
            string kept = Path.Combine(folder, "HBM-20261213-123456-42-001.jsonl");
            WriteLog(kept, "keep");
            timeout.SetValue(null, TimeSpan.Zero);
            Check(!await clear() && !Enabled() && Worker() == first && File.Exists(kept), "drain timeout");
            start();
            Check(Worker() == first && !Enabled() && !await clear() && File.Exists(kept), "overlap");
            timeout.SetValue(null, originalTimeout);
            UseFiles();
            blocked.Release.SetResult();
            await first.WaitAsync(bound);
            Check(SpinWait.SpinUntil(() => Enabled() && Active(), bound) && blocked.Disposals == 1 && Worker() != first &&
                Deadline() == original && Active() && File.Exists(kept), "late drain recovery");
            Check(stop(), "late stop");
            shutdown();
            Pass("drain timeout, exclusive ownership and late handoff");

            Setup();
            blocked = Block(1);
            start();
            write("Test.ImmediateFailed", null);
            await blocked.Entered.Task.WaitAsync(bound);
            kept = Path.Combine(folder, "HBM-20261213-123456-42-001.jsonl");
            WriteLog(kept, "keep");
            var pending = clear();
            Check(!pending.IsCompleted && !await clear(), "concurrent clear");
            UseFiles();
            blocked.Release.SetResult();
            Check(!await pending.WaitAsync(bound) && Enabled() && File.Exists(kept) &&
                blocked.Disposals == 1, "faulted drain");
            shutdown();
            Pass("per-entry flush fault during drain and concurrent clear");

            Setup();
            blocked = Block();
            Check(capture(1, true), "capacity setup");
            await blocked.Entered.Task.WaitAsync(bound);
            for (int i = 0; i < 4097; i++) write("Synthetic.Failed", null);
            Check((long)Field("_droppedEntries").GetValue(null)! == 1, "queue limit");
            blocked.Release.SetResult();
            await blocked.Drained.Task.WaitAsync(bound);
            Check(stop(), "capacity stop");
            shutdown();
            UseFiles();
            string[] lines = System.Text.Encoding.UTF8.GetString(blocked.ToArray())
                .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Check(lines.Length == 4099 && lines[^2].Contains("Diagnostics.EntriesDropped") &&
                JsonSerializer.Deserialize<JsonElement>(lines[^2]).GetProperty("Details").GetProperty("Count")
                    .GetInt32() == 1 && (long)Field("_droppedEntries").GetValue(null)! == 0, "drop count");
            Pass("bounded queue and dropped-entry accounting");

            foreach (bool manual in new[] { false, true })
            {
                Setup();
                blocked = Block();
                Check(capture(1, true), "maintenance setup");
                await blocked.Entered.Task.WaitAsync(bound);
                kept = Path.Combine(folder, "HBM-20261213-123456-42-001.jsonl");
                WriteLog(kept, "keep");
                pending = clear();
                Check(!pending.IsCompleted && !Enabled() && File.Exists(kept), "premature delete");
                if (manual) Check(stop(), "maintenance stop");
                else Expire();
                UseFiles();
                blocked.Release.SetResult();
                Check(await pending.WaitAsync(bound) && !File.Exists(kept) && !Enabled() &&
                    !File.Exists(session) && !resume(), "maintenance restored stale grant");
                CheckOrder("Started:1", manual ? "Stopped:0" : "Completed:1");
                shutdown();
                Pass(manual ? "manual revocation during clear" : "expiration during clear");
            }

            Setup();
            start();
            Directory.CreateDirectory(folder);
            kept = Path.Combine(folder, "HBM-20261213-123456-43-001.jsonl");
            string other = Path.Combine(folder, "other.jsonl");
            string nested = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName,
                "HBM-nested.jsonl");
            File.WriteAllText(other, "untouched");
            File.WriteAllText(nested, "untouched");
            using (CreateLog(kept))
                Check(!await clear() && File.Exists(kept) && Enabled(), "failed deletion");
            Check(await clear() && !File.Exists(kept) && File.Exists(other) && File.Exists(nested) &&
                Flag("IsEssentialLoggingEnabled"), "deletion scope");
            shutdown();
            Pass("locked log, deletion scope and consent restoration");

            Setup();
            Check(capture(1, true), "persist");
            original = Deadline();
            shutdown();
            string valid = File.ReadAllText(session);
            var offer = Candidate();
            Check(offer != null && !Active() && !Enabled() && !Confirm(offer, false) &&
                !Enabled() && Deadline() == 0, "automatic or declined resume");
            Check(Confirm(offer) && Deadline() == original && !Flag("HasEssentialConsent") &&
                !capture(24, true) && File.ReadAllText(session) == valid, "restart deadline");
            using (File.Open(session, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Check(stop() && new FileInfo(session).Length == 0, "invalidation");
            shutdown();
            Check(!resume(), "invalidated resume");
            CheckOrder("Started:1", "Resumed:1", "Stopped:0");
            Pass("restart at original deadline and delete-denied invalidation");

            Setup();
            Check(capture(1, true), "locked record");
            string marker = session + ".revoked";
            using (File.OpenRead(session))
            {
                Check(stop() && !Enabled() && new FileInfo(marker).Length == 0, "revocation marker");
                shutdown();
                Check(!resume() && File.Exists(marker) && !capture(1, true), "locked revoked record");
            }
            Check(!resume() && !File.Exists(marker) && !File.Exists(session), "revoked record cleanup");
            CheckOrder("Started:1", "Stopped:0");
            Pass("locked authorization, durable revocation marker and restart cleanup");

            Setup();
            Check(capture(1, true), "locked session");
            using (File.OpenRead(session))
            using (new FileStream(session + ".revoked", FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                Check(!stop() && !Enabled() && Flag("RevocationPending") && !Active(), "false revocation");
                shutdown();
                Check(!resume() && !stop() && !capture(1, true), "revocation bypass");
            }
            Check(!File.Exists(session + ".revoked") && File.Exists(session) && !resume(),
                "unverified revocation resumed");
            Check(stop() && !Flag("RevocationPending") && !File.Exists(session) && !resume(), "retry");
            CheckOrder("Started:1");
            Pass("failed deletion and invalidation, blocked resume, verified retry");

            Setup();
            var state = JsonSerializer.Deserialize<Dictionary<string, long>>(valid)!;
            string Replace(string key, long value) =>
                JsonSerializer.Serialize(new Dictionary<string, long>(state) { [key] = value });
            long expired = DateTimeOffset.UtcNow.AddMinutes(-1).UtcTicks;
            string elapsedRecord = JsonSerializer.Serialize(new Dictionary<string, long>(state)
            {
                ["StartedUtcTicks"] = expired - TimeSpan.TicksPerHour, ["DeadlineUtcTicks"] = expired
            });
            foreach (string invalid in new[] { "{}", "{", valid + new string(' ', 4096),
                "{\"DurationHours\":2," + valid[1..], "{\"Revoked\":true," + valid[1..], elapsedRecord,
                Replace("SchemaVersion", 3), Replace("ConsentVersion", -1), Replace("DurationHours", 25),
                Replace("DeadlineUtcTicks", original + 1) })
            {
                File.WriteAllText(session, invalid);
                Check(!resume() && !Enabled() && Deadline() == 0, "unsafe resume");
            }
            CheckOrder();
            Pass("malformed, oversized, revoked, incompatible and expired records");

            Setup();
            start();
            Check(capture(1, false), "UI order start");
            Expire();
            Check(capture(3, false), "UI order replacement");
            Check(Posted.Count == 3, "UI callbacks");
            Posted[2]();
            Posted[1]();
            Posted[0]();
            Check(Delivered.SequenceEqual(["Started"]), "stale UI activation or completion");
            Expire();
            Posted[^1]();
            Check(capture(1, false) && stop(), "manual notification");
            Posted[^2]();
            Posted[^1]();
            Check(Delivered.SequenceEqual(["Started", "Completed", "Stopped"]), "latest terminal callbacks");
            Check(capture(1, false), "shutdown callback");
            shutdown();
            Posted[^1]();
            Check(Delivered.Count == 3, "notification after shutdown");
            Pass("delayed UI delivery, legitimate completion, manual stop and shutdown");

            Setup();
            start();
            Check(await retry(), "essential ready");
            bool replacedDuringWrite = false;
            write("Synthetic.ClearFailed", new Deferred(() => replacedDuringWrite = clear().GetAwaiter().GetResult()));
            Check(replacedDuringWrite, "essential replacement during serialization");
            write("Synthetic.ClearFailed", new { Safe = 1 });
            Parallel.For(0, 64, _ => write("Synthetic.ConcurrentFailed", null));
            shutdown();
            var admitted = Entries();
            Check(admitted.Length == 2 && admitted[0].ToString().Contains("Safe") &&
                !admitted.Any(item => item.ToString().Contains("PRIVATE")), "repeat across replacement");
            var counts = (Dictionary<string, (DateTimeOffset LastWritten, long Suppressed)>)
                Field("EssentialRepeats").GetValue(null)!;
            Check(counts["Synthetic.ConcurrentFailed"].Suppressed == 63, "concurrent repeat count");
            Pass("discarded producer across Clear and concurrent repeat admission");

            Setup();
            blocked = Block();
            start();
            write("Synthetic.HeadFailed", null);
            await blocked.Entered.Task.WaitAsync(bound);
            for (int i = 0; i < 4096; i++) write("Synthetic." + i + "Failed", null);
            var sanitized = Activator.CreateInstance(Diagnostics.GetNestedType("HidOpenFailure", Static)!,
                "PRIVATE", "ReadHandle", 5);
            write(Failed, sanitized);
            write(Failed, sanitized);
            Check(!counts.ContainsKey(Failed) && (long)Field("_droppedEntries").GetValue(null)! == 2,
                "failed enqueue consumed suppression");
            blocked.Release.SetResult();
            await blocked.Drained.Task.WaitAsync(bound);
            write(Failed, sanitized);
            shutdown();
            UseFiles();
            string recorded = System.Text.Encoding.UTF8.GetString(blocked.ToArray());
            Check(recorded.Contains("EntriesDropped") && recorded.Contains("ReadHandle") &&
                !recorded.Contains("PRIVATE") && counts[Failed].Suppressed == 0, "queue recovery");
            Pass("saturation leaves essential repeat slot free and preserves projection");

            Setup();
            string isolated = (string)storage.GetValue(null)!;
            string previousDirectory = Environment.CurrentDirectory;
            string sentinel = Path.Combine(Directory.CreateDirectory(folder).FullName,
                "HBM-20261213-120000-1-001.jsonl");
            WriteLog(sentinel, "keep");
            File.SetLastWriteTimeUtc(sentinel, DateTime.UtcNow.AddDays(-20));
            File.WriteAllText(session, valid);
            try
            {
                Environment.CurrentDirectory = isolated;
                foreach (string bad in new[] { "", ".", "relative", @"C:relative", @"\rooted",
                    Path.Combine(isolated, "..", Path.GetFileName(isolated)), Path.Combine(isolated, "missing") })
                {
                    storage.SetValue(null, bad);
                    Check(Candidate() == null && !capture(1, true) && !await clear(), "unsafe path");
                    start();
                    Check(!await retry(), "invalid essential root");
                    shutdown();
                    var usage = ((int, long))Diagnostics.GetMethod("GetStorageUsage", Static)!.Invoke(null, null)!;
                    Check(usage.Item1 == -1 && File.ReadAllText(session) == valid &&
                        File.ReadAllText(sentinel) == "keep", "relative I/O or false zero");
                }
            }
            finally { Environment.CurrentDirectory = previousDirectory; storage.SetValue(null, isolated); }
            File.WriteAllText(Path.Combine(folder, "HBM-not-ours.jsonl"), "safe");
            Check(await clear() && !File.Exists(sentinel) && File.Exists(Path.Combine(folder, "HBM-not-ours.jsonl")),
                "ownership pattern");
            Pass("missing, relative, ambiguous roots and unowned matching sentinel");

            Setup();
            var legacyFields = new Dictionary<string, long>(state) { ["SchemaVersion"] = 1 };
            legacyFields.Remove("SessionId");
            string legacy = JsonSerializer.Serialize(legacyFields);
            bool LegacyReader()
            {
                if (!File.Exists(session) || new FileInfo(session).Length == 0) return false;
                var fields = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(session))!;
                long now = DateTimeOffset.UtcNow.UtcTicks;
                return fields["SchemaVersion"] == 1 && fields["ConsentVersion"] == 5 &&
                    fields["DurationHours"] is >= 1 and <= 24 && fields["StartedUtcTicks"] > 0 &&
                    fields["StartedUtcTicks"] <= now && fields["DeadlineUtcTicks"] > now &&
                    fields["DeadlineUtcTicks"] - fields["StartedUtcTicks"] ==
                        fields["DurationHours"] * TimeSpan.TicksPerHour;
            }
            File.WriteAllText(session, legacy);
            Check(LegacyReader(), "legacy fixture");
            start();
            offer = Candidate();
            Check(offer == null && LegacyReader() && Flag("ScopeUnavailable") && !Active() &&
                Flag("HasEssentialConsent") && !capture(1, true) && File.ReadAllText(session) == legacy,
                "legacy admission or replacement");
            // An independently provisioned current session still needs fresh consent.
            File.WriteAllText(session, valid);
            offer = Candidate();
            Check(offer != null && !Active() && !LegacyReader(), "current offer");
            write("HID.RawReport", new { Hex = "PRIVATE" });
            Check(!Confirm(offer, false) && !Active() && Flag("HasEssentialConsent"), "decline");
            Check(Confirm(offer) && Deadline() == original && stop() && !LegacyReader(), "current confirmation");
            shutdown();
            Check(!Entries().Any(item => item.ToString().Contains("PRIVATE")), "pre-confirmation admission");
            Pass("legacy reader blocked, current session decline, explicit consent and neutralization");

            Setup();
            File.WriteAllText(session, legacy);
            File.WriteAllText(session + ".revoked", "");
            using (File.OpenRead(session))
                Check(Candidate() == null && Flag("ScopeUnavailable") && LegacyReader() &&
                    File.Exists(session + ".revoked") && !stop(), "legacy marker-only success");
            using (File.Open(session, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(Candidate() == null && Flag("ScopeUnavailable") && !stop(), "unreadable session");
            Check(Candidate() == null && !capture(1, true) && !stop() && LegacyReader() &&
                File.ReadAllText(session) == legacy, "legacy retry must not mutate");
            File.WriteAllText(session, valid);
            Check(Candidate() == null && !File.Exists(session) && !File.Exists(session + ".revoked"),
                "verified current revocation retry");
            shutdown();
            Pass("old reader ignores marker, unreadable and legacy records stay blocked on retry");

            Setup();
            File.WriteAllText(session, valid.PadRight(4096));
            offer = Candidate();
            Check(offer != null && !Enabled(), "4096 boundary");
            File.WriteAllText(session, Replace("SessionId", state["SessionId"] + 1));
            Check(!Confirm(offer) && !Enabled(), "changed session identity");
            offer = Candidate();
            File.WriteAllText(session + ".revoked", "");
            Check(!Confirm(offer) && !Active() && !File.Exists(session), "revocation during prompt");
            File.WriteAllText(session, valid);
            offer = Candidate();
            File.WriteAllText(session, elapsedRecord);
            Check(!Confirm(offer) && !Enabled(), "expiry during prompt");
            File.WriteAllText(session, valid.PadRight(4097));
            Check(Candidate() == null && !Enabled(), "4097 boundary");
            File.WriteAllText(session, Replace("SessionId", 0));
            Check(Candidate() == null && !Enabled(), "missing identity");
            Pass("confirmation revalidates identity, marker, deadline and input length");

            Setup();
            var probe = Block(-1);
            Check(!capture(1, true) && !File.Exists(session) && !Active() && !Flag("RevocationPending"),
                "initial flush failure");
            shutdown();
            Check(probe.Disposals == 1 && Posted.Count == 0, "startup failure notified");
            UseFiles();
            Pass("initial writer flush failure rolls back before notification");

            Setup();
            Directory.CreateDirectory(folder);
            string guard = Path.Combine(folder, ".hbm-capture.lock");
            using (File.Open(guard, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Check(!capture(1, true) && !await clear() && !File.Exists(session) && Flag("ScopeBusy"),
                    "shared log folder lease");
            }
            Check(capture(1, true) && stop(), "shared log lease release");
            shutdown();
            Pass("separate profile cannot bypass shared log folder lease");

            foreach (string route in new[] { "delete", "truncate", "marker", "none", "cancel" })
            {
                Setup();
                var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var resumeOpen = new ManualResetEventSlim(false);
                open.SetValue(null, (Func<string, Stream>)(_ =>
                {
                    entering.TrySetResult();
                    Check(resumeOpen.Wait(bound), "open timed out");
                    throw new IOException("synthetic activation fault");
                }));
                Task<bool> activating = begin(1, true);
                await entering.Task.WaitAsync(bound);
                Check(!Active() && !LegacyReader() && !await clear() && !capture(1, true) &&
                    Flag("Activating") && !activating.IsCompleted, "admission before open");
                write("HID.RawReport", new { Secret = "PRIVATE" });
                using (route == "truncate" ? File.Open(session, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                    : route is "marker" or "none" ? File.OpenRead(session) : null)
                using (route == "none" ? new FileStream(session + ".revoked", FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.DeleteOnClose) : null)
                {
                    if (route == "cancel") Check(stop(), "cancel during open");
                    resumeOpen.Set();
                    Check(!await activating.WaitAsync(bound) && !Enabled() && !Active() &&
                        Flag("RevocationPending") == (route == "none"), "rollback " + route);
                    Check(route switch
                    {
                        "truncate" => new FileInfo(session).Length == 0,
                        "marker" => File.Exists(session + ".revoked") && !LegacyReader(),
                        "none" => File.Exists(session) && !stop(),
                        _ => !File.Exists(session)
                    }, "rollback path " + route);
                }
                shutdown();
                CheckOrder();
                if (route == "none") Check(!resume() && stop(), "blocked rollback retry");
                Check(Candidate() == null, "rollback left offer");
                UseFiles();
                Pass("blocked activation and rollback " + route);
            }

            Setup();
            open.SetValue(null, (Func<string, Stream>)(_ => throw new IOException("open")));
            start();
            Check(!await retry() && Flag("HasEssentialConsent") && !Flag("IsEssentialLoggingEnabled"),
                "essential open failure");
            Check(SpinWait.SpinUntil(() => Worker() == null, bound), "faulted worker");
            UseFiles();
            Check(await retry() && Flag("IsEssentialLoggingEnabled"), "zero-file recovery");
            Check(capture(1, false), "writer restart");
            long until = Deadline();
            open.SetValue(null, (Func<string, Stream>)(_ => throw new IOException("handoff")));
            Check(await maintain() == (true, false) && Deadline() == until && !Active(), "clear hid recovery failure");
            Check(SpinWait.SpinUntil(() => Worker() == null, bound), "failed handoff");
            UseFiles();
            Check(await retry() && Active() && Deadline() == until && stop(), "retry extended capture");
            shutdown();
            Pass("writer status, failed Clear handoff and non-destructive retry");

            Setup();
            string id = Guid.NewGuid().ToString("N");
            string peerRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "HBM-peer-" + id)).FullName;
            File.WriteAllText(Path.Combine(peerRoot, "fixture"), id);
            storage.SetValue(null, peerRoot);
            session = Path.Combine(peerRoot, "detailed-capture-session.json");
            folder = Path.Combine(peerRoot, "HBM Logs");
            using (var owner = Peer(id, "owner"))
            {
                try
                {
                    Check(await owner.StandardOutput.ReadLineAsync().WaitAsync(bound) == "ready", "owner ready");
                    string bytes = File.ReadAllText(session);
                    var deadline = JsonSerializer.Deserialize<Dictionary<string, long>>(bytes)!["DeadlineUtcTicks"];
                    kept = Path.Combine(folder, "HBM-20261213-103200-4-001.jsonl");
                    WriteLog(kept, "keep");
                    File.SetLastWriteTimeUtc(kept, DateTime.UtcNow.AddDays(-20));
                    start();
                    Check(await retry() && Flag("IsEssentialLoggingEnabled"), "non-owner essential");
                    write("Synthetic.OtherFailed", null);
                    Check(!capture(1, false) && !Active() && !stop() && !await clear() &&
                        Candidate() == null && Flag("ScopeBusy"), "non-owner mutation");
                    shutdown();
                    Check(File.Exists(kept) && File.ReadAllText(session) == bytes, "cross-process prune");
                    owner.StandardInput.WriteLine("exit");
                    await owner.WaitForExitAsync().WaitAsync(bound);
                    Check(owner.ExitCode == 0 && !Enabled() && !LegacyReader(), "owner exit");
                    offer = Candidate();
                    Check(offer != null && !Active() && Confirm(offer) && Deadline() == deadline, "lease handoff");
                    Check(stop() && !Active() && !File.Exists(session), "new owner stop");
                    shutdown();
                }
                finally
                {
                    if (!owner.HasExited) owner.StandardInput.Close();
                }
            }
            Pass("two processes, exclusive owner, non-owner Stop, Clear, prune and owner exit");

            using (var failed = Peer(id, "abandon"))
            {
                await failed.WaitForExitAsync().WaitAsync(bound);
                Check(failed.ExitCode == 0 && File.Exists(session) && !File.Exists(session + ".revoked"),
                    "all revocation routes failed");
            }
            valid = File.ReadAllText(session);
            using (var reader = Peer(id, "reader"))
            {
                Check(await reader.StandardOutput.ReadLineAsync().WaitAsync(bound) == "stopped", "fresh process");
                await reader.WaitForExitAsync().WaitAsync(bound);
                Check(reader.ExitCode == 0 && File.ReadAllText(session) == valid, "fresh process denial");
            }
            Directory.Delete(peerRoot, recursive: true);
            Pass("fresh process refuses silent resume of a surviving record");
        }
        finally
        {
            shutdown();
            changed.GetRemoveMethod(true)!.Invoke(null, [handler]);
            UseFiles();
            timeout.SetValue(null, originalTimeout);
            if (Worker() is { IsCompleted: false } late)
                await late.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            storage.SetValue(null, null);
            root.Delete(recursive: true);
        }
    }
}
