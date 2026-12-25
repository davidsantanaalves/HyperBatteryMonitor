using System.Diagnostics;
using System.Text;

namespace HyperXBatteryTray.Updates;

/// <summary>
/// Hands a previously verified installer to Windows PowerShell, which is a separate
/// Windows process outside the HBM installation directory. It waits for the exact
/// HBM process to exit, verifies the cached download, copies it outside the user-data
/// directory into a private Windows temporary folder, verifies that copy and then
/// launches Inno Setup. This avoids holding an executable open inside the directory
/// removed by the optional clean-install task.
/// The PowerShell script is passed inline; no writable script or helper executable
/// is left on disk or included in the Inno/MSIX package.
/// </summary>
internal static class UpdateInstallerLauncher
{
    private const string ProductionApplicationMutexName =
        "HyperBatteryMonitor_8D7E0A6C9D5B4F0B9C3E5F5E9C2A1B71";
    private const string InstallResultName = "install-result.txt";

    // PowerShell 5.1 ships with supported Windows versions. Only literals encoded as
    // base64 are inserted in this script, avoiding argument and script injection even
    // when the user's Windows profile path contains quotation marks or apostrophes.
    private const string Script = """
        $ErrorActionPreference = 'Stop'
        function Decode([string] $value) {
            return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value))
        }
        $installer = Decode('INSTALLER_B64')
        $receipt = Decode('RECEIPT_B64')
        $receiptHash = 'RECEIPT_HASH'
        $checked = [long]'CHECKED_UTC'
        $expires = [long]'EXPIRES_UTC'
        $expectedHash = 'EXPECTED_HASH'
        $expectedSize = [long]'EXPECTED_SIZE'
        $parentPid = [int]'PARENT_PID'
        $parentStartTicks = [long]'PARENT_TICKS'
        $mutexName = Decode('MUTEX_B64')
        $productionMutexName = Decode('PRODUCTION_MUTEX_B64')
        $isTestInstall = 'TEST_INSTALL' -eq '1'
        $stagingDirectory = $null
        [Console]::Out.WriteLine('ready')
        # No handoff after a timed-out launcher returns control to the app.
        $approval = [byte[]]::new(1)
        $read = [Console]::OpenStandardInput().ReadAsync($approval, 0, 1)
        if (-not $read.Wait(8000) -or $read.Result -ne 1 -or $approval[0] -ne 1) { exit 1 }
        try {
            $parent = Get-Process -Id $parentPid -ErrorAction SilentlyContinue
            if ($null -ne $parent) {
                if ($parent.StartTime.ToUniversalTime().Ticks -ne $parentStartTicks) {
                    throw 'The application PID was reused; update cancelled.'
                }
                try {
                    Wait-Process -Id $parentPid -Timeout 180 -ErrorAction Stop
                } catch {
                    # A normal shutdown can win the race between Get-Process and
                    # Wait-Process. Only continue if that exact process is gone.
                    $currentParent = Get-Process -Id $parentPid -ErrorAction SilentlyContinue
                    if ($null -ne $currentParent) { throw }
                }
            }
            # Never start Setup while another HBM instance holds the named mutex.
            try {
                $otherInstance = [Threading.Mutex]::OpenExisting($mutexName)
            } catch [Threading.WaitHandleCannotBeOpenedException] {
                $otherInstance = $null
            }
            if ($null -ne $otherInstance) {
                $otherInstance.Dispose()
                throw 'Another application instance is still running.'
            }
            # Debug test mode must not update while a production HBM instance
            # is running: its different mutex would not otherwise be detected.
            if ($isTestInstall) {
                try {
                    $productionInstance = [Threading.Mutex]::OpenExisting($productionMutexName)
                } catch [Threading.WaitHandleCannotBeOpenedException] {
                    $productionInstance = $null
                }
                if ($null -ne $productionInstance) {
                    $productionInstance.Dispose()
                    throw 'Close the production HBM before the test installation.'
                }
            }
            $file = Get-Item -LiteralPath $installer -ErrorAction Stop
            if ($file.PSIsContainer -or $file.Length -ne $expectedSize -or
                (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
                throw 'The downloaded installer is not a regular file of the expected size.'
            }
            $actualHash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256 -ErrorAction Stop).Hash
            if ($actualHash -ine $expectedHash) {
                throw 'The downloaded installer failed its final SHA-256 check.'
            }
            # Never launch an executable from the profile directory that Clean
            # Installation must delete. The copy requires no elevation/UAC.
            $tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
            $localAppData = [IO.Path]::GetFullPath(
                [Environment]::GetFolderPath('LocalApplicationData'))
            $cleanedDirs = @(
                [IO.Path]::Combine($localAppData, 'Hyper Battery Monitor'),
                [IO.Path]::Combine($localAppData, 'HyperXBatteryTray'))
            $tempParent = [IO.Path]::GetFullPath(
                [IO.Path]::Combine($tempBase, 'HyperBatteryMonitor', 'Updates'))
            foreach ($cleanedDir in $cleanedDirs) {
                $prefix = $cleanedDir.TrimEnd('\') + '\'
                if ($tempParent.Equals($cleanedDir, [StringComparison]::OrdinalIgnoreCase) -or
                    $tempParent.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Windows TEMP resolves inside an HBM user-data directory.'
                }
            }
            $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetOwner($user)
            $acl.SetAccessRuleProtection($true, $false)
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                $user, 'FullControl', 'ObjectInherit,ContainerInherit', 'None', 'Allow'))
            $temp = [IO.Directory]::CreateDirectory($tempParent)
            for ($item = $temp; $null -ne $item; $item = $item.Parent) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected staging link.' }
            }
            $stage = $temp.CreateSubdirectory([Guid]::NewGuid().ToString('N'), $acl)
            if (($stage.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $stage.GetAccessControl().GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $user.Value) {
                throw 'Unverified staging directory.'
            }
            $stagingDirectory = $stage.FullName
            $stagedInstaller = [IO.Path]::Combine(
                $stagingDirectory, [IO.Path]::GetFileName($installer))
            [IO.File]::Copy($installer, $stagedInstaller, $false)
            $stagedFile = Get-Item -LiteralPath $stagedInstaller -ErrorAction Stop
            if ($stagedFile.PSIsContainer -or $stagedFile.Length -ne $expectedSize -or
                (($stagedFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
                throw 'The temporary installer copy failed its size or file-type check.'
            }
            # Hold both exact files against writes and replacement through process creation.
            $proof = [IO.File]::OpenRead($receipt)
            try {
                if ($proof.Length -gt 8192 -or (Get-FileHash -InputStream $proof -Algorithm SHA256).Hash -ine $receiptHash) {
                    throw 'Update authorization changed.'
                }
                $pin = [IO.File]::OpenRead($stagedInstaller)
                try {
                    $stagedHash = (Get-FileHash -InputStream $pin -Algorithm SHA256).Hash
                    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
                    if ($pin.Length -ne $expectedSize -or $stagedHash -ine $expectedHash -or
                        $now -lt $checked -or $now -ge $expires) {
                        throw 'Installer changed or authorization expired.'
                    }
                    $setup = Start-Process -FilePath $stagedInstaller -ArgumentList '/MERGETASKS=!cleaninstall' -PassThru -ErrorAction Stop
                } finally { $pin.Dispose() }
            } finally { $proof.Dispose() }
            if (-not $setup.WaitForExit(900000)) {
                $stagingDirectory = $null
                throw 'Setup exit could not be verified.'
            }
            if ($setup.ExitCode -ne 0) {
                throw ('Inno Setup returned exit code ' + $setup.ExitCode)
            }
        } finally {
            # Leave an unverified installation in its private staging folder.
            # If Windows still holds the file, leave it in %TEMP% for OS cleanup;
            # this must not mask the installation result or trigger another UAC.
            if ($null -ne $stagingDirectory) {
                try {
                    [IO.File]::Delete($stagedInstaller)
                    [IO.Directory]::Delete($stagingDirectory)
                } catch { }
            }
            # No profile writes or relaunch after handoff, even on cancellation or partial installation.
        }
        """;

