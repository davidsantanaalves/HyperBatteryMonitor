using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using HyperXBatteryTray.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace HyperXBatteryTray;

// Only serializes transitions in cooperating clients. Older apphosts ignore this mutex.
internal sealed class InstallationGate : IDisposable
{
    internal sealed class Blocked(string reason) : IOException(reason);
    private const string Transition = @"Global\HBM_8D7E0A6C9D5B4F0B9C3E5F5E9C2A1B71_Transition";
    private static readonly string[] Names = ["Hyper Battery Monitor", "HyperBatteryMonitor",
        "HyperX Battery Monitor", "HyperXBatteryMonitor", "HyperXBatteryTray"];
    private static Func<IEnumerable<(int Id, string Name)>> Find = Snapshot;
    private readonly Mutex mutex;
    private bool held;

    private InstallationGate()
    {
        mutex = new Mutex(false, Transition);
    }

    // Only the first application entry may choose a read-only session. Never relax a migration check.
    internal static bool MonitorOnly { get; private set; }

    internal static InstallationGate Enter(string profile, bool startup = false, bool monitoring = false)
    {
        var gate = SerializeWrites();
        try
        {
            if (monitoring) MonitorOnly = !InspectProfile(profile, startup: true);
            else Verify(profile, startup);
            return gate;
        }
        catch (Exception ex)
        {
            gate.Dispose();
            throw ex as Blocked ?? new Blocked("Transition unavailable");
        }
    }

    // Serialization for current writers only. Process closure still requires independent verification.
    internal static InstallationGate SerializeWrites()
    {
        InstallationGate? gate = null;
        try
        {
            gate = new();
            Acquire(gate.mutex);
            gate.held = true;
            return gate;
        }
        catch (Exception ex)
        {
            gate?.Dispose();
            throw ex as Blocked ?? new Blocked("Transition unavailable");
        }
    }

    private static void Acquire(Mutex mutex)
    {
        try
        {
            if (!mutex.WaitOne(500)) throw new Blocked("Transition busy");
        }
        catch (AbandonedMutexException)
        {
            mutex.ReleaseMutex();
            throw new Blocked("Transition abandoned");
        }
    }

    public void Dispose()
    {
        Release();
        mutex.Dispose();
    }

    internal void Release()
    {
        if (held) mutex.ReleaseMutex();
        held = false;
    }

    internal static void Verify(string profile, bool startup = false)
    {
        if (!InspectProfile(profile, startup))
            throw new Blocked("Legacy or unverifiable capture record");
    }

    internal static void VerifyMonitoring(string profile)
    {
        if (!InspectProfile(profile, startup: true) && !MonitorOnly)
            throw new Blocked("Capture record changed during startup");
    }

    // File.Exists also returns false on access errors.
    internal static bool IsMissing(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static bool InspectProfile(string profile, bool startup)
    {
        return Inspect(() =>
        {
            InspectProcesses(startup);
            return BetaDiagnostics.CheckTransitionRecord(profile);
        });
    }

    internal static void VerifyClosed() => Inspect(() => { InspectProcesses(startup: false); return true; });

    // Direct maintenance must meet the same desktop and token constraints as Setup.
    internal static void VerifyMaintenanceUser()
    {
        if (GetWindowThreadProcessId(GetShellWindow(), out int pid) == 0 || pid <= 0)
            throw new Blocked("No interactive shell");
        using var shell = OpenProcess(0x101000, false, pid);
        using var self = WindowsIdentity.GetCurrent();
        if (shell.IsInvalid || !OpenProcessToken(shell, 8, out var token))
            throw new Blocked("Unverified desktop");
        using (token)
        using (var desktop = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (!GetTokenInformation(self.AccessToken, 20, out int elevated, 4, out int length) || length != 4 ||
                !GetTokenInformation(self.AccessToken, 12, out int session, 4, out length) || length != 4 ||
                !GetTokenInformation(token, 12, out int other, 4, out length) || length != 4 ||
                !MatchesDesktop(self.User?.Value, session, elevated, desktop.User?.Value, other) ||
                WaitForSingleObject(shell, 0) != 258)
                throw new Blocked("Unverified maintenance account");
        }
    }

    private static bool MatchesDesktop(string? user, int session, int elevated, string? desktop, int other) =>
        elevated == 0 && session > 0 && session == other && !string.IsNullOrEmpty(user) && user == desktop;

    private static bool Inspect(Func<bool> check)
    {
        try
        {
            // Timeout never grants permission. The worker has no mutation or process-control path.
            return Task.Run(check).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            throw ex as Blocked ?? new Blocked(ex is TimeoutException ? "Inventory timed out" : "Verification unavailable");
        }
    }

    private static void InspectProcesses(bool startup)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new Blocked("Missing user");
        long snapshot = DateTime.UtcNow.ToFileTimeUtc();
        foreach (var (pid, name) in Find())
            if (pid != Environment.ProcessId) Inspect(pid, name, sid, snapshot, startup);
    }

