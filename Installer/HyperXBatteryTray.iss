#define MyAppName "Hyper Battery Monitor"
#ifndef MyAppVersion
  #error MyAppVersion must be supplied by Release\Build-Release.ps1
#endif
#ifndef MyAppNumericVersion
  #error MyAppNumericVersion must be supplied by Release\Build-Release.ps1
#endif
#ifndef MyPublishDir
  #error MyPublishDir must be supplied by Release\Build-Release.ps1
#endif
#define MyAppPublisher "Dave Santana"
#define MyAppExeName "Hyper Battery Monitor.exe"
#define LegacyAppName "HyperX Battery Monitor"
#define MyAppUserModelId "DaveSantana.HyperXBatteryMonitor"
#define MyAppMutexName "HyperBatteryMonitor_8D7E0A6C9D5B4F0B9C3E5F5E9C2A1B71"
#define StartupRunSubkey "Software\Microsoft\Windows\CurrentVersion\Run"
#define StartupValueName "HyperBatteryMonitor"
#define LegacyStartupValueName "HyperXBatteryMonitor"
#define OlderLegacyStartupValueName "HyperXBatteryTray"
#define CleanInstallTaskName "cleaninstall"
#define CleanInstallTaskDescription "Perform a clean installation (delete existing settings and battery history)"
#define CleanInstallTaskGroup "Installation options:"
#define ResetUserDataArgument "--reset-user-data"
#define MigrateUserDataArgument "--migrate-user-data"

[Messages]
ReadyLabel1=Close all copies of [name] that share this installation, profile or logs using Exit in the tray. Setup skips cleanup of other installation folders. Back up any old files before removing them.

