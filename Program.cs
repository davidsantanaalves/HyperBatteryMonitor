using System.Diagnostics;
using HyperXBatteryTray.Settings;
using HyperXBatteryTray.Diagnostics;
using HyperXBatteryTray.Updates;

namespace HyperXBatteryTray;

internal static class Program
{
    private const string ResetUserDataArgument = "--reset-user-data";
    private const string MigrateUserDataArgument = "--migrate-user-data";

    [STAThread]
    static int Main(string[] args)
    {
        if (!ApplicationRuntime.Configure(args))
        {
            Debug.WriteLine("--test is supported only in DEBUG builds.");
            return 2;
        }

        if (ApplicationRuntime.IsTestMode &&
            (HasArgument(args, ResetUserDataArgument) ||
             HasArgument(args, MigrateUserDataArgument)))
        {
            // Installer maintenance commands must never operate in test mode.
            return 2;
        }

        bool reset = HasArgument(args, ResetUserDataArgument);
        bool migrate = HasArgument(args, MigrateUserDataArgument);
        if (reset && migrate) return 2;
        bool maintenance = reset || migrate;
        SingleInstance? started = null;
        if (!maintenance && !SingleInstance.TryStart(ApplicationRuntime.ActivationName, out started)) return 0;
        using var instance = started;
        bool starting = false;
        while (true)
        {
            try
            {
                if (maintenance && WindowsPackageDetector.IsPackaged()) return 2;
                if (maintenance) InstallationGate.VerifyMaintenanceUser();
                using var gate = InstallationGate.Enter(ApplicationRuntime.UserDataDirectory, monitoring: !maintenance);
                SettingsManager settingsManager = new();
                if (maintenance) return RunUserDataMaintenance(settingsManager, reset);
                starting = true;
                return StartApplication(settingsManager, gate, instance);
            }
            catch (InstallationGate.Blocked ex)
            {
                if (maintenance)
                {
                    Debug.WriteLine($"Maintenance blocked (0x{ex.HResult:X8})");
                    return 9;
                }
                var language = Localization.DetectLanguage(System.Globalization.CultureInfo.CurrentUICulture);
                if (!Environment.UserInteractive || MessageBox.Show(
                    Localization.Get("StartupVerificationFailed", language), "Hyper Battery Monitor",
                    starting ? MessageBoxButtons.OK : MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry)
                    return 9;
            }
        }
    }

    private static void CheckStartup() =>
        InstallationGate.VerifyMonitoring(ApplicationRuntime.UserDataDirectory);

    private static int StartApplication(SettingsManager settingsManager, InstallationGate gate,
        SingleInstance? instance)
    {
        using var peer = InstallationGate.RegisterStartup();

        AppSettings preferences;
        BatteryHistoryData history;
        try
        {
            if (!InstallationGate.MonitorOnly) settingsManager.MigrateLegacyUserData(startup: true);
            CheckStartup();
            preferences = settingsManager.LoadForStartup();
            CheckStartup();
            history = settingsManager.LoadBatteryHistory();
            if (!InstallationGate.MonitorOnly) new StartupManager().MigrateLegacyRegistration(startup: true);
        }
        catch (Exception ex) when (ex is not InstallationGate.Blocked)
        {
            Debug.WriteLine($"Automatic migration failed: {ex.GetType().Name}");
            throw new InstallationGate.Blocked("User data requires recovery");
        }

        using Mutex applicationMutex = new(
            initiallyOwned: false,
            ApplicationRuntime.MutexName);

        ApplicationConfiguration.Initialize();

        // Optional diagnostics are available on Stable and Beta; refusal never blocks app usage.
        // A negative consent version records an explicit opt-out; zero means
        // the user has not yet made a decision for the current consent text.
        CheckStartup();
        bool initializeTheme = !preferences.ThemeConfigured;
        preferences.ThemeConfigured = true;
        if (!InstallationGate.MonitorOnly && preferences.BetaDiagnosticsConsentVersion != BetaDiagnostics.ConsentVersion &&
            preferences.BetaDiagnosticsConsentVersion != -BetaDiagnostics.ConsentVersion)
        {
            using BetaConsentDialog consent = new(preferences.Language, preferences.Theme);
            preferences.BetaDiagnosticsConsentVersion = consent.ShowDialog() == DialogResult.OK
                ? BetaDiagnostics.ConsentVersion : -BetaDiagnostics.ConsentVersion;
            CheckStartup();
            try
            {
                settingsManager.Save(preferences);
            }
            catch
            {
                // Failed persistence cannot authorize diagnostics. Continue
                // running without logging; consent can be granted from About.
                preferences.BetaDiagnosticsConsentVersion = 0;
                MessageBox.Show(
                    Localization.Get("BetaDiagnosticsConsentSaveError", preferences.Language),
                    Localization.Get("BetaDiagnosticsConsentTitle", preferences.Language),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        else if (initializeTheme && !InstallationGate.MonitorOnly)
        {
            try { settingsManager.Save(preferences); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new InstallationGate.Blocked("Profile changed during startup");
            }
        }

        if (settingsManager.HasCurrentConsent(preferences))
        {
            CheckStartup();
            BetaDiagnostics.Start();
            if (BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("Application.Started", new
                {
                    Version = AppReleaseInfo.SemanticVersion,
                    Windows = Environment.OSVersion.VersionString,
                    Runtime = Environment.Version.ToString(),
                    Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()
                });
        }

        // Register once even when diagnostics is initially declined, so
        // later opt-in from About also captures subsequent exceptions.
        Application.ThreadException += (_, e) => BetaDiagnostics.WriteError("UI.UnhandledException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            BetaDiagnostics.WriteError("Process.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
            BetaDiagnostics.WriteError("Task.UnobservedException", e.Exception);

        try
        {
            CheckStartup();
            if (!InstallationGate.MonitorOnly) UpdateNotificationService.RegisterActivation();
            using var context = new HyperXBatteryMonitorApplicationContext(settingsManager, preferences, history);
            if (instance != null) context.ListenForLaunches(instance);
            gate.Release(); // Other Windows sessions can still start their own instance.
            Application.Run(context);
        }
        finally
        {
            BetaDiagnostics.Write("Application.Stopped");
            BetaDiagnostics.Stop();
        }
        return 0;
    }

    private static int RunUserDataMaintenance(SettingsManager settingsManager, bool reset)
    {
        string operation = reset ? "Clean installation" : "User data migration";

        bool lockedInstallerPendingCleanup = false;
        try
        {
            if (reset)
                lockedInstallerPendingCleanup = settingsManager.DeleteUserData();
            else
                settingsManager.MigrateLegacyUserData();
        }
        catch (InstallationGate.Blocked) { return 9; }
        catch (Exception ex)
        {
            WriteMaintenanceLog($"{operation} failed", ex);
            return 1;
        }

        if (lockedInstallerPendingCleanup)
        {
            // The active Beta 5-style Setup executable cannot be deleted while
            // Windows is running it. The profile contains no settings or history;
            // the orphaned setup file will be retried during normal app startup.
            WriteMaintenanceLog("Clean installation removed all user data; " +
                "the currently running cached installer is awaiting cleanup", null);
        }

        // Startup registration is independent of the data reset/migration.
        // A registry failure must not turn a completed clean installation into
        // a false data-deletion error. Normal startup retries this migration.
        try
        {
            new StartupManager().MigrateLegacyRegistration();
        }
        catch (InstallationGate.Blocked) { return 9; }
        catch (Exception ex)
        {
            WriteMaintenanceLog("Windows startup registration migration failed; " +
                "user data maintenance succeeded", ex);
        }

        return 0;
    }

    private static void WriteMaintenanceLog(string message, Exception? exception)
    {
        try
        {
            // Maintenance runs outside diagnostic consent. Never include exception text or paths.
            if (exception != null) message += $" ({exception.GetType().Name}, 0x{exception.HResult:X8})";
            Debug.WriteLine(message);
            string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            using var directory = ProfileFile.PinDirectory(temp);
            string path = Path.Combine(temp, "HBM-Maintenance.log");
            using var log = ProfileFile.OpenPrivateLog(path, append: true);
            if (log.Length > 1024 * 1024) log.SetLength(0);
            log.Position = log.Length;
            using var writer = new StreamWriter(log);
            writer.WriteLine($"[{DateTimeOffset.Now:O}] {message}");
        }
        catch (Exception logFailure)
        {
            // Diagnostics must never change the maintenance exit code.
            Debug.WriteLine($"Could not write maintenance log: 0x{logFailure.HResult:X8}");
        }
    }

    private static bool HasArgument(
        IEnumerable<string> args,
        string expectedArgument)
    {
        return args.Any(arg =>
            string.Equals(
                arg,
                expectedArgument,
                StringComparison.OrdinalIgnoreCase));
    }
}
