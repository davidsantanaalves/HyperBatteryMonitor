using System.Diagnostics;
using HyperXBatteryTray.Settings;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static HyperXBatteryTray.InstallationGate;

namespace HyperXBatteryTray.Diagnostics;

/// <summary>Consent-gated local diagnostics: essential errors, or temporary detailed HID capture.</summary>
internal static class BetaDiagnostics
{
    // Updated terms distinguish essential diagnostics from time-limited raw HID capture.
    internal const int ConsentVersion = 5;
    private const long MaxFileBytes = 10L * 1024 * 1024;
    private const long MaxDirectoryBytes = 100L * 1024 * 1024;
    private const int RetentionDays = 14;
    private const int FlushThresholdBytes = 32 * 1024;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EssentialRepeatWindow = TimeSpan.FromMinutes(10);
    private static readonly object Gate = new();
    // Repeat state commits with queue admission under Gate.
    private static readonly Dictionary<string, (DateTimeOffset LastWritten, long Suppressed)> EssentialRepeats = new(StringComparer.Ordinal);
    // Session mutations take SessionGate before Gate. Event admission never waits on session I/O.
    private static readonly object SessionGate = new();
    private static bool _clearing;
    private static bool _restartAfterDrain;
    private static bool _revocationPending;
    private static FileStream? _owner;
    private static FileStream? _logOwner;
    private static bool _pruning;
    private static volatile CaptureSessionState? _activating;
    private static Task<bool>? _ready;
    private static long _generation;
    private static readonly Queue<(DetailedCaptureTransition Kind, int Hours, long Generation)> Transitions = new();
    private static bool _dispatching;
    private static TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private static string? StorageRootOverride { get; set; }
    private static Func<string, Stream> OpenLog = name => ProfileFile.OpenPrivateLog(name);
    private static Channel<LogEntry>? _channel;
    private static Task? _worker;
    private static long _detailedUntilUtcTicks;
    private static long _droppedEntries;
    private static System.Threading.Timer? _detailedDeadlineTimer;
    private static int _detailedDurationHours;
    private static bool _essentialLoggingEnabled;
    private const int CaptureSessionSchemaVersion = 2;
    private const string CaptureSessionFileName = "detailed-capture-session.json";

    // This file holds only the session deadline and consent revision, not HID data
    // or any persistent change to essential diagnostics preferences.
    internal sealed record CaptureSessionState
    {
        public CaptureSessionState() { }

        public long SessionId { get; init; }
        public int SchemaVersion { get; init; }
        public int ConsentVersion { get; init; }
        public int DurationHours { get; init; }
        public long StartedUtcTicks { get; init; }
        public long DeadlineUtcTicks { get; init; }
    }

    private static string TrustedRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
            root.StartsWith(@"\\?\") || root.StartsWith(@"\\.\") ||
            Path.GetFullPath(root) != root || Path.GetPathRoot(root) == root)
            throw new IOException("Invalid diagnostics root.");
        for (DirectoryInfo? dir = new(root); dir != null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Untrusted diagnostics root.");
        return root;
    }

    private static void CheckDirectory(string path, bool required = false)
    {
        if (!required && IsMissing(path)) return;
        var info = new DirectoryInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unavailable diagnostics directory.");
    }

    private static string Profile
    {
        get
        {
            if (StorageRootOverride != null) return TrustedRoot(StorageRootOverride);
            string root = TrustedRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            string directory = Path.Combine(root, ApplicationRuntime.UserDataDirectoryName);
            CheckDirectory(directory);
            return directory;
        }
    }

    private static string CaptureSessionPath => Path.Combine(Profile, CaptureSessionFileName);

    internal static bool ScopeUnavailable { get; private set; }
    internal static bool ScopeBusy { get; private set; }