[Setup]
AppId={{8D7E0A6C-9D5B-4F0B-9C3E-5F5E9C2A1B71}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppNumericVersion}
VersionInfoProductVersion={#MyAppNumericVersion}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoProductTextVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
UsePreviousAppDir=no
DirExistsWarning=no
DefaultGroupName={#MyAppName}
UsePreviousGroup=no
OutputDir=..\Releases
OutputBaseFilename=HyperBatteryMonitor-Setup-v{#MyAppVersion}
Compression=lzma
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\Assets\Branding\hxbm-logo.ico
WizardImageFile=..\Assets\Branding\setup-wizard-sidebar.png
WizardSmallImageFile=..\Assets\Branding\setup-wizard-header.png
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
UsePreviousPrivileges=yes
CloseApplications=no
CloseApplicationsFilterExcludes=*
SetupLogging=yes
RestartApplications=no

[Files]
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: ContinueTransition

[InstallDelete]
Type: files; Name: "{autodesktop}\{#LegacyAppName}.lnk"; Check: ContinueTransition
Type: files; Name: "{autoprograms}\{#LegacyAppName}\{#LegacyAppName}.lnk"; Check: ContinueTransition
Type: dirifempty; Name: "{autoprograms}\{#LegacyAppName}"; Check: ContinueTransition

[Registry]
; Startup is user-controlled at runtime, so Setup must not create or change these values.
; The uninstall log tracks all current and legacy names so Uninstall removes orphaned startup entries.
Root: HKCU; Subkey: "{#StartupRunSubkey}"; ValueType: none; ValueName: "{#StartupValueName}"; Flags: dontcreatekey uninsdeletevalue; Check: ContinueTransition
Root: HKCU; Subkey: "{#StartupRunSubkey}"; ValueType: none; ValueName: "{#LegacyStartupValueName}"; Flags: dontcreatekey uninsdeletevalue; Check: ContinueTransition
Root: HKCU; Subkey: "{#StartupRunSubkey}"; ValueType: none; ValueName: "{#OlderLegacyStartupValueName}"; Flags: dontcreatekey uninsdeletevalue; Check: ContinueTransition

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; AppUserModelID: "{#MyAppUserModelId}"; Check: ContinueTransition
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; AppUserModelID: "{#MyAppUserModelId}"; Tasks: desktopicon; Check: ContinueTransition

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "{#CleanInstallTaskName}"; Description: "{#CleanInstallTaskDescription}"; GroupDescription: "{#CleanInstallTaskGroup}"; Flags: unchecked checkedonce; Check: not IsAdminInstallMode

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent; Check: CanOfferLaunch
Filename: "https://buymeacoffee.com/davesantana"; Description: "Support the developer (Buy Me a Coffee)"; Flags: postinstall shellexec skipifsilent unchecked; Check: CanOfferLaunch

[Code]
const
  PreviousUninstallSubkey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8D7E0A6C-9D5B-4F0B-9C3E-5F5E9C2A1B71}_is1';

  GateName = 'Global\HBM_8D7E0A6C9D5B4F0B9C3E5F5E9C2A1B71_Transition';
  Unverified = 'Cannot verify HBM processes or shared files. Check access and other signed-in sessions, then retry. Do not end unrelated processes.';
  ClosePeer = 'Exit Hyper Battery Monitor from the system tray in each affected session, including portable copies. Then retry.';
  Partial = 'Installation is incomplete. Files may already have changed. Keep your backups, check the Setup log and retry before starting HBM.';

{ Default x86 Setup. The installed app is x64. QueryFullProcessImageName works across bitness. }
type
  TProcessEntry = record
    Size, Usage, PID, Heap, ModuleID, Threads, ParentPID, Priority, Flags: Cardinal;
    Image: array[0..259] of Char;
  end;
  TUserBuffer = record
    Sid, Attributes: Cardinal;
    Data: array[0..67] of Byte;
  end;
  TStartInfo = record
    Size: Cardinal;
    Fields: array[0..15] of Cardinal;
  end;
  TChild = record
    Process, Thread, PID, TID: Cardinal;
  end;

var
  SeenProcess, TransitionLock, PinnedHost, PinnedLibrary: Cardinal;
  OriginalShell, OriginalPID: Cardinal;
  Installing, Refused, Completed: Boolean;
  VerifiedFolder: String;

function Snapshot(Flags, PID: Cardinal): Cardinal;
  external 'CreateToolhelp32Snapshot@kernel32.dll stdcall';
function FirstProcess(H: Cardinal; var Entry: TProcessEntry): Boolean;
  external 'Process32FirstW@kernel32.dll stdcall';
function NextProcess(H: Cardinal; var Entry: TProcessEntry): Boolean;
  external 'Process32NextW@kernel32.dll stdcall';
function ProcessHandle(Access, Inherit, PID: Cardinal): Cardinal;
  external 'OpenProcess@kernel32.dll stdcall';
function ProcessTimes(H: Cardinal; var Created, Finished, Kernel, User: Int64): Boolean;
  external 'GetProcessTimes@kernel32.dll stdcall';
procedure SystemTime(var Value: Int64);
  external 'GetSystemTimeAsFileTime@kernel32.dll stdcall';
function Token(H, Access: Cardinal; var Value: Cardinal): Boolean;
  external 'OpenProcessToken@advapi32.dll stdcall';
function TokenUser(H, Kind: Cardinal; var Value: TUserBuffer; Size: Cardinal; var Count: Cardinal): Boolean;
  external 'GetTokenInformation@advapi32.dll stdcall';
function TokenSession(H, Kind: Cardinal; var Value: Cardinal; Size: Cardinal; var Count: Cardinal): Boolean;
  external 'GetTokenInformation@advapi32.dll stdcall';
function SameSid(A, B: Cardinal): Boolean;
  external 'EqualSid@advapi32.dll stdcall';
function ImageName(H, Flags: Cardinal; Text: String; var Count: Cardinal): Boolean;
  external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function OpenImage(Path: String; Access, Share, Security, Mode, Flags, Template: Cardinal): Cardinal;
  external 'CreateFileW@kernel32.dll stdcall';
function FinalName(H: Cardinal; Text: String; Size, Flags: Cardinal): Cardinal;
  external 'GetFinalPathNameByHandleW@kernel32.dll stdcall';
function FileTimes(H: Cardinal; var Created, Accessed, Written: Int64): Boolean;
  external 'GetFileTime@kernel32.dll stdcall';
function Attributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function DriveKind(Path: String): Cardinal;
  external 'GetDriveTypeW@kernel32.dll stdcall';
function VersionSize(Path: String; var Dummy: Cardinal): Cardinal;
  external 'GetFileVersionInfoSizeW@version.dll stdcall';
function VersionData(Path: String; Dummy, Size: Cardinal; Buffer: String): Boolean;
  external 'GetFileVersionInfoW@version.dll stdcall';
function VersionValue(Data, Key: String; var Address, Count: Cardinal): Boolean;
  external 'VerQueryValueW@version.dll stdcall';
function CopyText(Dest: String; Source, Count: Cardinal): Cardinal;
  external 'lstrcpynW@kernel32.dll stdcall';
function WaitHandle(H, Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseNative(H: Cardinal): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function OpenTransition(Security, Own: Cardinal; Name: String): Cardinal;
  external 'CreateMutexW@kernel32.dll stdcall';
function ReleaseTransition(H: Cardinal): Boolean;
  external 'ReleaseMutex@kernel32.dll stdcall';
function StartMaintenance(Path, Command: String; PA, TA, Inherit, Flags, Env: Cardinal;
  Folder: String; var SI: TStartInfo; var Child: TChild): Boolean;
  external 'CreateProcessW@kernel32.dll stdcall';
function ChildExit(H: Cardinal; var Code: Cardinal): Boolean;
  external 'GetExitCodeProcess@kernel32.dll stdcall';

function KnownName(Name: String): Boolean;
begin
  Result := (CompareText(Name, '{#MyAppName}') = 0) or (CompareText(Name, '{#LegacyAppName}') = 0) or
    (CompareText(Name, 'HyperBatteryMonitor') = 0) or (CompareText(Name, 'HyperXBatteryMonitor') = 0) or
    (CompareText(Name, 'HyperXBatteryTray') = 0);
end;

function Owner(H: Cardinal; var User: TUserBuffer; var Session: Cardinal): Boolean;
var
  T, Count: Cardinal;
begin
  Result := False;
  if not Token(H, 8, T) then Exit;
  try
    Result := TokenUser(T, 1, User, 76, Count) and TokenSession(T, 12, Session, 4, Count);
  finally
    CloseNative(T);
  end;
end;

function DesktopShell: Cardinal;
  external 'GetShellWindow@user32.dll stdcall';
function WindowProcess(Window: Cardinal; var PID: Cardinal): Cardinal;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function LocalFolder(Window, CSIDL, User, Flags: Cardinal; Path: String): Integer;
  external 'SHGetFolderPathW@shell32.dll stdcall';
function OpenRegistration(Root: Cardinal; Subkey: String; Options, Access: Cardinal; var Key: Cardinal): Integer;
  external 'RegOpenKeyExW@advapi32.dll stdcall';
function CloseRegistration(Key: Cardinal): Integer;
  external 'RegCloseKey@advapi32.dll stdcall';

function VersionField(const Buffer, Key: String): String;
var
  Address, Count: Cardinal;
begin
  Result := '';
  if not (VersionValue(Buffer, '\StringFileInfo\000004b0\' + Key, Address, Count) or
          VersionValue(Buffer, '\StringFileInfo\040904b0\' + Key, Address, Count) or
          VersionValue(Buffer, '\StringFileInfo\040904e4\' + Key, Address, Count)) then Exit;
  if (Count < 2) or (Count > 260) then Exit;
  Result := StringOfChar(' ', Count);
  if CopyText(Result, Address, Count) = 0 then Result := ''
  else SetLength(Result, Count - 1);
end;

function LocalPath(const Path: String): Boolean;
var
  Item: String;
  Attr: Cardinal;
  Err: Integer;
begin
  Result := False;
  if (Copy(Path, 2, 2) <> ':\') or (DriveKind(Copy(Path, 1, 3)) <> 3) then Exit;
  Item := Path;
  while Length(Item) > 3 do
  begin
    Attr := Attributes(Item);
    if Attr = $FFFFFFFF then
    begin
      Err := DLLGetLastError;
      if (Err <> 2) and (Err <> 3) then Exit;
    end
    else if (Attr and $400) <> 0 then Exit;
    Item := ExtractFileDir(Item);
  end;
  Result := True;
end;

function Inspect(H: Cardinal; const Name: String; SnapshotTime: Int64): String;
var
  Created, Finished, Kernel, U, Birth, Accessed, Written: Int64;
  Peer, Self: TUserBuffer;
  Session, OwnSession, Count, Image, Dummy, Size: Cardinal;
  Path, Native, FinalPath, Buffer, Product, Original: String;
begin
  Result := Unverified;
  if not ProcessTimes(H, Created, Finished, Kernel, U) or (Created <= 0) or
     (Created > SnapshotTime) or not Owner(H, Peer, Session) or not Owner($FFFFFFFF, Self, OwnSession) then Exit;
  Count := 32768;
  Path := StringOfChar(' ', Count);
  if not ImageName(H, 0, Path, Count) then Exit;
  SetLength(Path, Count);
  if (CompareText(ExtractFileName(Path), Name) <> 0) or not LocalPath(Path) then Exit;
  Image := OpenImage(Path, $80000000, 1, 0, 3, 0, 0);
  if Image = $FFFFFFFF then Exit;
  try
    Count := 32768;
    Native := StringOfChar(' ', Count);
    FinalPath := StringOfChar(' ', Count);
    if not ImageName(H, 1, Native, Count) or (FinalName(Image, FinalPath, 32768, 2) <> Count) or
       (Copy(Native, 1, Count) <> Copy(FinalPath, 1, Count)) or
       not FileTimes(Image, Birth, Accessed, Written) or (Birth > Created) or (Written > Created) then Exit;
    Size := VersionSize(Path, Dummy);
    if (Size = 0) or (Size > 1048576) then Exit;
    Buffer := StringOfChar(' ', Size);
    if not VersionData(Path, 0, Size, Buffer) then Exit;
    Product := VersionField(Buffer, 'ProductName');
    Original := VersionField(Buffer, 'OriginalFilename');
    if (Product = '') or (Original = '') or (WaitHandle(H, 0) <> 258) then Exit;
    if KnownName(Product) and KnownName(ChangeFileExt(Original, '')) then
    begin
      if not SameSid(Peer.Sid, Self.Sid) then Exit;
      Log('HBM process in session ' + IntToStr(Session) + '. Exit via tray before retrying.');
      Result := ClosePeer;
    end
    else if not KnownName(Product) and not KnownName(ChangeFileExt(Original, '')) and
            (CompareText(ExtractFileDir(Path), ExpandConstant('{app}')) <> 0) then
      Result := '';
  finally
    CloseNative(Image);
  end;
end;

function Inventory: String;
var
  S, H: Cardinal;
  E: TProcessEntry;
  Name, Reason, SessionPath: String;
  I, Err: Integer;
  Stamp, NowTime: Int64;
begin
  Result := Unverified;
  if SeenProcess <> 0 then
  begin
    if WaitHandle(SeenProcess, 0) <> 0 then Exit;
    CloseNative(SeenProcess);
    SeenProcess := 0;
  end;
  if not LocalPath(ExpandConstant('{app}')) then Exit;
  SessionPath := ExpandConstant('{localappdata}\{#MyAppName}\detailed-capture-session.json');
  if not LocalPath(SessionPath) then Exit;
  if Attributes(SessionPath) <> $FFFFFFFF then
  begin
    Result := 'A capture record still exists. Keep it intact. Do not restart an old copy. Contact support before upgrading.';
    Exit;
  end;
  Err := DLLGetLastError;
  if (Err <> 2) and (Err <> 3) then Exit;
  SystemTime(Stamp);
  S := Snapshot(2, 0);
  if S = $FFFFFFFF then Exit;
  try
    E.Size := 556;
    if not FirstProcess(S, E) then Exit;
    repeat
      Name := '';
      for I := 0 to 259 do
      begin
        if E.Image[I] = #0 then Break;
        Name := Name + E.Image[I];
      end;
      if (CompareText(ExtractFileExt(Name), '.exe') = 0) and KnownName(ChangeFileExt(Name, '')) then
      begin
        H := ProcessHandle($101000, 0, E.PID);
        if H = 0 then Exit;
        try
          Reason := Inspect(H, Name, Stamp);
          if Reason <> '' then
          begin
            if Reason = ClosePeer then
            begin
              SeenProcess := H;
              H := 0;
            end;
            Result := Reason;
            Exit;
          end;
        finally
          if H <> 0 then CloseNative(H);
        end;
      end;
    until not NextProcess(S, E);
    if DLLGetLastError <> 18 then Exit;
    SystemTime(NowTime);
    if (NowTime >= Stamp) and (NowTime - Stamp <= 30000000) then Result := '';
  finally
    CloseNative(S);
  end;
end;

{ Only ERROR_FILE_NOT_FOUND establishes absence. Never read an installation path. }
function Registration(Root, View: Cardinal): Integer;
var
  Key: Cardinal;
begin
  Result := -1;
  case OpenRegistration(Root, PreviousUninstallSubkey, 0, View or 1, Key) of
    0: begin
      CloseRegistration(Key);
      Result := 1;
    end;
    2: Result := 0;
  end;
end;

function MatchingScope(Machine: Boolean; UserKey, Machine32, Machine64: Integer): Boolean;
begin
  Result := (UserKey >= 0) and (Machine64 >= 0) and
    (Machine32 = 0) and ((Machine and (UserKey = 0)) or (not Machine and (Machine64 = 0)));
end;

function VerifyContext: String;
var
  T, Elevated, Count, Session, ShellSession, PID, Shell: Cardinal;
  User, Desktop: TUserBuffer;
  Folder: String;
  UserKey, Machine32, Machine64: Integer;
begin
  Result := 'Cannot verify the original account, session or profile. Start Setup normally from your signed-in desktop.';
  if not Token($FFFFFFFF, 8, T) then Exit;
  try
    if not TokenSession(T, 20, Elevated, 4, Count) or (Count <> 4) then Exit;
    { The token must match the selected scope. An all-users Setup never starts HBM or touches profile data. }
    if IsAdminInstallMode then
    begin
      if (Elevated = 0) or not IsAdmin then
      begin
        Result := 'Installing for all users requires administrator approval. Start Setup again and approve the Windows prompt.';
        Exit;
      end;
    end
    else if (Elevated <> 0) or IsAdmin then
    begin
      Result := 'Setup is running as administrator, but the current-user installation must run without elevation. Close Setup and open it with a normal double-click.';
      Exit;
    end;
    if IsAdminInstallMode then
      Result := 'Cannot verify the signed-in desktop account. To install for all users, approve the Windows prompt with the same account that is signed in to Windows.';
    if not TokenUser(T, 1, User, 76, Count) or not TokenSession(T, 12, Session, 4, Count) or
       (Session = 0) or (WindowProcess(DesktopShell, PID) = 0) then Exit;
    Shell := ProcessHandle($101000, 0, PID);
    if Shell = 0 then Exit;
    try
      if not Owner(Shell, Desktop, ShellSession) or (Session <> ShellSession) or
         not SameSid(User.Sid, Desktop.Sid) or (WaitHandle(Shell, 0) <> 258) then Exit;
      if OriginalShell = 0 then
      begin
        OriginalShell := Shell;
        OriginalPID := PID;
        Shell := 0;
      end
      else if (PID <> OriginalPID) or (WaitHandle(OriginalShell, 0) <> 258) then Exit;
    finally
      if Shell <> 0 then CloseNative(Shell);
    end;
    Folder := StringOfChar(' ', 260);
    if LocalFolder(0, $1C, 0, 0, Folder) <> 0 then Exit;
    if Pos(#0, Folder) = 0 then Exit;
    SetLength(Folder, Pos(#0, Folder) - 1);
    if (Folder = '') or not LocalPath(Folder) or (CompareText(Folder, ExpandConstant('{localappdata}')) <> 0) then Exit;
  finally
    CloseNative(T);
  end;
  Result := 'Cannot verify a matching installation scope. Keep the existing scope and contact support.';
  if not IsWin64 then Exit;
  UserKey := Registration($80000001, 0);
  Machine32 := Registration($80000002, $200);
  Machine64 := Registration($80000002, $100);
  Log(Format('Registration states (HKCU, HKLM32, HKLM64): %d, %d, %d', [UserKey, Machine32, Machine64]));
  if not MatchingScope(IsAdminInstallMode, UserKey, Machine32, Machine64) then Exit;
  if IsAdminInstallMode <> IsAdmin then Exit;
  if (VerifiedFolder <> '') and (CompareText(VerifiedFolder, Folder) <> 0) then Exit;
  VerifiedFolder := Folder;
  Result := '';
end;

function InitializeSetup: Boolean;
var
  I: Integer;
  P, Reason: String;
begin
  Log('Skipping previous-folder cleanup and extra close requests because file ownership cannot be verified.');
  Reason := VerifyContext;
  for I := 1 to ParamCount do
  begin
    P := ParamStr(I);
    if Copy(P, 1, 1) = '-' then P[1] := '/';
    if (CompareText(P, '/CloseApplications') = 0) or (CompareText(P, '/ForceCloseApplications') = 0) or
       (CompareText(P, '/RestartApplications') = 0) or (CompareText(Copy(P, 1, 9), '/LoadInf=') = 0) or
       (CompareText(Copy(P, 1, 9), '/SaveInf=') = 0) then
      Reason := 'Remove close/restart overrides and INF parameters. Setup never closes applications.';
  end;
  Result := Reason = '';
  if not Result then
  begin
    Log(Reason);
    if not WizardSilent then MsgBox(Reason, mbError, MB_OK);
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := not CheckForMutexes('{#MyAppMutexName}');
  if not Result then
  begin
    Log(ClosePeer);
    if not UninstallSilent then MsgBox(ClosePeer, mbError, MB_OK);
  end;
end;

{ Silent Setup simulates Next. A refusal here exits before the engine prepares the target. }
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if not WizardSilent or (CurPageID <> wpReady) then Exit;
  Refused := True;
  try
    Result := (VerifyContext = '') and (Inventory = '');
  except
    Result := False;
  end;
  Refused := not Result;
  if Refused then Log(Unverified);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  repeat
    try
      Result := VerifyContext;
      if Result = '' then Result := Inventory;
    except
      Result := Unverified;
    end;
    if Result = '' then Exit;
    Log(Result);
    if WizardSilent then
    begin
      { Inno displays Prepare errors even in silent mode without /SUPPRESSMSGBOXES.
        Latch the refusal for the fatal ssInstall callback before PerformInstall. }
      Refused := True;
      Result := '';
      Exit;
    end;
  until MsgBox(Result, mbError, MB_RETRYCANCEL) <> IDRETRY;
end;

function ContinueTransition: Boolean;
var
  Reason: String;
begin
  Result := not Refused;
  if not Installing or Refused then Exit;
  Refused := True;
  try
    Reason := Inventory;
  except
    Reason := Unverified;
  end;
  Refused := Reason <> '';
  Result := not Refused;
  if Refused then Log(Reason);
end;

procedure Unlock;
begin
  if TransitionLock = 0 then Exit;
  ReleaseTransition(TransitionLock);
  CloseNative(TransitionLock);
  TransitionLock := 0;
end;

function PinPackageFile(const Path, Hash: String): Cardinal;
begin
  Result := OpenImage(Path, $80000000, 1, 0, 3, 0, 0);
  if Result = $FFFFFFFF then RaiseException(Partial);
  try
    if not LocalPath(Path) or (CompareText(GetSHA256OfFile(Path), Hash) <> 0) then RaiseException(Partial);
  except
    CloseNative(Result);
    RaiseException(Partial);
  end;
end;

procedure PinInstalledPackage;
var
  Path: String;
begin
  Path := ExpandConstant('{app}\{#MyAppExeName}');
  PinnedHost := PinPackageFile(Path, '{#GetSHA256OfFile(MyPublishDir + "\" + MyAppExeName)}');
  PinnedLibrary := PinPackageFile(ChangeFileExt(Path, '.dll'), '{#GetSHA256OfFile(MyPublishDir + "\Hyper Battery Monitor.dll")}');
end;

{ HBM migrates each profile at its first normal start. Never run it from the elevated Setup. }
function CompleteAllUsers: Boolean;
begin
  Result := False;
  if not IsAdminInstallMode or (VerifyContext <> '') then Exit;
  PinInstalledPackage;
  Result := ContinueTransition;
end;

function ExecuteMaintenanceArgument(const Argument: String): Boolean;
var
  Path, Command: String;
  Code: Cardinal;
  SI: TStartInfo;
  Child: TChild;
begin
  Result := False;
  if IsAdminInstallMode or (VerifyContext <> '') then Exit;
  Path := ExpandConstant('{app}\{#MyAppExeName}');
  PinInstalledPackage;
  if not ContinueTransition then Exit;
  Command := '"' + Path + '" ' + Argument;
  SI.Size := 68;
  Unlock;
  { Setup and child share the verified non-elevated token. The child acquires its own gate. }
  if not StartMaintenance(Path, Command, 0, 0, 0, $08000000, 0, ExpandConstant('{app}'), SI, Child) then Exit;
  CloseNative(Child.Thread);
  try
    if WaitHandle(Child.Process, 60000) <> 0 then
    begin
      Log('Maintenance exit not verified. It may still be running. Wait before retrying.');
      Exit;
    end;
    Result := ChildExit(Child.Process, Code) and (Code = 0);
    if Result then Result := (VerifyContext = '') and ContinueTransition;
    if not Result then Log('Maintenance failed. ' + ClosePeer);
  finally
    CloseNative(Child.Process);
  end;
end;

function CanLaunch: Boolean;
begin
  Result := Completed and not Refused;
  if not Result then Exit;
  Refused := True;
  try
    Result := (VerifyContext = '') and (PinnedHost <> 0) and (PinnedLibrary <> 0) and
      LocalPath(ExpandConstant('{app}')) and
      (CompareText(GetSHA256OfFile(ExpandConstant('{app}\{#MyAppExeName}')),
        '{#GetSHA256OfFile(MyPublishDir + "\" + MyAppExeName)}') = 0) and
      (CompareText(GetSHA256OfFile(ExpandConstant('{app}\Hyper Battery Monitor.dll')),
        '{#GetSHA256OfFile(MyPublishDir + "\Hyper Battery Monitor.dll")}') = 0);
  except
    Result := False;
  end;
  Refused := not Result;
  if Refused then Log(Partial);
end;

{ Setup cannot prove that an elevated session would launch HBM without elevation. }
function CanOfferLaunch: Boolean;
begin
  Result := not IsAdminInstallMode and CanLaunch;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    if Refused then Abort;
    if VerifyContext <> '' then
    begin
      Log('Account or installation scope could not be reverified. No transition authorized.');
      if not WizardSilent then MsgBox(Unverified, mbError, MB_OK);
      Abort;
    end;
    TransitionLock := OpenTransition(0, 0, GateName);
    if (TransitionLock = 0) or (WaitHandle(TransitionLock, 0) <> 0) then
    begin
      Log(Unverified);
      if not WizardSilent then MsgBox(Unverified, mbError, MB_OK);
      Abort;
    end;
    Installing := True;
    if not ContinueTransition then
    begin
      if not WizardSilent then MsgBox(Unverified, mbError, MB_OK);
      Abort;
    end;
  end;
  if CurStep <> ssPostInstall then Exit;
  try
    if not ContinueTransition then Exit;
    try
      if IsAdminInstallMode then
        Completed := CompleteAllUsers
      else if WizardIsTaskSelected('{#CleanInstallTaskName}') then
        Completed := ExecuteMaintenanceArgument('{#ResetUserDataArgument}')
      else
        Completed := ExecuteMaintenanceArgument('{#MigrateUserDataArgument}');
    except
      Completed := False;
    end;
  finally
    Unlock;
    if not Completed then
    begin
      Log(Partial);
      if not WizardSilent then MsgBox(Partial, mbError, MB_OK);
    end;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if CanLaunch then Result := 0 else Result := 9;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and not Completed then
    WizardForm.FinishedLabel.Caption := Partial
  else if (CurPageID = wpFinished) and IsAdminInstallMode then
    WizardForm.FinishedLabel.Caption := 'Hyper Battery Monitor is installed for all users. Open it from the Start menu. Your settings and battery history were not changed by Setup.';
end;

procedure DeinitializeSetup;
begin
  Unlock;
  if OriginalShell <> 0 then CloseNative(OriginalShell);
  if PinnedLibrary <> 0 then CloseNative(PinnedLibrary);
  if PinnedHost <> 0 then CloseNative(PinnedHost);
  if SeenProcess <> 0 then CloseNative(SeenProcess);
end;
