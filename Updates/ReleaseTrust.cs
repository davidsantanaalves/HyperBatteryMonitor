using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperXBatteryTray.Settings;

namespace HyperXBatteryTray.Updates;

// Pins and minimum sequences enter only with a trusted client. Removing a pin revokes it,
// including for previously cached releases. No key is accepted from GitHub or profile data.
internal sealed class ReleaseTrust(string[] publicKeys, long minimumSequence, long maxOfflineSeconds)
{
    // Recovery identifies the emergency channel, never a second routine update signer.
    internal static readonly ReleaseTrust Project = new(
        AppReleaseInfo.GetMetadata("HBMSigningSpki") is { Length: > 0 } pin ? [pin] : [], 1, 0);
    internal const int MaxBytes = 4096;
    internal const string StableFile = "update-stable.hbm", BetaFile = "update-beta.hbm";
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    private sealed record Manifest(int Schema, string Product, string Repository, string Tag, string Channel,
        string Name, long SizeBytes, string Sha256, long Sequence, long Issued, long Expires,
        long OfflineUntil, string? RollbackFrom);

    // Detached .hbm = 64-byte P1363 signature followed by the exact signed UTF-8 JSON.
    private Manifest Verify(byte[] proof)
    {
        if (proof.Length is <= 64 or > MaxBytes) throw new InvalidDataException("Invalid manifest size.");
        try
        {
            foreach (string pin in publicKeys)
            {
                using var key = ECDsa.Create();
                byte[] spki = Convert.FromBase64String(pin);
                key.ImportSubjectPublicKeyInfo(spki, out int used);
                if (used == spki.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value &&
                    key.VerifyData(proof.AsSpan(64), proof.AsSpan(0, 64), HashAlgorithmName.SHA256,
                        DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                    return JsonSerializer.Deserialize<Manifest>(proof.AsSpan(64), Strict)
                        ?? throw new InvalidDataException("Empty release manifest.");
            }
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException)
        {
            throw new InvalidDataException("Invalid release proof.", ex);
        }
        throw new InvalidDataException("Untrusted release signature.");
    }

    // Keep each release family's sequence outside the replaceable download metadata.
    private sealed record Receipt(long Sequence, long Checked, byte[] Proof, bool OfflineBlocked = false);
    private static byte[] Entropy(string file) =>
        System.Text.Encoding.UTF8.GetBytes("Hyper Battery Monitor/v1/" + Path.GetFileName(file));

    private static byte[] Protect(string file, Receipt receipt)
    {
        try
        {
            return ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(receipt), Entropy(file),
                DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex) { throw new InvalidDataException("Cannot protect receipt.", ex); }
    }

    private static Receipt ReadReceipt(string file, byte[] bytes)
    {
        try
        {
            byte[] data = ProtectedData.Unprotect(bytes, Entropy(file), DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Receipt>(data, Strict) is
                { Sequence: > 0, Checked: > 0, Proof.Length: > 64 and <= MaxBytes } receipt
                ? receipt : throw new InvalidDataException("Invalid receipt.");
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException)
        { throw new InvalidDataException("Invalid receipt.", ex); }
    }

    internal static void ValidateReceipt(string file, byte[] bytes) => ReadReceipt(file, bytes);

    internal static void BlockOffline(string path)
    {
        using var gate = InstallationGate.SerializeWrites();
        string directory = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
        using var pin = ProfileFile.PinDirectory(directory);
        string file = Path.Combine(directory, Path.GetFileName(path).Contains("-beta.", StringComparison.Ordinal)
            ? BetaFile : StableFile);
        if (InstallationGate.IsMissing(file)) return;
        var prior = ReadReceipt(file, ProfileFile.Read(file, out var revision, 8192));
        if (!prior.OfflineBlocked && !InstallationGate.MonitorOnly)
            ProfileFile.Publish(file, Protect(file, prior with { OfflineBlocked = true }),
                revision, () => InstallationGate.Verify(directory, startup: true));
    }

    internal void CheckOffer(AvailableRelease release, string installedVersion, UpdateChannel channel, byte[] proof)
    {
        var update = new DownloadedUpdate(release.Tag, release.Sha256, release.SizeBytes, DateTimeOffset.UtcNow, false, null);
        CheckBinding(UpdateStateStore.GetInstallerFileName(release.Version), update, installedVersion, channel,
            proof, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private Manifest CheckBinding(string path, DownloadedUpdate update, string installedVersion,
        UpdateChannel channel, byte[] proof, long now)
    {
        if (!ReleaseVersion.TryParse(installedVersion, out var installed) ||
            !ReleaseVersion.TryParse(update.Tag, out var target) ||
            !UpdateChannelPolicy.IsEligibleTarget(installed, target, channel))
            throw new InvalidDataException("Ineligible update.");
        var m = Verify(proof);
        if (m.Schema != 1 || m.Product != "Hyper Battery Monitor" || m.Repository != UpdateRepository.ReleaseDownloadPath ||
            m.Tag != update.Tag || m.Tag != "v" + target || m.Channel != (target.IsPrerelease ? "Beta" : "Stable") ||
            m.Name != UpdateStateStore.GetInstallerFileName(target) || m.Name != Path.GetFileName(path) ||
            m.SizeBytes != update.SizeBytes || m.SizeBytes is <= 0 or > UpdateDownloader.MaximumInstallerBytes ||
            m.Sha256 != update.Sha256 || m.Sha256.Length != 64 || !m.Sha256.All(Uri.IsHexDigit) ||
            m.Sequence < minimumSequence || m.Issued <= 0 || m.Issued > now || now >= m.Expires ||
            m.Expires > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
            (m.OfflineUntil != 0 && (m.OfflineUntil <= m.Issued || m.OfflineUntil > m.Expires)) ||
            (UpdateChannelPolicy.IsStableRollback(installed, target, channel) && m.RollbackFrom != "v" + installed))
            throw new InvalidDataException("Release binding or deadline mismatch.");
        return m;
    }

    internal VerifiedInstaller Authorize(string path, DownloadedUpdate update, string installedVersion,
        UpdateChannel channel, byte[]? onlineProof, long now)
    {
        if (!ReleaseVersion.TryParse(update.Tag, out var target)) throw new InvalidDataException("Invalid tag.");
        using var gate = InstallationGate.SerializeWrites();
        string directory = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
        using var pin = ProfileFile.PinDirectory(directory);
        string file = Path.Combine(directory, target.IsPrerelease ? BetaFile : StableFile);
        FileRevision? revision = null;
        var prior = InstallationGate.IsMissing(file) ? null :
            ReadReceipt(file, ProfileFile.Read(file, out revision, 8192));
        bool offline = onlineProof == null;
        byte[] proof = onlineProof ?? prior?.Proof ?? throw new InvalidDataException("No offline receipt.");
        var m = CheckBinding(path, update, installedVersion, channel, proof, now);
        if (prior != null && (now < prior.Checked || m.Sequence < prior.Sequence ||
            (m.Sequence == prior.Sequence && !proof.AsSpan(64).SequenceEqual(prior.Proof.AsSpan(64)))))
            throw new InvalidDataException("Release sequence mismatch.");

        if (offline)
        {
            if (prior == null || prior.OfflineBlocked || prior.Sequence != m.Sequence || prior.Checked < m.Issued ||
                now >= m.OfflineUntil || m.OfflineUntil - m.Issued > maxOfflineSeconds)
                throw new InvalidDataException("Offline authorization unavailable.");
        }
        else
        {
            var bytes = Protect(file, new Receipt(m.Sequence, now, proof));
            revision = ProfileFile.Publish(file, bytes, revision, () =>
            {
                if (InstallationGate.MonitorOnly) throw new IOException("Read-only profile.");
            });
        }
        return new VerifiedInstaller(path, update, file, revision!.Hash, now, offline ? m.OfflineUntil : m.Expires);
    }
}