    // A kernel file handle in the user's own profile survives awaits and closes on process exit.
    private static FileStream LockFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!IsMissing(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected diagnostics lock link.");
        return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool AcquireScope(bool includeLogs = false)
    {
        try
        {
            _owner ??= LockFile(CaptureSessionPath + ".lock");
            // Test and normal profiles can share Documents. Take both leases in this order.
            if (includeLogs) _logOwner ??= LockFile(Path.Combine(LogsFolder, ".hbm-capture.lock"));
            ScopeBusy = ScopeUnavailable = false;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Diagnostics scope unavailable: {ex.GetType().Name}");
            ScopeBusy = (ex.HResult & 0xffff) == 32;
            ScopeUnavailable = true;
            ReleaseIfIdle();
            return false;
        }
    }

    private static void ReleaseIfIdle()
    {
        if (_clearing || _pruning || _activating != null || _revocationPending || _detailedUntilUtcTicks != 0)
            return;
        _logOwner?.Dispose();
        _logOwner = null;
        _owner?.Dispose();
        _owner = null;
    }

    private static string OwnedPath => _owner != null &&
        _owner.Name == CaptureSessionPath + ".lock"
        ? _owner.Name[..^5] : throw new IOException("Diagnostics profile changed.");

    internal enum DetailedCaptureTransition { Started, Resumed, Completed, Stopped }
    internal static event Action<DetailedCaptureTransition, int, long>? DetailedCaptureTransitioned;

    private readonly record struct LogEntry(string Json, bool Immediate);

    private static bool WriterAvailableUnderLock => _channel != null && _worker is { IsCompleted: false };
    internal static bool IsEnabled
    {
        get { lock (Gate) return WriterAvailableUnderLock; }
    }
    internal static bool HasEssentialConsent
    {
        get { lock (Gate) return _essentialLoggingEnabled; }
    }
    internal static bool IsEssentialLoggingEnabled
    {
        get { lock (Gate) return _essentialLoggingEnabled && WriterReadyUnderLock; }
    }
    internal static bool Activating => _activating != null;
    internal static bool RevocationPending
    {
        get { lock (Gate) return _revocationPending; }
    }
    private static bool WriterReadyUnderLock => WriterAvailableUnderLock &&
        _ready is { IsCompletedSuccessfully: true, Result: true };

    internal static string LogsFolder
    {
        get
        {
            string root = TrustedRoot(StorageRootOverride ??
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            string path = Path.Combine(root, "HBM Logs");
            CheckDirectory(path);
            if (_logOwner is { } lease && lease.Name != Path.Combine(path, ".hbm-capture.lock"))
                throw new IOException("Diagnostics folder changed.");
            return path;
        }
    }

    // An expired session ends even if Settings is closed; no new events can be detailed.
    internal static DateTimeOffset? DetailedCaptureEndsAtUtc
    {
        get
        {
            long until = Interlocked.Read(ref _detailedUntilUtcTicks);
            if (until == 0) return null;
            if (until <= DateTimeOffset.UtcNow.UtcTicks)
            {
                // The deadline can be observed while Settings is open, or by the
                // one-shot timer when the dialog has already closed. Complete once.
                CompleteDetailedCaptureIfDue(until);
                return null;
            }
            return new DateTimeOffset(until, TimeSpan.Zero);
        }
    }

    internal static bool IsDetailedCaptureActive
    {
        get { lock (Gate) return WriterReadyUnderLock && _detailedUntilUtcTicks > DateTimeOffset.UtcNow.UtcTicks; }
    }

    internal static Task<bool> StartDetailedCapture(int durationHours, bool allowTemporary = false)
    {
        if (durationHours is < 1 or > 24) return Task.FromResult(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return ActivateAsync(new CaptureSessionState
        {
            SchemaVersion = CaptureSessionSchemaVersion,
            SessionId = Random.Shared.NextInt64(1, long.MaxValue),
            ConsentVersion = ConsentVersion,
            DurationHours = durationHours,
            StartedUtcTicks = now.UtcTicks,
            DeadlineUtcTicks = now.AddHours(durationHours).UtcTicks
        }, resume: false, allowTemporary);
    }

    internal static CaptureSessionState? GetResumeCandidate()
    {
        lock (SessionGate)
        {
            if (InstallationGate.MonitorOnly || _clearing || _activating != null || _detailedUntilUtcTicks != 0 ||
                _revocationPending || !AcquireScope()) return null;
            try { return ReadCandidate(); }
            finally { ReleaseIfIdle(); }
        }
    }

    internal static Task<bool> TryResumeDetailedCapture(CaptureSessionState? candidate, bool confirmed) =>
        confirmed && candidate != null
            ? ActivateAsync(candidate, resume: true, allowTemporary: true)
            : Task.FromResult(false);

    private static async Task<bool> ActivateAsync(CaptureSessionState session, bool resume, bool allowTemporary)
    {
        Task<bool>? ready;
        lock (SessionGate)
        {
            lock (Gate)
            {
                if (InstallationGate.MonitorOnly || _clearing || _activating != null || _revocationPending || _detailedUntilUtcTicks != 0 ||
                    (!_essentialLoggingEnabled && !allowTemporary) ||
                    (_channel == null && _worker is { IsCompleted: false })) return false;
            }
            if (!AcquireScope(includeLogs: true)) return false;
            try
            {
                var current = ReadCandidate();
                if (ScopeUnavailable || _revocationPending || (resume ? current != session : !TrySaveCaptureSession(session)))
                    return false;
                _activating = session;
                lock (Gate) ready = StartWriterUnderLock() ? _ready : null;
            }
            finally { ReleaseIfIdle(); }
        }

        bool opened = ready != null && await WaitForWriterAsync(ready).ConfigureAwait(false);
        lock (SessionGate)
        {
            if (!ReferenceEquals(_activating, session)) return false;
            _activating = null;
            if (!opened || ReadCandidate() != session ||
                !BeginCapture(session, resume ? DetailedCaptureTransition.Resumed : DetailedCaptureTransition.Started))
            {
                lock (Gate)
                    if (!_essentialLoggingEnabled) RetireWriterUnderLock();
                RevokeSession();
                ReleaseIfIdle();
                return false;
            }
        }
        DispatchTransitions();
        return true;
    }

    private static bool BeginCapture(CaptureSessionState session, DetailedCaptureTransition transition)
    {
        lock (Gate)
        {
            long remaining = session.DeadlineUtcTicks - DateTimeOffset.UtcNow.UtcTicks;
            if (remaining <= 0 || !WriterReadyUnderLock || !IsValidCaptureSession(session, DateTimeOffset.UtcNow))
                return false;
            ScheduleDetailedDeadlineUnderLock(session.DeadlineUtcTicks);
            Interlocked.Exchange(ref _detailedUntilUtcTicks, session.DeadlineUtcTicks);
            _detailedDurationHours = session.DurationHours;
            object details = transition == DetailedCaptureTransition.Started
                ? new { session.DurationHours }
                : new { session.DurationHours, RemainingMinutes = Math.Max(1,
                    (int)Math.Ceiling(remaining / (double)TimeSpan.TicksPerMinute)) };
            RecordTransitionUnderLock(transition, session.DurationHours, details);
            return true;
        }
    }

    private static bool IsValidCaptureSession(CaptureSessionState session, DateTimeOffset now)
    {
        return session.SchemaVersion == CaptureSessionSchemaVersion && session.SessionId > 0 &&
            SupportedTerms(session, now) && session.DeadlineUtcTicks > now.UtcTicks;
    }

    private static bool SupportedTerms(CaptureSessionState session, DateTimeOffset now)
    {
        return session.ConsentVersion == ConsentVersion &&
            session.DurationHours is >= 1 and <= 24 &&
            session.StartedUtcTicks > 0 &&
            session.StartedUtcTicks <= now.UtcTicks && session.DeadlineUtcTicks > session.StartedUtcTicks &&
            session.DeadlineUtcTicks - session.StartedUtcTicks ==
                TimeSpan.FromHours(session.DurationHours).Ticks;
    }

    // A saved record never grants admission. Do not convert an old reader's authorization here.
    private static CaptureSessionState? ReadCandidate()
    {
        try
        {
            string path = OwnedPath;
            if (!IsMissing(path + ".tmp") ||
                (!IsMissing(path + ".revoked") && ProfileFile.Read(path + ".revoked", out _, 4096).Length != 0))
                throw new IOException("Ambiguous capture storage.");
            if (IsMissing(path))
            {
                if (!IsMissing(path + ".revoked")) RevokeSession();
                return null;
            }
            var session = ReadSession(path);
            if (session is not { SchemaVersion: CaptureSessionSchemaVersion, SessionId: > 0 } ||
                !SupportedTerms(session, DateTimeOffset.UtcNow))
                ScopeUnavailable = true;
            else if (!IsMissing(path + ".revoked") || !IsValidCaptureSession(session, DateTimeOffset.UtcNow))
                RevokeSession();
            else
                return session;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not verify detailed capture session: {ex.GetType().Name}");
            ScopeUnavailable = true;
        }
        return null;
    }

    // Offline operation only. No live profile, startup or installer entry point can grant this scope.
    internal static void ReconcileIsolatedLegacy()
    {
        using var transition = SerializeWrites();
        lock (SessionGate)
        {
            if (MonitorOnly || ApplicationRuntime.IsTestMode || StorageRootOverride is not string root ||
                Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
                !Guid.TryParseExact(Path.GetFileName(root), "N", out _) ||
                _owner != null || _clearing || _revocationPending || _activating != null ||
                _detailedUntilUtcTicks != 0 || _worker is { IsCompleted: false })
                throw new Blocked("No isolated transition scope");

            using var directory = ProfileFile.PinDirectory(root);
            string path = Path.Combine(root, CaptureSessionFileName);
            string marker = path + ".revoked";
            if (Directory.EnumerateFileSystemEntries(root, CaptureSessionFileName + ".*")
                .Any(p => p != path && p != marker && p != path + ".lock"))
                throw new Blocked("Ambiguous capture recovery files");

            // Deny reads before inventory through retirement. This cannot revoke a prior in-memory grant.
            using var source = ProfileFile.Open(path, delete: true, exclusive: true);
            VerifyClosed();
            var bytes = ProfileFile.Read(source, path, out var original, 4096);
            var legacy = DecodeSession(bytes);
            if (legacy is not { SchemaVersion: 1, SessionId: 0 } ||
                JsonDocumentHasIdentity(bytes) || !SupportedTerms(legacy, DateTimeOffset.UtcNow))
                throw new Blocked("Unverified legacy capture");
            bool revoked = !IsMissing(marker);
            using var markerFile = revoked ? ProfileFile.Open(marker) : null;
            if (markerFile != null && RandomAccess.GetLength(markerFile) != 0)
                throw new Blocked("Unverified revocation marker");

            using var lease = LockFile(path + ".lock");
            if (lease.Length != 0) throw new Blocked("Unexpected lease contents");
            bool eligible = !revoked && legacy.DeadlineUtcTicks > DateTimeOffset.UtcNow.UtcTicks;
            void Recheck()
            {
                VerifyClosed();
                if (Profile != root || IsMissing(marker) == revoked ||
                    (eligible && legacy.DeadlineUtcTicks <= DateTimeOffset.UtcNow.UtcTicks))
                    throw new Blocked("Legacy authorization changed");
            }

            if (!eligible)
            {
                Recheck();
                string recovery = path + "." + Guid.NewGuid().ToString("N") + ".bak";
                ProfileFile.RetireCapture(source, original, recovery);
                return;
            }

            var current = legacy with { SchemaVersion = CaptureSessionSchemaVersion,
                SessionId = Random.Shared.NextInt64(1, long.MaxValue) };
            ProfileFile.Publish(path, JsonSerializer.SerializeToUtf8Bytes(current), original, Recheck, legacyCapture: source);
            if (ReadSession(path) != current || !IsMissing(marker))
                throw new Blocked("Unconfirmed legacy transition");
            // This operation never starts a writer. Policy B still requires fresh, explicit consent.
        }

        static bool JsonDocumentHasIdentity(byte[] bytes)
        {
            using var json = JsonDocument.Parse(bytes);
            return json.RootElement.TryGetProperty(nameof(CaptureSessionState.SessionId), out _);
        }
    }

    // Live transitions still require an absent or positively identified current record.
    internal static bool CheckTransitionRecord(string profile)
    {
        _ = TrustedRoot(Path.GetDirectoryName(profile)!);
        CheckDirectory(profile);
        string path = Path.Combine(profile, CaptureSessionFileName);
        try
        {
            if (!IsMissing(path + ".tmp")) return false;
            if (!IsMissing(path + ".revoked") && ProfileFile.Read(path + ".revoked", out _, 4096).Length != 0)
                return false;
            return IsMissing(path) || ReadSession(path) is { SchemaVersion: CaptureSessionSchemaVersion, SessionId: > 0 } session &&
                SupportedTerms(session, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static CaptureSessionState? ReadSession(string path)
    {
        try { return DecodeSession(ProfileFile.Read(path, out _, 4096)); }
        catch (InvalidDataException) { return null; }
    }

    private static CaptureSessionState? DecodeSession(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<CaptureSessionState>(bytes, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
            });
        }
        catch (JsonException) { return null; }
    }

    private static bool TrySaveCaptureSession(CaptureSessionState session)
    {
        string? temporaryFile = null;
        try
        {
            string path = OwnedPath;
            if (!IsMissing(path + ".revoked")) return false;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryFile = temp;
                JsonSerializer.Serialize(file, session);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            temporaryFile = null;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not persist detailed capture session: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            if (temporaryFile != null)
                try { File.Delete(temporaryFile); } catch { }
        }
    }

    private static bool DeletePersistedCaptureSession(string path)
    {
        if (IsMissing(path)) return true;
        if (new FileInfo(path).LinkTarget != null) return false;
        try
        {
            File.Delete(path);
            if (IsMissing(path)) return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not clear detailed capture session: {ex.GetType().Name}");
        }
        try
        {
            // A handle may permit writing but deny delete/rename. Empty records cannot authorize.
            using var file = new FileStream(ProfileFile.Open(path, write: true), FileAccess.Write);
            file.SetLength(0);
            file.Flush(flushToDisk: true);
            return file.Length == 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not invalidate detailed capture session: {ex.GetType().Name}");
            return false;
        }
    }

    private static bool RevokeSession()
    {
        bool revoked = false;
        try
        {
            string path = OwnedPath;
            string marker = path + ".revoked";
            if (!IsMissing(path) && ReadSession(path) is not { SchemaVersion: CaptureSessionSchemaVersion, SessionId: > 0 })
                throw new IOException("Unverified record during capture revocation.");
            if (DeletePersistedCaptureSession(path))
            {
                if (!IsMissing(marker)) File.Delete(marker);
                revoked = IsMissing(marker);
            }
            else
            {
                if (IsMissing(marker))
                {
                    using var file = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Flush(flushToDisk: true);
                }
                // A marker protects updated readers only. Verify that 2.5.0 rejects the actual record.
                using var check = File.OpenRead(marker);
                revoked = check.Length == 0 && ReadSession(path) is { SchemaVersion: CaptureSessionSchemaVersion };
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not verify capture revocation: {ex.GetType().Name}");
        }
        lock (Gate) _revocationPending = !revoked;
        return revoked;
    }

    internal static bool StopDetailedCapture()
    {
        bool revoked;
        lock (SessionGate)
        {
            bool active = _detailedUntilUtcTicks != 0;
            if (!active && !_revocationPending && _activating == null) return false;
            _activating = null;
            lock (Gate)
            {
                if (active) EndCaptureUnderLock(DetailedCaptureTransition.Stopped);
                else if (!_essentialLoggingEnabled) RetireWriterUnderLock();
            }
            revoked = RevokeSession();
            if (active && revoked)
                lock (Gate) Transitions.Enqueue((DetailedCaptureTransition.Stopped, 0, _generation));
            ReleaseIfIdle();
        }
        DispatchTransitions();
        return revoked;
    }

    private static void ResetCaptureUnderLock()
    {
        Interlocked.Exchange(ref _detailedUntilUtcTicks, 0);
        _detailedDurationHours = 0;
        _detailedDeadlineTimer?.Dispose();
        _detailedDeadlineTimer = null;
    }

    private static void EndCaptureUnderLock(DetailedCaptureTransition transition)
    {
        int hours = transition == DetailedCaptureTransition.Completed ? _detailedDurationHours : 0;
        ResetCaptureUnderLock();
        RecordTransitionUnderLock(transition, hours, hours == 0 ? null : new { DurationHours = hours });
        if (!_essentialLoggingEnabled) RetireWriterUnderLock();
    }

    private static void ScheduleDetailedDeadlineUnderLock(long deadlineUtcTicks)
    {
        TimeSpan remaining = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond,
            deadlineUtcTicks - DateTimeOffset.UtcNow.UtcTicks));
        System.Threading.Timer timer = new(OnDetailedDeadlineReached, deadlineUtcTicks,
            remaining, Timeout.InfiniteTimeSpan);
        System.Threading.Timer? old = _detailedDeadlineTimer;
        _detailedDeadlineTimer = timer;
        old?.Dispose();
    }

    private static void OnDetailedDeadlineReached(object? state)
    {
        try
        {
            if (state is long deadlineUtcTicks) CompleteDetailedCaptureIfDue(deadlineUtcTicks);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Detailed diagnostics deadline notification failed: {ex.GetType().Name}");
        }
    }

    private static void CompleteDetailedCaptureIfDue(long expectedDeadlineUtcTicks)
    {
        lock (SessionGate)
        {
            lock (Gate)
            {
                if (_detailedUntilUtcTicks == 0 || _detailedUntilUtcTicks != expectedDeadlineUtcTicks)
                    return;
                if (DateTimeOffset.UtcNow.UtcTicks < expectedDeadlineUtcTicks)
                {
                    ScheduleDetailedDeadlineUnderLock(expectedDeadlineUtcTicks);
                    return;
                }
                EndCaptureUnderLock(DetailedCaptureTransition.Completed);
            }
            RevokeSession();
            ReleaseIfIdle();
        }
        DispatchTransitions();
    }

    // Only fixed lifecycle metadata can bypass ordinary event filtering after revocation.
    private static void RecordTransitionUnderLock(DetailedCaptureTransition transition, int hours, object? details)
    {
        if (_channel != null && WriterAvailableUnderLock)
            EnqueueUnderLock(_channel, Serialize("Diagnostics.DetailedCapture" + transition, details, true));
        _generation++;
        if (transition != DetailedCaptureTransition.Stopped)
            Transitions.Enqueue((transition, hours, _generation));
    }

    private static void DispatchTransitions()
    {
        lock (Gate)
        {
            if (_dispatching) return;
            _dispatching = true;
        }
        while (true)
        {
            (DetailedCaptureTransition Kind, int Hours, long Generation) next;
            lock (Gate)
            {
                if (!Transitions.TryDequeue(out next))
                {
                    _dispatching = false;
                    return;
                }
            }
            NotifyDetailedCaptureTransition(next.Kind, next.Hours, next.Generation);
        }
    }

    internal static bool IsCurrentTransition(DetailedCaptureTransition kind, long generation)
    {
        lock (Gate)
            return generation == _generation && (kind is DetailedCaptureTransition.Completed or
                DetailedCaptureTransition.Stopped || (WriterReadyUnderLock &&
                _detailedUntilUtcTicks > DateTimeOffset.UtcNow.UtcTicks));
    }

    private static void NotifyDetailedCaptureTransition(DetailedCaptureTransition transition,
        int durationHours, long generation)
    {
        try { DetailedCaptureTransitioned?.Invoke(transition, durationHours, generation); }
        catch (Exception ex)
        {
            // Notification failures must never affect diagnostics or HID monitoring.
            Debug.WriteLine($"Diagnostics toast dispatch unavailable: {ex.GetType().Name}");
        }
    }

    internal static void Start()
    {
        lock (Gate)
        {
            _essentialLoggingEnabled = true;
            StartWriterUnderLock();
        }
    }

    internal static void DisableEssentialLogging()
    {
        lock (SessionGate)
        lock (Gate)
        {
            _essentialLoggingEnabled = false;
            if (_detailedUntilUtcTicks == 0) RetireWriterUnderLock();
        }
    }

    private static bool StartWriterUnderLock()
    {
        if (_clearing) return false;
        if (_worker is { IsCompleted: false })
        {
            if (_channel == null) _restartAfterDrain = true;
            return _channel != null;
        }
        _restartAfterDrain = false;
        RetireWriterUnderLock();
        try
        {
            Channel<LogEntry> channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(4096)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });
            _channel = channel;
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ready = opened.Task;
            _worker = Task.Run(() => WriteLoopAsync(channel, opened));
            _ = _worker.ContinueWith(WriterCompleted, TaskScheduler.Default);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Local diagnostics unavailable: {ex.GetType().Name}");
            _channel = null;
            return false;
        }
    }

    private static Task? RetireWriterUnderLock()
    {
        _channel?.Writer.TryComplete();
        _channel = null;
        return _worker;
    }

    private static void WriterCompleted(Task worker)
    {
        if (worker.Exception is { } error)
            Debug.WriteLine($"Diagnostics writer failed: {error.GetBaseException().GetType().Name}");
        lock (Gate)
        {
            if (_worker != worker) return;
            RetireWriterUnderLock();
            _worker = null;
            // Only an explicit start or maintenance handoff can request a replacement.
            if (_restartAfterDrain) RestoreWriterUnderLock();
        }
    }

    private static void RestoreWriterUnderLock()
    {
        if (_essentialLoggingEnabled || _detailedUntilUtcTicks > DateTimeOffset.UtcNow.UtcTicks)
            StartWriterUnderLock();
    }

    private static bool IsEssentialEvent(string eventName)
    {
        return eventName is "UI.UnhandledException" or "Process.UnhandledException"
            or "Task.UnobservedException" or "Monitor.UnhandledCycleError"
            or "Diagnostics.EntriesDropped" or "Diagnostics.DetailedCaptureStopped"
            or "Diagnostics.DetailedCaptureStarted" or "Diagnostics.DetailedCaptureResumed"
            or "Diagnostics.DetailedCaptureCompleted"
            || (eventName.EndsWith("Failed", StringComparison.Ordinal) &&
                eventName is not "Monitor.BatteryQueryFailed");
    }

    internal sealed record HidOpenFailure(string Path, string Stage, int ErrorCode);

    private static bool ShouldRecordEssential(string eventName, ref object? details, out bool throttle)
    {
        throttle = false;
        if (!IsEssentialEvent(eventName)) return false;
        if (eventName == "HID.OpenFailed")
        {
            // Project before repeat suppression can wrap the original details in LastOccurrence.
            if (details is not HidOpenFailure { Stage: "WriteHandle" or "ReadHandle" } failure)
                return false;
            details = new { failure.Stage, failure.ErrorCode };
        }
        // Repeated exceptions and HID-open failures must not produce a new disk entry every cycle.
        if (eventName is "Diagnostics.DetailedCaptureStarted" or "Diagnostics.DetailedCaptureResumed"
            or "Diagnostics.DetailedCaptureStopped" or "Diagnostics.DetailedCaptureCompleted")
            return true;
        throttle = true;
        if (SuppressRepeat(eventName)) return false;
        if (EssentialRepeats.TryGetValue(eventName, out var previous) && previous.Suppressed > 0)
            details = new { LastOccurrence = details, SuppressedRepeats = previous.Suppressed };
        return true;
    }

    private static bool SuppressRepeat(string eventName)
    {
        if (!EssentialRepeats.TryGetValue(eventName, out var previous) ||
            DateTimeOffset.UtcNow - previous.LastWritten >= EssentialRepeatWindow) return false;
        EssentialRepeats[eventName] = (previous.LastWritten, previous.Suppressed + 1);
        return true;
    }

    internal static void Write(string eventName, object? details = null)
    {
        try
        {
            Channel<LogEntry> channel;
            System.Threading.Timer? session;
            bool detailed, throttle = false;
            lock (Gate)
            {
                if (_channel == null || !WriterAvailableUnderLock) return;
                channel = _channel;
                session = _detailedDeadlineTimer;
                detailed = WriterReadyUnderLock && _detailedUntilUtcTicks > DateTimeOffset.UtcNow.UtcTicks;
                if (!detailed && (!_essentialLoggingEnabled ||
                    !ShouldRecordEssential(eventName, ref details, out throttle))) return;
            }

            LogEntry entry = Serialize(eventName, details,
                immediate: !detailed || IsEssentialEvent(eventName));
            lock (Gate)
            {
                // Serialization can run user code. Commit only to the same writer and grant.
                if (_channel != channel || !WriterAvailableUnderLock) return;
                if (detailed
                    ? session != _detailedDeadlineTimer || _detailedUntilUtcTicks <= DateTimeOffset.UtcNow.UtcTicks
                    : !_essentialLoggingEnabled) return;
                // A concurrent producer may have committed this category while we serialized.
                if (throttle && SuppressRepeat(eventName)) return;
                if (EnqueueUnderLock(channel, entry, detailed ? _detailedUntilUtcTicks : long.MaxValue) && throttle)
                    EssentialRepeats[eventName] = (DateTimeOffset.UtcNow, 0);
            }
        }
        catch { /* Diagnostic recording must never interrupt HID or UI work. */ }
    }

    private static bool EnqueueUnderLock(Channel<LogEntry> channel, LogEntry entry, long until = long.MaxValue)
    {
        if (_droppedEntries > 0)
        {
            var notice = Serialize("Diagnostics.EntriesDropped",
                new { Count = _droppedEntries, Reason = "Queue capacity exceeded" }, immediate: true);
            if (until <= DateTimeOffset.UtcNow.UtcTicks) return false;
            if (channel.Writer.TryWrite(notice)) _droppedEntries = 0;
        }
        if (until <= DateTimeOffset.UtcNow.UtcTicks) return false;
        if (channel.Writer.TryWrite(entry)) return true;
        _droppedEntries++;
        return false;
    }

    private static LogEntry Serialize(string name, object? details, bool immediate) =>
        new(JsonSerializer.Serialize(new
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Event = name,
            Details = details
        }), immediate);

