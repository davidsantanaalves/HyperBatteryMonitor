# Static contracts only. Never run Setup, maintenance, or registry commands here.
$ErrorActionPreference = 'Stop'
$source = Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot/../../Installer/HyperXBatteryTray.iss"
$code = ($source -split '(?m)^\[Code\]\s*$', 2)[1]

function Assert-InstallerContract($name, $condition) {
    if (-not $condition) { throw "Installer contract failed: $name" }
    "PASS $name"
}

# Deny every previous path, including plausible names, overlaps, aliases and links.
Assert-InstallerContract 'No previous path lookup, deletion or extra close target' (
    $source -notmatch 'InstallLocation|RegQuery|PreviousInstallDir|FileExists|DirExists\(|DelTree|DeleteFile|RemoveDir|RegisterExtraClose|UninstallString|\b(?:Shell)?Exec\(' -and
    $source -notmatch '(?im)^\[UninstallDelete\]|^Type:\s*filesandordirs' -and
    $source -match '(?m)^UsePreviousAppDir=no\s*$')

$deletes = (($source -split '\[InstallDelete\]\s*')[1] -split '\s*\[Registry\]')[0]
Assert-InstallerContract 'Only the two legacy shortcuts and empty Start Menu group' (
    ($deletes -replace '; Check: ContinueTransition', '' -replace '\s+', ' ') -ceq ('Type: files; Name: "{autodesktop}\{#LegacyAppName}.lnk" ' +
        'Type: files; Name: "{autoprograms}\{#LegacyAppName}\{#LegacyAppName}.lnk" ' +
        'Type: dirifempty; Name: "{autoprograms}\{#LegacyAppName}"'))

$flat = $code -replace '\s+', ' '
$context = ($flat -split 'function VerifyContext: String; ')[1].Split('function InitializeSetup:')[0]
foreach ($probe in 'UserKey := Registration($80000001, 0);', 'Machine32 := Registration($80000002, $200);', 'Machine64 := Registration($80000002, $100);') {
    Assert-InstallerContract "Scope only, $probe" ($context.Contains($probe) -and
        $flat.Contains('Result := -1; case OpenRegistration(Root, PreviousUninstallSubkey, 0, View or 1, Key) of 0: begin CloseRegistration(Key); Result := 1; end; 2: Result := 0; end;'))
}
Assert-InstallerContract 'No previous-folder action or scope conversion on ambiguous registration' (
    $flat.Contains("Log('Skipping previous-folder cleanup and extra close requests because file ownership cannot be verified.');") -and
    $context.Contains('if not MatchingScope(IsAdminInstallMode, UserKey, Machine32, Machine64) then Exit;'))
Assert-InstallerContract 'Visible guidance, voluntary exit and uninstall mutex check' (
    $source -match '(?m)^ReadyLabel1=Close all copies .*skips cleanup .*Back up' -and
    $code.Contains("Result := not CheckForMutexes('{#MyAppMutexName}')") -and
    $source -match '(?m)^CloseApplicationsFilterExcludes=\*\s*$' -and
    $source -match '(?m)^CloseApplications=no\s*$' -and $source -match '(?m)^RestartApplications=no\s*$' -and
    $code.Contains('Exit Hyper Battery Monitor from the system tray'))

