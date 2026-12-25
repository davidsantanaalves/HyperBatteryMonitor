using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace HyperXBatteryTray.Settings;

// A hash alone cannot distinguish a replacement by a different file with identical bytes.
internal sealed record FileRevision(string Path, uint Volume, ulong Id, long Creation, string Hash);

internal static class ProfileFile
{
    internal const int MaxBytes = 1024 * 1024;

    // Documents and TEMP may inherit permissions for other accounts. Protect at creation.
    internal static FileStream OpenPrivateLog(string path, bool append = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Missing log owner.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(user, FileSystemRights.FullControl, AccessControlType.Allow));
        var stream = append && !InstallationGate.IsMissing(path)
            ? new FileStream(Open(path, write: true), FileAccess.Write)
            : new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write,
                FileShare.Read, 4096, append ? FileOptions.None : FileOptions.Asynchronous, security);
        try
        {
            Identify(stream.SafeFileHandle, path);
            const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
            if (stream.GetAccessControl().GetSecurityDescriptorSddlForm(sections) !=
                security.GetSecurityDescriptorSddlForm(sections))
                throw new IOException("Unverified log permissions.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static SafeFileHandle PinDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || Path.GetFullPath(path) != path ||
            Path.GetPathRoot(path) == path || new DriveInfo(path).DriveType != DriveType.Fixed)
            throw new IOException("Invalid profile location.");
        for (DirectoryInfo? dir = new(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unverified profile directory.");
        return Open(path, directory: true);
    }

    // Deny rename while a directory or a source being copied is in use. Never follow a leaf link.
    internal static SafeFileHandle Open(string path, bool directory = false, bool delete = false, bool write = false,
        bool exclusive = false)
    {
        const uint readAttributes = 0x80, genericRead = 0x80000000, genericWrite = 0x40000000, deleteAccess = 0x10000;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFileW(path, (directory ? readAttributes : genericRead) |
            (delete ? deleteAccess : 0) | (write ? genericWrite : 0),
            directory ? FileShare.ReadWrite : exclusive ? FileShare.None : FileShare.Read, IntPtr.Zero, FileMode.Open,
            openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("Profile entry unavailable.", Marshal.GetHRForLastWin32Error());
        try
        {
            Identify(handle, path, directory);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static FileInformation Identify(SafeFileHandle handle, string path, bool directory = false)
    {
        StringBuilder final = new(32768);
        uint length = GetFinalPathNameByHandleW(handle, final, final.Capacity, 0);
        if (length == 0 || length >= final.Capacity ||
            !string.Equals(final.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
            !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) !=
                (directory ? FileAttributes.Directory : 0) || (!directory && info.Links != 1))
            throw new IOException("Unverified profile entry.");
        return info;
    }

    internal static byte[] Read(SafeFileHandle handle, string path, out FileRevision revision, int limit = MaxBytes)
    {
        long size = RandomAccess.GetLength(handle);
        if (size > limit) throw new InvalidDataException("Profile file exceeds the supported size.");
        byte[] bytes = new byte[size];
        for (int offset = 0; offset < bytes.Length;)
        {
            int n = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        if (size != RandomAccess.GetLength(handle)) throw new IOException("Profile size changed.");
        var info = Identify(handle, path);
        revision = new(path, info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.CreationHigh << 32) | info.CreationLow, Convert.ToHexString(SHA256.HashData(bytes)));
        return bytes;
    }

    internal static byte[] Read(string path, out FileRevision revision, int limit = MaxBytes)
    {
        using var file = Open(path);
        return Read(file, path, out revision, limit);
    }

    internal static void Delete(string path, bool requireOwner = false)
    {
        using var stream = new FileStream(Open(path, delete: true), FileAccess.Read);
        if (requireOwner)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!Equals(stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier)), identity.User))
                throw new IOException("Unexpected log owner.");
        }
        DeleteVerified(stream.SafeFileHandle, path);
    }

    internal static void DeleteVerified(SafeFileHandle file, string path)
    {
        Identify(file, path);
        int delete = 1;
        if (!SetFileInformationByHandle(file, 4 /* FileDispositionInfo */, ref delete, sizeof(int)))
            throw new IOException("Profile removal incomplete.", Marshal.GetHRForLastWin32Error());
    }

    // Rename the exclusive handle itself. Closing it to use File.Replace would admit an old reader.
    internal static void RetireCapture(SafeFileHandle file, FileRevision expected, string backup)
    {
        Read(file, expected.Path, out var current, 4096);
        if (current != expected) throw new IOException("Capture changed.");
        // FILE_RENAME_INFO: no replacement, null root, byte length, UTF-16 name.
        int lengthOffset = 2 * IntPtr.Size;
        int count = Encoding.Unicode.GetByteCount(backup);
        byte[] info = new byte[lengthOffset + sizeof(int) + count + sizeof(char)];
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), count);
        Encoding.Unicode.GetBytes(backup, info.AsSpan(lengthOffset + sizeof(int)));
        if (!SetFileInformationByHandle(file, 3, info, info.Length))
            throw new IOException("Capture backup failed.", Marshal.GetHRForLastWin32Error());
        Read(file, backup, out var moved, 4096);
        if (moved with { Path = expected.Path } != expected || !InstallationGate.IsMissing(expected.Path))
            throw new IOException("Capture backup unverified.");
    }

    // Keep interrupted stages and unexpected rollback copies. Never reuse an old temporary name.
    internal static FileRevision Publish(string path, byte[] bytes, FileRevision? expected,
        Action verify, bool migration = false, SafeFileHandle? legacyCapture = null)
    {
        string unique = path + "." + Guid.NewGuid().ToString("N");
        string stage = unique + (migration ? ".migration.tmp" : ".tmp");
        string backup = unique + ".bak";
        FileRevision staged;
        verify();
        using (var writer = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            writer.Write(bytes);
            writer.Flush(flushToDisk: true);
            if (!Read(writer.SafeFileHandle, stage, out staged).AsSpan().SequenceEqual(bytes))
                throw new IOException("Staged data mismatch.");
        }
        verify();
        Read(stage, out var ready);
        if (ready != staged) throw new IOException("Staged data changed.");
        if (legacyCapture != null)
        {
            RetireCapture(legacyCapture, expected!, backup);
            File.Move(stage, path); // Never overwrite a concurrent arrival or restore schema 1.
        }
        else if (expected == null)
            File.Move(stage, path);
        else
        {
            Read(path, out var current);
            if (current != expected || !InstallationGate.IsMissing(backup))
                throw new IOException("Profile changed. Reload before saving.");
            File.Replace(stage, path, backup);
        }

        using var published = Open(path);
        Read(published, path, out var result);
        if (result.Id != staged.Id || result.Volume != staged.Volume || result.Hash != staged.Hash)
            throw new IOException("Published data mismatch.");
        if (expected != null && legacyCapture == null)
        {
            using var previous = Open(backup, delete: true);
            Read(previous, backup, out var original);
            if (original with { Path = path } != expected)
                throw new IOException("Concurrent change preserved in backup.");
            DeleteVerified(previous, backup);
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, int size, uint flags);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] value, int size);
}