    internal static void WriteError(string eventName, Exception? ex)
    {
        if (IsEssentialEvent(eventName) ? IsEnabled : IsDetailedCaptureActive)
            Write(eventName, ex == null ? null : new { Exception = ex.GetType().Name, ex.HResult });
    }

    private static async Task WriteLoopAsync(Channel<LogEntry> channel, TaskCompletionSource<bool> opened)
    {
        ChannelReader<LogEntry> reader = channel.Reader;
        string stem = $"HBM-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        int part = 0;
        StreamWriter? writer = null;
        long size = 0;
        int buffered = 0;
        long firstPendingTick = 0;
        try
        {
            string folder = LogsFolder;
            Directory.CreateDirectory(folder);
            async Task<StreamWriter> OpenPart()
            {
                using var pinned = ProfileFile.PinDirectory(folder);
                string name = Path.Combine(folder, $"{stem}-{++part:D3}.jsonl");
                Stream stream = OpenLog(name);
                try { return new StreamWriter(stream, new UTF8Encoding(false), 32 * 1024); }
                catch
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            writer = await OpenPart().ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
            opened.TrySetResult(true);
            Prune(folder);
            while (true)
            {
                bool ready;
                if (buffered > 0)
                {
                    int remainingMs = Math.Max(1, (int)Math.Max(0,
                        FlushInterval.TotalMilliseconds - (Environment.TickCount64 - firstPendingTick)));
                    using CancellationTokenSource timeout = new(TimeSpan.FromMilliseconds(remainingMs));
                    try { ready = await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                    {
                        if (writer != null) await writer.FlushAsync().ConfigureAwait(false);
                        buffered = 0;
                        firstPendingTick = 0;
                        continue;
                    }
                }
                else
                    ready = await reader.WaitToReadAsync().ConfigureAwait(false);

                if (!ready) break;
                while (reader.TryRead(out LogEntry entry))
                {
                    int bytes = Encoding.UTF8.GetByteCount(entry.Json) + Environment.NewLine.Length;
                    if (writer == null || size + bytes > MaxFileBytes)
                    {
                        StreamWriter? previous = writer;
                        writer = null;
                        if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
                        writer = await OpenPart().ConfigureAwait(false);
                        size = 0;
                        buffered = 0;
                        firstPendingTick = 0;
                        Prune(folder);
                    }
                    await writer.WriteLineAsync(entry.Json).ConfigureAwait(false);
                    size += bytes;
                    if (buffered == 0) firstPendingTick = Environment.TickCount64;
                    buffered += bytes;
                    if (entry.Immediate || buffered >= FlushThresholdBytes ||
                        Environment.TickCount64 - firstPendingTick >= FlushInterval.TotalMilliseconds)
                    {
                        await writer.FlushAsync().ConfigureAwait(false);
                        buffered = 0;
                        firstPendingTick = 0;
                    }
                }
            }
        }
        catch
        {
            // Disposal may itself block or fail. Close admission before touching the stream again.
            lock (Gate)
                if (_channel == channel) RetireWriterUnderLock();
            opened.TrySetResult(false);
            throw;
        }
        finally
        {
            if (writer != null) await writer.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static (int Files, long Bytes) GetStorageUsage()
    {
        try
        {
            string folder = LogsFolder;
            if (IsMissing(folder)) return (0, 0);
            int count = 0;
            long bytes = 0;
            foreach (var file in LogFiles(folder))
            {
                if (++count > 4096) return (-2, 0); // Oversized, but explicit Clear can stream it.
                bytes = checked(bytes + file.Length);
            }
            return (count, bytes);
        }
        catch { return (-1, 0); }
    }

    /// <summary>Close the current writer before deleting only HBM JSONL files, then resume active mode.</summary>
    internal static async Task<(bool Deleted, bool Restored)> ClearLogsAsync()
    {
        Task? worker;
        string folder;
        lock (SessionGate)
        {
            if (InstallationGate.MonitorOnly || _clearing || _activating != null || !AcquireScope(includeLogs: true)) return default;
            try
            {
                _ = OwnedPath;
                folder = LogsFolder;
            }
            catch { ReleaseIfIdle(); return default; }
            lock (Gate)
            {
                _clearing = true;
                worker = RetireWriterUnderLock();
            }
        }
        bool success = false;
        Task<bool>? ready = null;
        try
        {
            if (worker != null) await worker.WaitAsync(DrainTimeout).ConfigureAwait(false);
            lock (Gate)
            {
                EssentialRepeats.Clear();
                _droppedEntries = 0;
            }
            success = await Task.Run(() => DeleteLogFiles(folder)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not clear diagnostic logs: {ex.GetType().Name}");
        }
        finally
        {
            lock (SessionGate)
            {
                lock (Gate)
                {
                    _clearing = false;
                    RestoreWriterUnderLock();
                    if (_essentialLoggingEnabled || _detailedUntilUtcTicks > DateTimeOffset.UtcNow.UtcTicks)
                        ready = WriterAvailableUnderLock ? _ready : Task.FromResult(false);
                }
                ReleaseIfIdle();
            }
        }
        return (success, ready == null || await WaitForWriterAsync(ready).ConfigureAwait(false));
    }

    internal static Task<bool> RetryWriterAsync()
    {
        lock (Gate)
        {
            if (_clearing || (!_essentialLoggingEnabled && _detailedUntilUtcTicks <= DateTimeOffset.UtcNow.UtcTicks)
                || !StartWriterUnderLock()) return Task.FromResult(false);
            return WaitForWriterAsync(_ready!);
        }
    }

    private static async Task<bool> WaitForWriterAsync(Task<bool> ready)
    {
        try
        {
            if (!await ready.WaitAsync(DrainTimeout).ConfigureAwait(false)) return false;
            lock (Gate) return _ready == ready && WriterReadyUnderLock;
        }
        catch (TimeoutException) { return false; }
    }

    private static IEnumerable<FileInfo> LogFiles(string folder)
    {
        CheckDirectory(folder, required: true);
        // Both historical PID-only stems and current PID + GUID stems are owned by HBM.
        return new DirectoryInfo(folder).EnumerateFiles("HBM-*.jsonl")
            .Where(file => (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                System.Text.RegularExpressions.Regex.IsMatch(file.Name,
                    @"^HBM-[0-9]{8}-[0-9]{6}-[0-9]+(?:-[a-fA-F0-9]{32})?-[0-9]{3,}\.jsonl$"));
    }

    private static bool DeleteLogFiles(string folder)
    {
        if (folder != LogsFolder) return false;
        if (IsMissing(folder)) return true;
        using var pin = ProfileFile.PinDirectory(folder);
        bool success = true;
        foreach (FileInfo file in LogFiles(folder))
        {
            try { ProfileFile.Delete(file.FullName, requireOwner: true); }
            catch { success = false; }
        }
        return success;
    }

    private static void Prune(string folder)
    {
        lock (SessionGate)
        {
            if (InstallationGate.MonitorOnly || _clearing || !AcquireScope(includeLogs: true)) return;
            _pruning = true;
        }
        try
        {
            if (folder != LogsFolder) return;
            using var pin = ProfileFile.PinDirectory(folder);
            DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
            // Stream expiry, keeping only the oldest candidates for size-based eviction.
            PriorityQueue<FileInfo, long> oldest = new();
            long total = 0;
            foreach (var file in LogFiles(folder))
            {
                if (file.LastWriteTimeUtc < cutoff)
                {
                    try { ProfileFile.Delete(file.FullName, requireOwner: true); continue; } catch { }
                }
                if (file.Length == 0) continue;
                total = checked(total + file.Length);
                oldest.Enqueue(file, -file.LastWriteTimeUtc.Ticks);
                if (oldest.Count > 4096) oldest.Dequeue();
            }
            if (total <= MaxDirectoryBytes) return;
            foreach (var (file, _) in oldest.UnorderedItems.OrderBy(x => x.Element.LastWriteTimeUtc))
            {
                if (total <= MaxDirectoryBytes) break;
                try { ProfileFile.Delete(file.FullName, requireOwner: true); total -= file.Length; } catch { }
            }
        }
        catch { /* Retention must never break monitoring. */ }
        finally
        {
            lock (SessionGate)
            {
                _pruning = false;
                ReleaseIfIdle();
            }
        }
    }

    internal static void Stop()
    {
        Task? worker;
        lock (SessionGate)
        {
            lock (Gate)
            {
                _essentialLoggingEnabled = false;
                _generation++;
                ResetCaptureUnderLock();
                worker = RetireWriterUnderLock();
            }
            if (_activating != null)
            {
                _activating = null;
                RevokeSession();
            }
            ReleaseIfIdle();
        }
        try { worker?.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }
}
