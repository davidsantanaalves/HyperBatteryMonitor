using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HyperXBatteryTray.Updates;

internal static class UpdateContracts
{
    private sealed class Feed : HttpMessageHandler
    {
        internal HttpContent Body = new StringContent("[]");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage { Content = Body });
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    internal static async Task Run()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static object Create(string type, object arg) => Activator.CreateInstance(
            typeof(UpdateChannel).Assembly.GetType("HyperXBatteryTray.Updates." + type)!, flags, null, [arg], null)!;
        static async Task<object?> Query(object target, string method, params object[] args)
        {
            var task = (Task)target.GetType().GetMethod(method, flags)!.Invoke(target, args)!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task);
        }

        var settings = HyperXBatteryTray.Settings.AppSettings.CreateDefault();
        using var coordinator = (IDisposable)Create("UpdateCoordinator", settings);
        Type type = coordinator.GetType();
        var snapshot = type.GetProperty("Snapshot", flags)!.GetValue(coordinator)!;
        bool IsCurrent() => (bool)type.GetMethod("IsCurrent", flags)!.Invoke(coordinator, [snapshot])!;
        Check(!(bool)type.GetProperty("CanCheck", flags)!.GetValue(coordinator)! && !IsCurrent(),
            "blocked startup cannot check or authorize updates");
        // Simulate startup without running cleanup, timers or network requests.
        type.GetField("_started", flags)!.SetValue(coordinator, true);
        settings.UpdateChannel = UpdateChannel.Stable;
        Check(IsCurrent(), "current selection recognized");
        settings.UpdateChannel = UpdateChannel.Beta;
        Check(!IsCurrent(), "changed channel invalidates selection");
        settings.UpdateChannel = UpdateChannel.Stable;
        var copy = snapshot.GetType().GetMethod("<Clone>$", flags)!.Invoke(snapshot, null);
        type.GetField("_snapshot", flags)!.SetValue(coordinator, copy);
        Check(!IsCurrent(), "equal replacement snapshot invalidates consent");

        var feed = new Feed();
        using var client = new HttpClient(feed);
        var checker = Create("GitHubReleaseChecker", client);
        Task<object?> Find() => Query(checker, "FindUpdateAsync", "2.6.0-beta.1", UpdateChannel.Stable, CancellationToken.None);
        const string tag = "v2.5.0";
        const string file = "HyperBatteryMonitor-Setup-v2.5.0.exe";
        const string origin = "https://github.com/davidsantanaalves/HyperBatteryMonitor/releases/";
        byte[] bytes = [1, 2, 3];
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string Release(object size) => JsonSerializer.Serialize(new[] { new {
            draft = false, prerelease = false, tag_name = tag, html_url = origin + "tag/" + tag,
            assets = new[] { new { name = file, state = "uploaded", size, digest = "sha256:" + hash,
                browser_download_url = origin + "download/" + tag + "/" + file } }
        }});
        feed.Body = new StringContent(Release("3"));
        Check(await Find() is null, "reject string asset size");
        feed.Body = new StringContent(Release(3));
        object? offer = await Find();
        Check(offer is not null, "offer older Stable to Beta");
        feed.Body = new StreamContent(new MemoryStream(new byte[8 * 1024 * 1024 + 1]));
        try { await Find(); throw new InvalidOperationException("oversized response"); }
        catch (InvalidDataException) { Console.WriteLine("PASS reject oversized feed"); }

        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = Create("UpdateStateStore", root.FullName);
            string dir = root.CreateSubdirectory("Updates").FullName;
            string marker = Path.Combine(dir, "install-result.txt");
            bool Failed() => (bool)store.GetType().GetMethod("HasInstallationFailure", flags)!.Invoke(store, null)!;
            File.WriteAllText(marker, "failed");
            bool recognized = Failed();
            File.WriteAllText(marker, "failed".PadRight(33));
            Check(recognized && !Failed(), "bounded installation failure marker");
            string installer = Path.Combine(dir, file);
            File.WriteAllBytes(installer, bytes);
            File.WriteAllText(Path.Combine(dir, "downloaded-update.json"), JsonSerializer.Serialize(new {
                Tag = tag, Sha256 = hash, SizeBytes = bytes.Length, DownloadedAtUtc = DateTimeOffset.UtcNow
            }));
            Task<object?> Cached() => Query(store, "GetEligibleAsync", "2.6.0-beta.1", UpdateChannel.Stable, CancellationToken.None);
            Check(await Cached() is not null, "retain verified Stable rollback");
            string metadata = Path.Combine(dir, "downloaded-update.json");
            string saved = File.ReadAllText(metadata);
            File.WriteAllText(metadata, saved.PadRight(16385));
            Check(await Cached() is null && File.Exists(installer) && new FileInfo(metadata).Length == 16385,
                "oversized cache metadata cannot authorize or discard a download");
            File.WriteAllText(metadata, saved);
            var cached = await Cached();
            var trust = type.Assembly.GetType("HyperXBatteryTray.Updates.ReleaseTrust", true)!;
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string Pin(ECDsa k) => Convert.ToBase64String(k.ExportSubjectPublicKeyInfo());
            object Policy(string[] keys, long floor = 10, long window = 120) =>
                Activator.CreateInstance(trust, flags, null, [keys, floor, window], null)!;
            var active = Policy([Pin(key)]);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            const string beta = "2.6.0-beta.1";
            byte[] Proof(ECDsa signer, long seq = 10, string? rollback = "v" + beta,
                string channel = "Stable", long? until = null, string? replace = null)
            {
                string json = JsonSerializer.Serialize(new {
                    Schema = 1, Product = "Hyper Battery Monitor",
                    Repository = "/davidsantanaalves/HyperBatteryMonitor/releases/download/",
                    Tag = tag, Channel = channel, Name = file, SizeBytes = bytes.Length, Sha256 = hash,
                    Sequence = seq, Issued = now - 10, Expires = now + 180, OfflineUntil = until ?? now + 60, RollbackFrom = rollback
                });
                if (replace != null) json = json.Replace(replace, "wrong", StringComparison.Ordinal);
                byte[] body = System.Text.Encoding.UTF8.GetBytes(json);
                return [.. signer.SignData(body, HashAlgorithmName.SHA256), .. body];
            }
            bool Accept(object policy, byte[]? proof, long? clock = null, string version = beta)
            {
                try
                {
                    return trust.GetMethod("Authorize", flags)!.Invoke(policy,
                        [installer, cached, version, UpdateChannel.Stable, proof, clock ?? now]) != null;
                }
                catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { return false; }
            }
            byte[] valid = Proof(key);
            byte[] altered = (byte[])valid.Clone();
            altered[0] ^= 1;
            feed.Body = new ByteArrayContent(valid);
            var fetched = (byte[])(await Query(checker, "FetchProofAsync", offer!, CancellationToken.None))!;
            Check(fetched.SequenceEqual(valid) && !Accept(active, null) && !Accept(Policy([]), valid) &&
                !Accept(active, altered) && !Accept(active, Proof(next)), "detached proof requires independent pin");
            Check(!Accept(active, Proof(key, rollback: null)) && !Accept(active, valid, version: "2.6.0-beta.2") &&
                !Accept(active, valid, version: "2.6.0"), "only exact signed Beta rollback is eligible");
            Check(!Accept(active, Proof(key, channel: "Beta")) &&
                new[] { "Hyper Battery Monitor", "HyperBatteryMonitor/releases", tag, file, hash, "\"SizeBytes\":3" }
                    .All(field => !Accept(active, Proof(key, replace: field))), "bind product repository tag name channel size and digest");
            Check(!Accept(active, valid, now - 11) && !Accept(active, valid, now + 180) &&
                !Accept(Policy([Pin(key)], 11), valid) && Accept(active, valid), "signed UTC interval and client sequence floor");
            Check(Accept(active, null, now + 1) && !Accept(active, null, now + 60) &&
                !Accept(active, null, now - 1) && !Accept(Policy([Pin(key)], window: 0), null),
                "offline requires signed deadline, local ceiling and monotonic clock");
            trust.GetMethod("BlockOffline", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [installer]);
            Check(!Accept(active, null) && Accept(active, valid), "online withdrawal blocks offline reuse until revalidated");
            Check(!Accept(active, Proof(key, until: now + 50)) && Accept(active, Proof(key)) &&
                Accept(Policy([Pin(key), Pin(next)]), Proof(next, 11)) && !Accept(active, valid) &&
                !Accept(active, null) && Accept(Policy([Pin(next)]), null) &&
                !Accept(Policy([Pin(next)]), Proof(key, 12)), "reject equivocation replay and revoked key after rotation");
            string receipt = Path.Combine(root.FullName, "update-stable.hbm");
            var downloader = Activator.CreateInstance(type.Assembly.GetType("HyperXBatteryTray.Updates.UpdateDownloader")!,
                flags, null, [store, client], null)!;
            File.Move(metadata, metadata + ".backup");
            File.WriteAllText(installer, "keep");
            var previous = File.ReadAllBytes(receipt);
            feed.Body = new ByteArrayContent(bytes);
            try
            {
                await Query(downloader, "DownloadAsync", offer!, active, beta, UpdateChannel.Stable, valid,
                    null!, CancellationToken.None);
                throw new InvalidOperationException("Signed replay replaced cache.");
            }
            catch (InvalidDataException)
            {
                Check(File.ReadAllText(installer) == "keep" && previous.SequenceEqual(File.ReadAllBytes(receipt)) &&
                    !File.Exists(metadata) && !Directory.EnumerateFiles(dir, "*.download").Any(),
                    "reject stale signed transfer before cache replacement");
            }
            feed.Body = new ByteArrayContent(bytes);
            Check(await Query(downloader, "DownloadAsync", offer!, Policy([Pin(next)]), beta, UpdateChannel.Stable,
                Proof(next, 12), null!, CancellationToken.None) != null && await Cached() != null,
                "fresh signed transfer commits a verified cache");
            File.WriteAllText(receipt, "{}");
            Check(!Accept(active, null) && !Accept(active, Proof(key, 12)) && File.ReadAllText(receipt) == "{}",
                "preserve malformed receipt without resetting sequence");
            File.WriteAllBytes(installer, [3, 2, 1]);
            Check(await Cached() is null && !File.Exists(installer), "discard tampered rollback");
        }
        finally { root.Delete(true); }
    }
}
