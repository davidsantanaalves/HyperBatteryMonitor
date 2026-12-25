using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HyperXBatteryTray;
using HyperXBatteryTray.Devices;
using HyperXBatteryTray.Monitoring;
using HyperXBatteryTray.Notifications;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Updates;

internal static class Program
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static FieldInfo Field(object target, string name)
    {
        for (Type? type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetField(name, Instance) is { } field) return field;
        throw new InvalidOperationException("Missing field " + name);
    }
    private static object? Get(object target, string name) => Field(target, name).GetValue(target);
    internal static void Set(object target, string name, object? value) => Field(target, name).SetValue(target, value);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--monitor-contracts"])
        {
            MonitoringContracts();
            return;
        }
        if (args is ["--recovery-contracts"])
        {
            Environment.ExitCode = UserDataContracts.RunRecovery();
            return;
        }
        if (args is ["--confirm-recovery", string fixture, string deadline])
        {
            Environment.ExitCode = UserDataContracts.ConfirmInFreshProcess(fixture, long.Parse(deadline));
            return;
        }
        if (args is ["--installation-gate"])
        {
            Environment.ExitCode = UserDataContracts.RunGate();
            return;
        }
        if (args is ["--gate-pair"])
        {
            Environment.ExitCode = UserDataContracts.CheckPair();
            return;
        }
        if (args is ["--gate-cooperator"])
        {
            UserDataContracts.CooperativePeer();
            return;
        }
        if (args is ["--user-data-peer"])
        {
            UserDataContracts.RunPeer();
            return;
        }
        if (args is ["--user-data-contracts"])
        {
            Environment.ExitCode = UserDataContracts.Run();
            return;
        }
        if (args is ["--diagnostics-peer", string id, string mode])
        {
            HidDiagnosticsContracts.RunPeer(id, mode);
            return;
        }
        if (args is ["--update-contracts"])
        {
            UpdateContracts.Run().GetAwaiter().GetResult();
            return;
        }
        // Use real receiver capability and UI code. Only receiver state is
        // scripted: no HID opens, no windows shown, no preferences saved.
        var assembly = typeof(CloudStingerCoreWirelessDevice).Assembly;
        Catalogs(assembly);
        MaintenanceLog(assembly);
        Type trayType = assembly.GetType("HyperXBatteryTray.TrayContextMenuForm")!;
        int cases = 0;
        foreach (string definitionName in new[] { "DeviceDefinition", "PlayStationDefinition", "DtsDefinition" })
        foreach (string state in new[] { "disconnected", "unverified", "unknown", "open", "muted" })
        {
            var definition = (HyperXDeviceDefinition)typeof(CloudStingerCoreWirelessDevice)
                .GetField(definitionName, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            using var driver = (CloudStingerCoreWirelessDevice)Activator.CreateInstance(typeof(CloudStingerCoreWirelessDevice),
                Instance, null, [definition], null)!;
            using var receiver = HyperXDeviceManager.CreateDevice("HyperX Cloud Stinger Core Wireless + 7.1")!;
            bool verified = state is "unknown" or "open" or "muted";
            if (state != "disconnected")
            {
                Set(driver, "_isConnected", true);
                Set(driver, "_battery", 80);
                Set(driver, "_isMicrophoneMuteStateKnown", state is "open" or "muted");
                Set(driver, "_isMicrophoneMuted", state == "muted");
                Set(receiver, "_active", driver);
            }
            Set(receiver, "_verified", verified);
            bool supported = definitionName == "DtsDefinition" && verified;
            Check(receiver.SupportsMicrophoneMuteMonitoring == supported, "receiver capability");
            var settings = new AppSettings { SelectedDevice = receiver.Name, Language = AppLanguage.English, Theme = AppTheme.Dark };
            Check(!HyperXDeviceManager.SupportsMicrophoneMuteMonitoring(settings.SelectedDevice), "static family capability");
            Check(HyperXDeviceManager.SupportsMicrophoneMuteMonitoring(settings.SelectedDevice, receiver) == supported, "UI capability");
            using var form = new SettingsForm(OfflineProfile(settings), receiver);
            using var tray = (Form)Activator.CreateInstance(trayType, Instance, null,
                [settings, receiver, false, null, AppTheme.Dark,
                    new Action<object?, EventArgs>((_, _) => { }), new Action<object?, EventArgs>((_, _) => { })], null)!;
            bool muteAsset = supported && state == "muted";
            object settingsGlyph = Get(form, "_sidebarMicrophoneSummaryGlyph")!;
            object trayGlyph = Get(tray, "_microphoneSummaryGlyph")!;
            string expectedIcon = muteAsset ? "mute" : "mic";
            Check(Equals(settingsGlyph.GetType().GetProperty("IconKey")!.GetValue(settingsGlyph), expectedIcon), "Settings icon");
            Check(Equals(trayGlyph.GetType().GetProperty("IconKey")!.GetValue(trayGlyph), expectedIcon), "tray icon");
            object capabilityIcon = Get(form, "_microphoneCapabilityIcon")!;
            Check(Equals(capabilityIcon.GetType().GetProperty("IconKey")!.GetValue(capabilityIcon),
                supported ? "supported" : "unsupported"), "Settings capability badge");
            string expected = Localization.Get(supported && state == "muted" ? "MicrophoneMuted"
                : supported && state == "open" ? "MicrophoneOpen" : "SidebarWaiting", settings.Language);
            Check(((Label)Get(form, "_sidebarMicrophoneLabel")!).Text == expected, "Settings microphone text");
            Check(((Label)Get(tray, "_microphoneText")!).Text == expected, "tray microphone text");
            trayType.GetMethod("ApplyTheme")!.Invoke(tray, [false]);
            Check(Equals(trayGlyph.GetType().GetProperty("IconKey")!.GetValue(trayGlyph), expectedIcon), "theme change reverted icon");
            Console.WriteLine($"PASS {definition.Name}: {state}, supported={supported}, icon={(muteAsset ? "mute" : "mic")}, text={expected}");
            cases++;
        }
        Console.WriteLine($"All {cases} original UI cases passed.");
        ColdTrayStartsMuteBlink();
        Console.WriteLine("PASS verified DTS starts mute-only tray blink and respects preferences");
        NotificationsRefreshesMuteCapability();
        Console.WriteLine("PASS Notifications refreshes in place and preserves mute preferences");
        Console.WriteLine($"All {cases + 2} UI cases passed.");
        TrayFrames();
        PageOwnership();
        VisualApply();
        EndpointSnapshot();
        MonitoringContracts();
        Beta4Contracts.Run();
        HidDiagnosticsContracts.Run();
    }

    private static void Catalogs(Assembly assembly)
    {
        var languages = Localization.SupportedLanguages;
        Check(languages.SequenceEqual(Enum.GetValues<AppLanguage>()) && languages.Count == 11, "supported locales");
        int count = 0;
        foreach (var language in languages.Reverse())
        {
            string file = language switch
            {
                AppLanguage.English => "en-US", AppLanguage.PortugueseBrazil => "pt-BR", AppLanguage.Spanish => "es",
                AppLanguage.Ukrainian => "uk-UA", AppLanguage.German => "de-DE", AppLanguage.French => "fr-FR",
                AppLanguage.Polish => "pl-PL", AppLanguage.Russian => "ru-RU", AppLanguage.ChineseSimplified => "zh-CN",
                AppLanguage.Japanese => "ja-JP", AppLanguage.Korean => "ko-KR", _ => throw new InvalidOperationException()
            };
            using var stream = assembly.GetManifestResourceStream($"HyperXBatteryTray.Languages.{file}.json")!;
            using var json = System.Text.Json.JsonDocument.Parse(stream);
            int keys = json.RootElement.EnumerateObject().Count();
            Check(keys > 0 && (count == 0 || count == keys), "catalog key count");
            count = keys;
            foreach (var item in json.RootElement.EnumerateObject())
                Check(Localization.Get(item.Name, language) == item.Value.GetString(), file + "/" + item.Name);
            string display = Localization.LanguageDisplay(language);
            Check(display.Length > 0 && Localization.LanguageAt(Localization.LanguageIndex(language)) == language,
                "language selector");
            Check(Localization.Get("Missing.Key", language) == "Missing.Key", "unknown key");
        }
        Check(Localization.Get("Device", (AppLanguage)(-1)) == Localization.Get("Device", AppLanguage.English),
            "unknown language");
        Console.WriteLine("PASS all locale catalogs, language switching and fallback");
    }

    private static void MaintenanceLog(Assembly assembly)
    {
        var root = Directory.CreateTempSubdirectory();
        string? tmp = Environment.GetEnvironmentVariable("TMP");
        string? temp = Environment.GetEnvironmentVariable("TEMP");
        try
        {
            Environment.SetEnvironmentVariable("TMP", root.FullName);
            Environment.SetEnvironmentVariable("TEMP", root.FullName);
            Check(Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == root.FullName, "isolated TEMP");
            var write = assembly.GetType("HyperXBatteryTray.Program")!.GetMethod("WriteMaintenanceLog",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            var error = new IOException("PRIVATE", new Exception("SECRET"));
            write.Invoke(null, ["Synthetic", error]);
            write.Invoke(null, ["Second", null]);
            string text = File.ReadAllText(Path.Combine(root.FullName, "HBM-Maintenance.log"));
            Check(text.Contains($"Synthetic (IOException, 0x{error.HResult:X8})") && text.Contains("Second") &&
                !text.Contains("PRIVATE") && !text.Contains("SECRET"), "maintenance privacy");
            Console.WriteLine("PASS isolated maintenance log omits exception text and retains codes");
            var file = new FileInfo(Path.Combine(root.FullName, "HBM-Maintenance.log"));
            var acl = file.GetAccessControl();
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            Check(acl.AreAccessRulesProtected && Equals(acl.GetOwner(typeof(System.Security.Principal.SecurityIdentifier)),
                identity.User), "private log owner");
            acl.SetAccessRuleProtection(false, false);
            file.SetAccessControl(acl);
            write.Invoke(null, ["Unsafe", null]);
            Check(File.ReadAllText(file.FullName) == text, "inherited log changed");
            Console.WriteLine("PASS maintenance refuses inherited log permissions");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMP", tmp);
            Environment.SetEnvironmentVariable("TEMP", temp);
            root.Delete(true);
        }
    }

    private sealed class Listener : IHyperXDevice, IListenOnlyHidDevice
    {
        public string Name => "HyperX Cloud III";
        public ushort VendorId => 0x03F0;
        public ushort ProductId => 0x05B7;
        public bool IsConnected { get; private set; }
        public int Battery => 80;
        public bool IsCharging => false;
        public bool IsMicrophoneMuted => false;
        public bool IsMicrophoneMuteStateKnown => false;
        public bool SupportsMicrophoneMuteMonitoring => false;
        public bool SupportsEventDrivenBattery => false;
        private bool _passive;
        public bool IsListening => _passive && IsConnected;
        public int Queries;
        public void EnableListenOnlyMonitoring() => _passive = true;
        public event EventHandler<int>? BatteryChanged;
        public void Push() => BatteryChanged?.Invoke(this, 70);
        public event EventHandler<bool>? ChargingChanged { add { } remove { } }
        public event EventHandler<bool>? MicrophoneMuteChanged { add { } remove { } }
        public event EventHandler<bool>? PhysicalConnectionChanged { add { } remove { } }
        public event EventHandler? HidReaderStopped { add { } remove { } }
        public bool Connect() => IsConnected = true;
        public void Disconnect() => IsConnected = false;
        public void Dispose() => Disconnect();
        public Task<int?> QueryBatteryAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Queries);
            return Task.FromResult<int?>(Battery);
        }
        public Task<bool?> QueryChargeStatusAsync(CancellationToken token) => Task.FromResult<bool?>(null);
        public Task<bool?> QueryMicrophoneMuteStatusAsync(CancellationToken token) => Task.FromResult<bool?>(null);
    }

    private static void MonitoringContracts()
    {
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        int ui = Environment.CurrentManagedThreadId;
        string? build = typeof(BatteryMonitor).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "HBMReleaseChannel").Value;
        var assembly = typeof(BatteryMonitor).Assembly;
        var identity = assembly.GetType("HyperXBatteryTray.AppReleaseInfo")!;
        object? Value(string name) => identity.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        string number = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "HBMBetaNumber").Value!;
        Check(Equals(Value("IsBeta"), build == "Beta") && Value("DefaultUpdateChannel")!.ToString() == build &&
            Equals(Value("SemanticVersion"), version) &&
            Equals(Value("DisplayVersion"), version.Split('-')[0] + (build == "Beta" ? $" [BETA {number}]" : "")),
            "compiled release identity");
        foreach (var channel in Enum.GetValues<UpdateChannel>())
        foreach (var download in Enum.GetValues<UpdateDownloadMode>())
        foreach (bool selected in new[] { true, false })
        {
            var settings = new AppSettings { UpdateChannel = channel, UpdateDownloadMode = download,
                UpdateChannelUserSelected = selected };
            var listener = new Listener();
            var mode = settings.GetMonitoringMode(listener.Name);
            using var device = HyperXDeviceManager.CreateDevice(listener.Name, mode)!;
            Check(device.GetType().Name == "ReceiverAwareDevice", "receiver shortcut");
            using var monitor = new BatteryMonitor(listener, mode, callback => dispatcher.BeginInvoke(callback)) { IntervalMilliseconds = 10 };
            int calls = 0, thread = 0;
            monitor.BatteryChanged += (_, _) => { thread = Environment.CurrentManagedThreadId; calls++; };
            monitor.Start();
            PumpUntil(() => calls == 1);
            Check(listener.IsListening && thread == ui && listener.Queries == 1,
                $"passive dispatch listening={listener.IsListening} thread={thread}/{ui} queries={listener.Queries}");
            Task.Run(listener.Push).GetAwaiter().GetResult();
            monitor.Dispose();
            Application.DoEvents();
            Check(calls == 1, "stale UI callback");
        }
        var polling = new Listener();
        using var explicitPoll = new BatteryMonitor(polling, DeviceMonitoringMode.Polling) { IntervalMilliseconds = 10 };
        explicitPoll.Start();
        PumpUntil(() => Volatile.Read(ref polling.Queries) >= 2);
        using var stinger = new CloudStinger2WirelessDevice();
        Check(!polling.IsListening && !stinger.SupportsAutoPowerOff, "polling / APO policy");
        Console.WriteLine($"PASS {build} Listen-only, 8 preference combinations, UI dispatch, stale work and Polling");
    }

    // Avoid querying the user's Run key or system theme in offline form fixtures.
    internal static AppSettings OfflineProfile(AppSettings settings)
    {
        typeof(AppSettings).GetProperty("IsNewSettingsProfile", Instance)!.SetValue(settings, true);
        if (settings.Theme == AppTheme.System) settings.Theme = AppTheme.Light;
        return settings;
    }

    private const string Model = "HyperX Cloud Stinger Core Wireless + 7.1";

    private static void TrayFrames()
    {
        using var receiver = CreateUnverifiedDts(out var driver);
        Set(receiver, "_verified", true);
        var settings = new AppSettings { SelectedDevice = Model, Theme = AppTheme.Light,
            DisplayMode = BatteryDisplayMode.BatteryIndicator, CriticalBatteryPercent = 10 };
        using var notify = new NotifyIcon();
        var context = CreateContext(settings, receiver, notify);
        void Refresh() => Call(context, "UpdateTray");
        void Tick() => Call(context, "BlinkTick", Get(context, "_blinkTimer"), EventArgs.Empty);
        try
        {
            Refresh();
            var normal = notify.Icon;
            Set(driver, "_battery", 77);
            Refresh();
            Check(normal != null && ReferenceEquals(normal, notify.Icon) &&
                notify.Text.Contains("77%") && Get(context, "_blinkTimer") == null, "idle frame");
            Set(driver, "_battery", 10);
            Refresh();
            Check(Get(context, "_blinkTimer") is System.Windows.Forms.Timer { Enabled: true, Interval: 600 },
                "critical timer");
            var low = notify.Icon;
            Tick();
            var alternate = notify.Icon;
            Tick();
            Check(!ReferenceEquals(low, alternate) && ReferenceEquals(low, notify.Icon), "base frame reuse");
            Tick();
            Check(ReferenceEquals(alternate, notify.Icon), "blink frame reuse");
            Set(context, "_isCharging", true);
            Refresh();
            Check(Get(context, "_blinkTimer") == null && Get(context, "_alternateIcon") == null &&
                !ReferenceEquals(alternate, notify.Icon), "charging indicator did not stop blinking");
            Set(context, "_isCharging", false);
            settings.DisplayMode = BatteryDisplayMode.Advanced;
            foreach (var mode in Enum.GetValues<AdvancedDisplayMode>())
            {
                settings.AdvancedDisplayMode = mode;
                var old = notify.Icon;
                Refresh();
                Check(notify.Icon != null && !ReferenceEquals(old, notify.Icon), "stale advanced frame");
                Tick();
                Tick();
            }
            Set(driver, "_battery", 11);
            Refresh();
            Check(Get(context, "_blinkTimer") == null && Get(context, "_alternateIcon") == null,
                "recovery kept blink resources");
            Console.WriteLine("PASS critical threshold, frame reuse, charging and recovery");
        }
        finally
        {
            (Get(context, "_blinkTimer") as IDisposable)?.Dispose();
            (Get(context, "_alternateIcon") as IDisposable)?.Dispose();
            (Get(context, "_currentApplicationIcon") as IDisposable)?.Dispose();
        }
    }

    private static void PageOwnership()
    {
        using var form = new SettingsForm(OfflineProfile(new AppSettings { SelectedDevice = Model }));
        _ = form.Handle;
        Call(form, "SetBatteryStatus", true, null);
        Check(Equals(Get(form, "_isCharging"), true) && Get(form, "_batteryRemainingTime") == null, "charging");
        var remaining = TimeSpan.FromMinutes(30);
        Call(form, "SetBatteryStatus", false, remaining);
        Check(Equals(Get(form, "_isCharging"), false) && Equals(Get(form, "_batteryRemainingTime"), remaining),
            "discharging estimate");
        foreach (string page in new[] { "Notifications", "Interface", "BatteryMonitor", "About", "Device" })
        {
            var previous = (Control)Get(form, "_activePageLayout")!;
            var selector = Get(form, "_deviceSelector") as Control;
            Call(form, "ShowPage", page);
            Call(form, "RefreshRuntimeStatusSummary");
            Check(previous.IsDisposed && selector is not { IsDisposed: false }, "detached live page " + page);
            Check(Equals(Get(form, "_pendingSelectedDevice"), Model), "selection lost on " + page);
            if (page == "BatteryMonitor")
            {
                var layout = (Control)Get(form, "_activePageLayout")!;
                using var bitmap = new Bitmap(Math.Max(1, layout.Width), Math.Max(1, layout.Height));
                layout.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            }
        }
        Check(Get(form, "_deviceSelector") is Control { IsDisposed: false }, "selector not recreated");
        Console.WriteLine("PASS page disposal, preview paint and selection across navigation");
    }

    private static void VisualApply()
    {
        const string pinned = "HyperX Cloud III (Receiver 0FCC)";
        var settings = OfflineProfile(new AppSettings { SelectedDevice = pinned, RuntimeAutoPowerOffMinutes = 20 });
        using var form = new SettingsForm(settings);
        Set(form, "_selectedTheme", AppTheme.Dark);
        Call(form, "ApplyPending", settings);
        Check(settings.SelectedDevice == pinned, "visual Apply unpinned historical receiver");
        using var notify = new NotifyIcon();
        var device = new Listener();
        using var monitor = new BatteryMonitor(device);
        var context = CreateContext(settings, device, notify);
        Set(context, "_batteryMonitor", monitor);
        Set(context, "_monitoring", (pinned, DeviceMonitoringMode.ListenOnly, DeviceMonitoringMode.Polling));
        Set(context, "_alerts", (true, true, 10));
        using var updates = (IDisposable)Activator.CreateInstance(Field(context, "_updateCoordinator").FieldType,
            Instance, null, [settings], null)!;
        Set(context, "_updateCoordinator", updates);
        Call(context, "SettingsForm_SettingsApplied", form, EventArgs.Empty);
        Check(ReferenceEquals(Get(context, "_batteryMonitor"), monitor) && settings.RuntimeAutoPowerOffMinutes == 20 &&
            Equals(Get(context, "_trayDark"), true), "visual Apply reset runtime state");
        (Get(context, "_currentApplicationIcon") as IDisposable)?.Dispose();
        Console.WriteLine("PASS visual Apply preserves monitor, pinned receiver and power-off snapshot");
    }

    private static void EndpointSnapshot()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var definition = new HyperXDeviceDefinition { Name = "fixture", VendorId = 1, ProductId = 2,
            BatteryCommandBytes = [], BatteryByteIndex = 0, InterfacePattern = "fixture&Col01" };
        var resolve = typeof(HyperXBatteryTray.Hid.HidConnection).GetMethod("EnumerateControlEndpoints", flags)!;
        int Count(params string[] paths) => ((System.Collections.IEnumerable)resolve.Invoke(null,
            [definition, paths])!).Cast<object>().Count();
        Check(Count("absent") == 0 && Count("fixture&Col01#a", "fixture&Col02#b") == 1, "collection match");
        try { Count("fixture&Col01#a", "FIXTURE&COL01#b"); throw new Exception("accepted duplicate"); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        Console.WriteLine("PASS synthetic HID snapshot rejects ambiguous fixed collections");
    }

    private static void ColdTrayStartsMuteBlink()
    {
        foreach (bool mutePreference in new[] { true, false })
        {
            using var receiver = CreateUnverifiedDts(out var driver);
            var settings = new AppSettings
            {
                SelectedDevice = Model,
                Theme = AppTheme.Light,
                BlinkOnCriticalBattery = false,
                ShowMicrophoneMuteInSystray = mutePreference,
                NotifyOnLowBattery = false,
                NotifyWhenFullyCharged = false
            };
            using var notify = new NotifyIcon();
            var context = CreateContext(settings, receiver, notify);
            Call(context, "UpdateTrayIcon");
            Check(Get(context, "_blinkTimer") == null, "unverified receiver started the timer");
            try
            {
                Set(receiver, "_verified", true);
                Call(context, "BatteryMonitor_ConnectionChanged", null, true);
                Set(driver, "_isMicrophoneMuted", true);
                Set(driver, "_isMicrophoneMuteStateKnown", true);
                Call(context, "BatteryMonitor_MicrophoneMuteChanged", null, true);

                var timer = Get(context, "_blinkTimer") as System.Windows.Forms.Timer;
                Check((timer?.Enabled == true) == mutePreference, "mute-only timer disagrees with user preference");
                if (mutePreference)
                {
                    Call(context, "BatteryMonitor_ConnectionChanged", null, true);
                    Check(ReferenceEquals(timer, Get(context, "_blinkTimer")), "duplicate confirmation restarted the timer");
                    PumpUntil(() => Equals(Get(context, "_blinkState"), true));
                    PumpUntil(() => Equals(Get(context, "_blinkState"), false));
                }

                Set(receiver, "_verified", false);
                Call(context, "BatteryMonitor_ConnectionChanged", null, false);
                Check(Get(context, "_blinkTimer") == null, "timer survived loss of mute capability");
            }
            finally
            {
                (Get(context, "_blinkTimer") as IDisposable)?.Dispose();
                (Get(context, "_alternateIcon") as IDisposable)?.Dispose();
                (Get(context, "_currentApplicationIcon") as IDisposable)?.Dispose();
            }
        }
    }

    private static void NotificationsRefreshesMuteCapability()
    {
        foreach (bool saved in new[] { true, false })
        {
            using var receiver = CreateUnverifiedDts(out _);
            var settings = new AppSettings { SelectedDevice = Model, ShowMicrophoneMuteInSystray = saved };
            using var form = new SettingsForm(OfflineProfile(settings), receiver);
            _ = form.Handle;
            Call(form, "ShowPage", "Notifications");

            var toggle = (Control)Get(form, "_showMicrophoneMuteInSystrayToggle")!;
            var checkedProperty = toggle.GetType().GetProperty("Checked")!;
            bool IsChecked() => (bool)checkedProperty.GetValue(toggle)!;
            bool Pending() => (bool)Get(form, "_pendingShowMicrophoneMuteInSystray")!;
            Check(!toggle.Enabled && !IsChecked() && Pending() == saved, "unverified Notifications state");

            using var notify = new NotifyIcon();
            var context = CreateContext(settings, receiver, notify);
            Set(context, "_settingsForm", form);
            try
            {
                Set(receiver, "_verified", true);
                Call(context, "BatteryMonitor_ConnectionChanged", null, true);
                Check(toggle.Enabled && IsChecked() == saved, "verification did not refresh the open page");

                checkedProperty.SetValue(toggle, !saved);
                Check(Pending() == !saved && settings.ShowMicrophoneMuteInSystray == saved, "edit was not pending");
                Set(receiver, "_verified", false);
                Call(context, "BatteryMonitor_ConnectionChanged", null, false);
                Check(!toggle.Enabled && !IsChecked() && Pending() == !saved,
                    "temporary loss of capability overwrote the pending choice");

                Set(receiver, "_verified", true);
                Call(context, "BatteryMonitor_ConnectionChanged", null, true);
                Check(ReferenceEquals(toggle, Get(form, "_showMicrophoneMuteInSystrayToggle")) &&
                    toggle.Enabled && IsChecked() == !saved && settings.ShowMicrophoneMuteInSystray == saved,
                    "reverification lost the pending edit or rebuilt Notifications");
            }
            finally
            {
                (Get(context, "_blinkTimer") as IDisposable)?.Dispose();
                (Get(context, "_alternateIcon") as IDisposable)?.Dispose();
                (Get(context, "_currentApplicationIcon") as IDisposable)?.Dispose();
            }
        }
    }

    private static IHyperXDevice CreateUnverifiedDts(out CloudStingerCoreWirelessDevice driver)
    {
        object definition = typeof(CloudStingerCoreWirelessDevice)
            .GetField("DtsDefinition", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        driver = (CloudStingerCoreWirelessDevice)Activator.CreateInstance(
            typeof(CloudStingerCoreWirelessDevice), Instance, null, [definition], null)!;
        Set(driver, "_isConnected", true);
        Set(driver, "_battery", 80);
        IHyperXDevice receiver = HyperXDeviceManager.CreateDevice(Model)!;
        Set(receiver, "_active", driver);
        return receiver;
    }

    private static HyperXBatteryMonitorApplicationContext CreateContext(
        AppSettings settings, IHyperXDevice receiver, NotifyIcon notify)
    {
        // Use production handlers without starting HID monitoring, updater, or a visible tray icon.
        var context = (HyperXBatteryMonitorApplicationContext)RuntimeHelpers.GetUninitializedObject(
            typeof(HyperXBatteryMonitorApplicationContext));
        Set(context, "_settings", settings);
        Set(context, "_device", receiver);
        Set(context, "_notifyIcon", notify);
        Set(context, "_notificationService", new NotificationService());
        Set(context, "_batteryRemainingTimeEstimator", new BatteryRemainingTimeEstimator(BatteryHistoryData.CreateCurrent()));
        return context;
    }

    private static void Call(object target, string method, params object?[] args) =>
        target.GetType().GetMethod(method, Instance)!.Invoke(target, args);

    private static void PumpUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(3))
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Check(condition(), "tray timer did not change phase");
    }
}