Assert-InstallerContract 'Only verified new package under original non-elevated token, bounded exit' (
    $flat -match 'function ExecuteMaintenanceArgument.*?Result := False; if IsAdminInstallMode or \(VerifyContext <> ''''\) then Exit; .*?PinInstalledPackage;' -and
    $flat.Contains("Path := ExpandConstant('{app}\{#MyAppExeName}'); PinnedHost := PinPackageFile(Path, '{#GetSHA256OfFile(") -and
    $flat.Contains("PinnedLibrary := PinPackageFile(ChangeFileExt(Path, '.dll'), '{#GetSHA256OfFile(") -and
    $flat.Contains('if not StartMaintenance(Path, Command, 0, 0, 0, $08000000, 0, ExpandConstant(') -and
    $flat -match 'WaitHandle\(Child.Process, 60000\) <> 0 then begin .*?Exit; end; Result := ChildExit\(Child.Process, Code\) and \(Code = 0\);')
Assert-InstallerContract 'Reset remains opt-in and migration is the default' (
    $source.Contains('#define CleanInstallTaskName "cleaninstall"') -and
    $source.Contains('#define ResetUserDataArgument "--reset-user-data"') -and
    $source.Contains('#define MigrateUserDataArgument "--migrate-user-data"') -and
    $source -match '(?m)^Name: "\{#CleanInstallTaskName\}".*Flags: unchecked checkedonce; Check: not IsAdminInstallMode\s*$' -and
    $flat.Contains("if CurStep <> ssPostInstall then Exit; try if not ContinueTransition then Exit; try if IsAdminInstallMode then Completed := CompleteAllUsers else if WizardIsTaskSelected('{#CleanInstallTaskName}') then Completed := ExecuteMaintenanceArgument('{#ResetUserDataArgument}') else Completed := ExecuteMaintenanceArgument('{#MigrateUserDataArgument}');"))
foreach ($arg in 'ResetUserDataArgument', 'MigrateUserDataArgument') {
    Assert-InstallerContract "Propagate $arg failure even if Inno handles post-install exceptions" (
        $flat.Contains("Completed := ExecuteMaintenanceArgument('{#$arg}')") -and
        $flat.Contains('if not Completed then begin Log(Partial);') -and
        $flat.Contains('function GetCustomSetupExitCode: Integer; begin if CanLaunch then Result := 0 else Result := 9;') -and
        $flat.Contains('Result := Completed and not Refused;'))
}

Assert-InstallerContract 'No override through CLI or INF' (
    $flat -match 'function InitializeSetup: Boolean;.*?for I := 1 to ParamCount.*?ParamStr\(I\).*?/CloseApplications.*?/ForceCloseApplications.*?/RestartApplications.*?/LoadInf=.*?/SaveInf=.*?Result := Reason = '''';' -and
    $source -match '(?m)^SetupLogging=yes\s*$')
Assert-InstallerContract 'Prepare is interactive only on request and refuses silently' (
    $flat -match 'function NextButtonClick.*?WizardSilent.*?wpReady.*?VerifyContext.*?Inventory.*?Refused := not Result;' -and
    $flat -match "try Result := VerifyContext; if Result = '' then Result := Inventory; except Result := Unverified; end; if Result = '' then Exit; Log\(Result\); if WizardSilent then begin .*?Refused := True; Result := ''; Exit; end; until MsgBox\(Result, mbError, MB_RETRYCANCEL\) <> IDRETRY;" -and
    $flat.Contains('if CurStep = ssInstall then begin if Refused then Abort;'))