    /// <summary>
    /// Starts a separate Windows process. Does not close HBM itself; the caller
    /// must invoke the application's normal ExitThread() only if this succeeds.
    /// </summary>
    internal static async Task<bool> TryStartAsync(VerifiedInstaller installer, Func<bool> stillConfirmed)
    {
        if (!ApplicationRuntime.CanInstallUpdates || WindowsPackageDetector.IsPackaged() ||
            !OperatingSystem.IsWindows() ||
            !Path.IsPathFullyQualified(installer.Path) ||
            !File.Exists(installer.Path) ||
            installer.Metadata.SizeBytes <= 0 ||
            installer.Metadata.Sha256.Length != 64 || !installer.Metadata.Sha256.All(Uri.IsHexDigit) ||
            installer.ReceiptHash.Length != 64 || !installer.ReceiptHash.All(Uri.IsHexDigit) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= installer.Expires)
            return false;

        // Only a test-fed, previously verified installer stored in the isolated
        // test cache is eligible for --test --allowinstall handoff.
        if (ApplicationRuntime.IsTestInstallationEnabled)
        {
            string testCache = Path.GetFullPath(Path.Combine(
                ApplicationRuntime.UserDataDirectory, "Updates"));
            string installerDirectory = Path.GetFullPath(
                Path.GetDirectoryName(installer.Path)!);
            if (!string.Equals(installerDirectory, testCache,
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string powershell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            return false;

        using Process current = Process.GetCurrentProcess();
        string statePath = Path.Combine(Path.GetDirectoryName(installer.Path)!, InstallResultName);
        string command = Script
            .Replace("INSTALLER_B64", Encode(installer.Path), StringComparison.Ordinal)
            .Replace("RECEIPT_B64", Encode(installer.ReceiptPath), StringComparison.Ordinal)
            .Replace("RECEIPT_HASH", installer.ReceiptHash, StringComparison.Ordinal)
            .Replace("CHECKED_UTC", installer.Checked.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("EXPIRES_UTC", installer.Expires.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("EXPECTED_HASH", installer.Metadata.Sha256, StringComparison.Ordinal)
            .Replace("EXPECTED_SIZE", installer.Metadata.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("PARENT_PID", current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("PARENT_TICKS", current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("PRODUCTION_MUTEX_B64", Encode(ProductionApplicationMutexName), StringComparison.Ordinal)
            .Replace("MUTEX_B64", Encode(ApplicationRuntime.MutexName), StringComparison.Ordinal)
            .Replace("TEST_INSTALL", ApplicationRuntime.IsTestInstallationEnabled ? "1" : "0",
                StringComparison.Ordinal);
        // -EncodedCommand is UTF-16LE by contract, not UTF-8.
        string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        ProcessStartInfo start = new(powershell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            // Don't pin the Updates folder while Setup tries to remove it.
            WorkingDirectory = Path.GetDirectoryName(powershell)!,
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-WindowStyle");
        start.ArgumentList.Add("Hidden");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(encodedCommand);

        try
        {
            using Process? launcher = Process.Start(start);
            if (launcher is null) return false;
            if (await launcher.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)) != "ready")
                return false;

            using var gate = InstallationGate.Enter(ApplicationRuntime.UserDataDirectory);
            InstallationGate.VerifyMaintenanceUser();
            if (!stillConfirmed()) return false;
            // A still-eligible download after handoff means Setup did not complete. Successful
            // installs retire this advisory marker with the obsolete download on next startup.
            if (!File.Exists(statePath))
            {
                using var marker = File.Open(statePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                marker.Write("failed"u8);
            }
            launcher.StandardInput.BaseStream.WriteByte(1);
            launcher.StandardInput.Close();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or
            InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return false;
        }
    }

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