    // A single Toolhelp name inventory. Only open matching hosts, without enabling debug privileges.
    private static IEnumerable<(int, string)> Snapshot()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        ProcessEntry entry = new() { Size = Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref entry))
            throw new Blocked("Cannot enumerate processes");
        do
        {
            string name = Path.GetFileNameWithoutExtension(entry.Image);
            if (Known(name) && entry.Image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                yield return (entry.Id, name);
        } while (Process32NextW(snapshot, ref entry));
        if (Marshal.GetLastPInvokeError() != 18) throw new Blocked("Incomplete process inventory");
    }

    private static void Inspect(int pid, string name, string sid, long snapshot, bool startup)
    {
        using var handle = OpenProcess(0x101000, false, pid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid || !GetProcessTimes(handle, out long created, out _, out _, out _) ||
            !PredatesSnapshot(created, snapshot) || !OpenProcessToken(handle, 8, out var token))
            throw new Blocked("Unverified process");
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (!GetTokenInformation(token, 12, out int session, 4, out int size) || size != 4 ||
                owner.User == null)
                throw new Blocked("Unknown scope");
            string path = ImagePath(handle, 0);
            if (!string.Equals(Path.GetFileName(path), name + ".exe", StringComparison.OrdinalIgnoreCase))
                throw new Blocked("Image changed");
            using var image = Pin(path, created);
            StringBuilder final = new(32768);
            uint length = GetFinalPathNameByHandle(image.SafeFileHandle, final, final.Capacity, 2);
            if (length == 0 || length >= final.Capacity || final.ToString() != ImagePath(handle, 1))
                throw new Blocked("Unresolved image");
            var info = FileVersionInfo.GetVersionInfo(path);
            bool sameDirectory = string.Equals(Path.GetDirectoryName(path),
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);
            bool product = Known(info.ProductName);
            bool original = Known(Path.GetFileNameWithoutExtension(info.OriginalFilename));
            if (string.IsNullOrWhiteSpace(info.ProductName) || string.IsNullOrWhiteSpace(info.OriginalFilename) ||
                product != original || (!product && sameDirectory))
                throw new Blocked("Unknown image");
            if (product)
            {
                // Different SIDs alone cannot disprove shared files or redirected Documents.
                RequireScope(sid, owner.User.Value, session, startup,
                    () => IsCurrentPeer(pid, created, session, path, image));
            }
            if (WaitForSingleObject(handle, 0) != 258 || ImagePath(handle, 0) != path)
                throw new Blocked("Inventory changed");
        }
    }

    private static bool PredatesSnapshot(long created, long snapshot) => created > 0 && created <= snapshot;

    private static void RequireScope(string sid, string owner, int session, bool startup, Func<bool> current)
    {
        if (sid != owner || session < 0) throw new Blocked("Unresolved shared scope");
        if (!startup || !current()) throw new Blocked("Exit HBM from the tray in all affected sessions");
    }

    private static bool Known(string? name) => Names.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static FileStream Pin(string path, long created)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || Path.GetFullPath(path) != path ||
            new DriveInfo(path).DriveType != DriveType.Fixed)
            throw new Blocked("Untrusted path");
        for (FileSystemInfo? item = new FileInfo(path); item != null;
             item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new Blocked("Unexpected link");
        var stream = File.OpenRead(path);
        try
        {
            if (File.GetLastWriteTimeUtc(stream.SafeFileHandle).ToFileTimeUtc() > created ||
                File.GetCreationTimeUtc(stream.SafeFileHandle).ToFileTimeUtc() > created)
                throw new Blocked("Image replaced");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static string PeerName(int pid, long created, int session) =>
        FormattableString.Invariant($@"{Transition}_{session}_{pid}_{created}");

    internal static Mutex RegisterStartup()
    {
        int pid = Environment.ProcessId;
        using var self = OpenProcess(0x1000, false, pid);
        if (self.IsInvalid || !GetProcessTimes(self, out long created, out _, out _, out _) ||
            !ProcessIdToSessionId(pid, out int session)) throw new Blocked("Unknown startup identity");
        return new Mutex(false, PeerName(pid, created, session));
    }

    private static bool IsCurrentPeer(int pid, long created, int session, string path, FileStream image)
    {
        if (!Mutex.TryOpenExisting(PeerName(pid, created, session), out var signal)) return false;
        using (signal)
        using (var self = File.OpenRead(Environment.ProcessPath!))
        using (var library = Pin(Path.ChangeExtension(path, ".dll"), created))
        using (var current = File.OpenRead(typeof(InstallationGate).Assembly.Location))
            return image.Length == self.Length && library.Length == current.Length &&
                SHA256.HashData(image).AsSpan().SequenceEqual(SHA256.HashData(self)) &&
                SHA256.HashData(library).AsSpan().SequenceEqual(SHA256.HashData(current));
    }

    private static string ImagePath(SafeProcessHandle handle, uint flags)
    {
        StringBuilder text = new(32768);
        int length = text.Capacity;
        if (!QueryFullProcessImageName(handle, flags, text, ref length) || length == 0)
            throw new Blocked("Unknown process image");
        return text.ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal int Size, Usage, Id;
        internal nuint Heap;
        internal int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Image;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int size, uint flags);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, int timeout);
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int session, int size, out int returned);
}