Assert-InstallerContract 'Recheck at ssInstall before legacy shortcuts or application files' (
    $flat -match 'if CurStep = ssInstall then begin if Refused then Abort; if VerifyContext .*?Abort; end; TransitionLock := OpenTransition.*?Installing := True; if not ContinueTransition then begin .*?Abort; end; end; if CurStep <> ssPostInstall' -and
    $flat.Contains('Refused := True; try Reason := Inventory; except Reason := Unverified; end; Refused := Reason <> ''''; Result := not Refused;') -and
    @($source -split '\r?\n' | Where-Object { $_ -match '^(Source:|Type:|Root:|Name: "\{(?:group|autodesktop)\})' -and $_ -notmatch '; Check: ContinueTransition$' }).Count -eq 0)
Assert-InstallerContract 'Opaque failures, stable handles and complete snapshot required' (
    $flat.Contains('if WaitHandle(SeenProcess, 0) <> 0 then Exit;') -and
    $flat.Contains('if DLLGetLastError <> 18 then Exit;') -and
    $flat.Contains('if not FirstProcess(S, E) then Exit;') -and
    $flat.Contains('H := ProcessHandle($101000, 0, E.PID); if H = 0 then Exit;') -and
    $flat -match 'Created > SnapshotTime.*?Owner\(H, Peer, Session\).*?FinalName.*?VersionField.*?SameSid')
Assert-InstallerContract 'All postinstall launches depend on completed maintenance' (
    [regex]::Matches($source, '(?m)^Filename: .*postinstall .*; Check: CanOfferLaunch\s*$').Count -eq 2 -and
    $source -notmatch '(?m)^Filename: (?!.*; Check: CanOfferLaunch\s*$)' -and
    $flat.Contains('function CanOfferLaunch: Boolean; begin Result := not IsAdminInstallMode and CanLaunch; end;'))
Assert-InstallerContract 'All-users Setup never starts HBM or touches profile data' (
    $flat.Contains("function CompleteAllUsers: Boolean; begin Result := False; if not IsAdminInstallMode or (VerifyContext <> '') then Exit; PinInstalledPackage; Result := ContinueTransition; end;") -and
    [regex]::Matches($flat, 'StartMaintenance\(').Count -eq 2 -and [regex]::Matches($flat, 'ExecuteMaintenanceArgument\(').Count -eq 3)
Assert-InstallerContract 'Original shell stays alive through post-maintenance verification and launch' (
    $context.Contains('(PID <> OriginalPID) or (WaitHandle(OriginalShell, 0) <> 258)') -and
    $flat.Contains("if Result then Result := (VerifyContext = '') and ContinueTransition;") -and
    $flat -match 'function CanLaunch: Boolean;.*?Refused := True;.*?VerifyContext.*?PinnedHost.*?PinnedLibrary.*?GetSHA256OfFile.*?GetSHA256OfFile.*?Refused := not Result;')
$launcher = Get-Content -Raw -LiteralPath "$PSScriptRoot/../../Updates/UpdateInstallerLauncher.cs"
$gate = Get-Content -Raw -LiteralPath "$PSScriptRoot/../../InstallationGate.cs"
Assert-InstallerContract 'Authorization and exact final bytes stay pinned through process creation' (
    ($launcher -replace '\s+', ' ') -match '\$proof = \[IO.File\]::OpenRead.*?-InputStream \$proof.*?\$pin = \[IO.File\]::OpenRead.*?-InputStream \$pin.*?\$now -ge \$expires.*?Start-Process -FilePath \$stagedInstaller.*?\$pin.Dispose\(\).*?\$proof.Dispose\(\)')
Assert-InstallerContract 'No forced termination, privilege request or failure relaunch' (
    ($gate + $launcher + $code) -notmatch 'TerminateProcess|Stop-Process|taskkill|\.Kill\(|CloseMainWindow|AdjustTokenPrivileges|RmShutdown|-Verb RunAs|Start-Process -FilePath \$application' -and
    $launcher.Contains('/MERGETASKS=!cleaninstall') -and $launcher.Contains('stagedHash') -and
    $launcher.Contains('RedirectStandardInput = true') -and $launcher.Contains('launcher.StandardInput.BaseStream.WriteByte(1)') -and
    $launcher.Contains('$setup.WaitForExit(900000)') -and $launcher -notmatch '\$resultFile|\$readyFile' -and
    $launcher.Contains('using var gate = InstallationGate.Enter(ApplicationRuntime.UserDataDirectory);'))
Assert-InstallerContract 'Known hosts and cooperating transition shared by application and Setup' (
    $gate.Contains(([regex]::Match($code,"GateName = '([^']+)'").Groups[1].Value)) -and
    (('Hyper Battery Monitor','HyperBatteryMonitor','HyperX Battery Monitor','HyperXBatteryMonitor','HyperXBatteryTray' |
        Where-Object { !$gate.Contains($_) -or !$source.Contains($_) }).Count -eq 0))

Assert-InstallerContract 'Default lowest, user choice and previous scope take precedence' (
    $source -match '(?m)^PrivilegesRequired=lowest\s*$' -and
    $source -match '(?m)^PrivilegesRequiredOverridesAllowed=dialog\s*$' -and
    $source -match '(?m)^UsePreviousPrivileges=yes\s*$' -and $source -match '(?m)^DirExistsWarning=no\s*$' -and
    $source -match '(?m)^Filename: "https://buymeacoffee.com/davesantana".* skipifsilent unchecked; Check: CanOfferLaunch\s*$')

# Evaluate just the production scope predicate, never arbitrary script or native functions.
$scope = [regex]::Match($flat, 'function MatchingScope\([^;]+;[^)]+\): Boolean; begin Result := ([^;]+); end;').Groups[1].Value
function Test-Scope($machine, $userKey, $machine32, $machine64) {
    $expr = $scope.Replace('Machine32', "$machine32").Replace('Machine64', "$machine64").Replace('UserKey', "$userKey").Replace('Machine', "$machine")
    if (!$expr -or ($expr -replace '\b(True|False|and|or|not)\b|[() 0-9>=-]', '')) { throw 'Unsupported scope expression' }
    ([Data.DataTable]::new()).Compute($expr, '')
}
Assert-InstallerContract 'Fresh user and same-user upgrade select user scope' (
    (Test-Scope $false 0 0 0) -and (Test-Scope $false 1 0 0))
Assert-InstallerContract 'Fresh machine and same-machine upgrade match scope only, token proof separate' (
    (Test-Scope $true 0 0 0) -and (Test-Scope $true 0 0 1))
Assert-InstallerContract 'No machine downgrade or user promotion' (
    !(Test-Scope $false 0 0 1) -and !(Test-Scope $true 1 0 0))
foreach ($machine in $false, $true) {
    Assert-InstallerContract "Unknown, mixed or incompatible registration fails closed, machine=$machine" (
        !(Test-Scope $machine 1 0 1) -and !(Test-Scope $machine -1 0 0) -and
        !(Test-Scope $machine 0 -1 0) -and !(Test-Scope $machine 0 0 -1) -and !(Test-Scope $machine 0 1 0))
}
Assert-InstallerContract 'Current user must have an actual token, interactive session and stable local profile' (
    $context.Contains('if not Token($FFFFFFFF, 8, T) then Exit;') -and
    $context.Contains('if not TokenSession(T, 20, Elevated, 4, Count) or (Count <> 4) then Exit;') -and
    $context.Contains('if not TokenUser(T, 1, User, 76, Count) or not TokenSession(T, 12, Session, 4, Count) or (Session = 0)') -and
    $context.Contains('if LocalFolder(0, $1C, 0, 0, Folder) <> 0 then Exit;') -and
    $context.Contains("not LocalPath(Folder) or (CompareText(Folder, ExpandConstant('{localappdata}')) <> 0) then Exit;") -and
    $context.Contains("if (VerifiedFolder <> '') and (CompareText(VerifiedFolder, Folder) <> 0) then Exit; VerifiedFolder := Folder; Result := '';"))
Assert-InstallerContract 'Alternate SID, session or unavailable desktop never establishes the original user' (
    $context.Contains('WindowProcess(DesktopShell, PID) = 0) then Exit;') -and
    $context.Contains('if not Owner(Shell, Desktop, ShellSession) or (Session <> ShellSession) or not SameSid(User.Sid, Desktop.Sid) or (WaitHandle(Shell, 0) <> 258) then Exit;'))
Assert-InstallerContract 'Token elevation must match the selected scope before any registration probe' (
    $context -match 'if IsAdminInstallMode then begin if \(Elevated = 0\) or not IsAdmin then begin Result := ''[^'']+''; Exit; end; end else if \(Elevated <> 0\) or IsAdmin then begin Result := ''[^'']+''; Exit; end;.*?UserKey := Registration' -and
    $context.Contains('if IsAdminInstallMode <> IsAdmin then Exit;') -and
    $flat -notmatch 'ExecAsOriginalUser\(|ShellExecAsOriginalUser\(')
Assert-InstallerContract 'Early silent refusal retains failure, no controlled mutation before authorization' (
    $flat -match "function InitializeSetup: Boolean;.*?Reason := VerifyContext;.*?Result := Reason = ''; if not Result then begin Log\(Reason\); if not WizardSilent then MsgBox.*?end; end;" -and
    ($flat -split 'function InitializeUninstall')[0] -notmatch 'StartMaintenance\(Path, Command, 0|CreateDir\(|RegWrite|RegDelete|FileCopy|DeleteFile\(' -and
    $flat -match "if CurStep = ssInstall then begin if Refused then Abort; if VerifyContext <> '' then begin .*?Abort; end; TransitionLock :=")
