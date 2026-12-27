; UltimateWinUI installer (Inno Setup 6)
; Build: iscc /DAppVersion=1.0.6 /DPublishDir=<dotnet publish output> UltimateWinUI.iss
; CI passes both defines; the defaults below work for a local publish to ..\artifacts\publish\win-x64
;
; Needs Inno Setup 6.3 or newer: x64compatible (the default ArchAllowed)
; does not exist in earlier versions, so an older ISCC cannot compile
; this script at all. CI pins 6.7.1.

#ifndef AppVersion
  #define AppVersion "1.0.6"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif
#ifndef OutName
  #define OutName "UltimateWinUI-Setup-" + AppVersion
#endif
#ifndef ArchAllowed
  #define ArchAllowed "x64compatible"
#endif
#ifndef In64Bit
  #define In64Bit "x64compatible"
#endif

[Setup]
SetupIconFile=..\src\UltimateWinUI\Assets\UltimateWinUI.ico
AppId={{8F3B0C6A-9A41-4E2E-B5E7-3C2D1A0F9E77}
AppName=UltimateWinUI
AppVersion={#AppVersion}
AppPublisher=UltimateWinUI contributors
DefaultDirName={autopf}\UltimateWinUI
DefaultGroupName=UltimateWinUI
DisableProgramGroupPage=yes
; The install directory is a security boundary, not a preference.
; consent.json (the Advanced confirmation and restore point flags) and
; the tweak catalog live next to the executable, and the app trusts them
; because only administrators can write to Program Files. Letting the
; user pick, say, a folder under their profile would make both files
; writable by any medium-integrity process of that user, which could
; then remove the confirmation dialog or plant script text the elevated
; app would run. Keep the location fixed.
DisableDirPage=yes
; UsePreviousAppDir is left at its default (yes) on purpose for now, and
; the README says what that means: a fresh install lands in Program
; Files, but an upgrade of an old install that someone put in a custom
; folder stays in that folder. Forcing a move would strand the old
; consent.json and settings story, so that call belongs to the maintainer.
OutputBaseFilename={#OutName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
; Matches TargetPlatformMinVersion in the csproj (Windows 10 1809).
; Without this the installer would happily install onto a Windows the
; app cannot start on.
MinVersion=10.0.17763
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#In64Bit}
UninstallDisplayIcon={app}\UltimateWinUI.exe

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"

[Dirs]
; Elevated scratch space, created here so the [Code] lockdown below can lock
; it down before the app ever runs:
;   work\    per-run script files the Runner executes elevated
;   Staging\ payloads tweak scripts download, extract and execute
;            (tools/hardening.py points them here)
; The app and the scripts still create these on demand and restrict the
; ACL themselves, so this is not the only line of defense. What the
; installer adds is that the directories exist with the right owner and
; ACL from the start, instead of the first elevated run discovering a
; directory tree some unelevated process pre-planted under ProgramData.
;
; No Permissions parameter here on purpose: Inno's Permissions only adds
; ACL entries, it cannot remove inherited or pre-existing ones, so it
; would leave Users with the access ProgramData grants by default.
Name: "{commonappdata}\UltimateWinUI"
Name: "{commonappdata}\UltimateWinUI\work"
Name: "{commonappdata}\UltimateWinUI\Staging"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\UltimateWinUI"; Filename: "{app}\UltimateWinUI.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\UltimateWinUI"; Filename: "{app}\UltimateWinUI.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
; The ProgramData lockdown runs in [Code] (PrepareToInstall), which
; checks the icacls exit codes and reads the ACL back. A [Run] entry
; here could fail at every step and the install would still say it
; succeeded.
Filename: "{app}\UltimateWinUI.exe"; Description: "Launch UltimateWinUI"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; consent.json is written by the app, not the installer, so Inno would
; otherwise leave it behind and a reinstall would silently inherit the
; old answer to "confirm before Advanced tweaks". The .bad-* copies are
; corrupt consent files the app set aside, and .tmp-* are leftovers from
; an interrupted atomic write.
Type: files; Name: "{app}\consent.json"
Type: files; Name: "{app}\consent.json.bad-*"
Type: files; Name: "{app}\consent.json.tmp-*"
; The ProgramData tree is deleted in [Code], not here, because a pending
; Safe Mode RunOnce entry can still point into Staging and a blind
; filesandordirs delete would strand the PC in Safe Mode. See
; CurUninstallStepChanged.
; Per-user settings, applied state and logs under
; %LocalAppData%\UltimateWinUI are deliberately NOT deleted: the
; uninstaller runs elevated and cannot reliably know which users have
; them, and they are what makes a reinstall remember the user's theme
; and last-applied tweaks. README says so.

[Code]
// The ProgramData tree gets locked down and verified here rather than in
// a [Run] entry, because [Run] cannot look at an exit code. The old
// chained command could fail at every step and the install still
// reported success, leaving elevated scripts staged in a directory any
// user could write to.

var
  LockdownError: String;

function AclSddl(const Path: String): String;
var
  ScriptFile: String;
  OutFile: String;
  ResultCode: Integer;
  Sddl: AnsiString;
begin
  Result := '';
  ScriptFile := ExpandConstant('{tmp}\ultimatewinui-acl.ps1');
  OutFile := ExpandConstant('{tmp}\ultimatewinui-acl.txt');
  DeleteFile(OutFile);
  // A script file rather than -Command, because quoting a pipeline
  // through Exec is where the first version of this died. SDDL on
  // purpose: account names are localized, SDDL is not. The .NET call
  // rather than Get-Acl, because an installer launched from PowerShell 7
  // inherits a PSModulePath that stops Windows PowerShell loading its
  // own security module, which the smoke test demonstrated.
  SaveStringToFile(ScriptFile,
    'param([string]$Path, [string]$Out)' + #13#10 +
    'try {' + #13#10 +
    '  $all = [System.Security.AccessControl.AccessControlSections]::All' + #13#10 +
    '  $acl = New-Object System.Security.AccessControl.DirectorySecurity($Path, $all)' + #13#10 +
    '  $sddl = $acl.GetSecurityDescriptorSddlForm($all)' + #13#10 +
    '  Set-Content -LiteralPath $Out -Value $sddl -Encoding Ascii' + #13#10 +
    '} catch {' + #13#10 +
    '  Set-Content -LiteralPath $Out -Value ("ERROR: " + $_.Exception.Message) -Encoding Ascii' + #13#10 +
    '  exit 1' + #13#10 +
    '}' + #13#10, False);
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptFile +
      '" -Path "' + Path + '" -Out "' + OutFile + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    LockdownError := 'UltimateWinUI could not start Windows PowerShell to read ' +
      'back the access control list on ' + Path + '.';
    Exit;
  end;
  if LoadStringFromFile(OutFile, Sddl) then
    Result := Trim(String(Sddl));
  if (ResultCode <> 0) or (Result = '') or (Pos('ERROR:', Result) = 1) then
  begin
    LockdownError := 'UltimateWinUI could not read back the access control list ' +
      'on ' + Path + ' (exit code ' + IntToStr(ResultCode) + ': ' + Result +
      '), so it cannot prove the directory is restricted.';
    Result := '';
  end;
end;

procedure CheckRestricted(const Path: String; const RequireProtected: Boolean);
var
  Sddl: String;
begin
  if LockdownError <> '' then
    Exit;
  Sddl := AclSddl(Path);
  if Sddl = '' then
    Exit;
  Log('ACL on ' + Path + ': ' + Sddl);
  // SY is SYSTEM, BA the built-in Administrators, BU Users, WD Everyone
  // and AU Authenticated Users. An owner keeps WRITE_DAC whatever the
  // DACL says, so the owner matters as much as the grants.
  if (Pos('O:BA', Sddl) = 0) and (Pos('O:SY', Sddl) = 0) then
    LockdownError := Path + ' is not owned by Administrators or SYSTEM after ' +
      'lockdown (' + Sddl + '). Delete the folder and run the installer again.'
  else if RequireProtected and (Pos('D:P', Sddl) = 0) then
    LockdownError := Path + ' still inherits permissions from ProgramData after ' +
      'lockdown (' + Sddl + '). Delete the folder and run the installer again.'
  else if (Pos(';;;SY)', Sddl) = 0) or (Pos(';;;BA)', Sddl) = 0) or
     (Pos(';;;BU)', Sddl) > 0) or (Pos(';;;WD)', Sddl) > 0) or
     (Pos(';;;AU)', Sddl) > 0) or (Pos(';;;S-1-5-32-545)', Sddl) > 0) or
     (Pos(';;;S-1-1-0)', Sddl) > 0) then
    LockdownError := Path + ' is not restricted to SYSTEM and Administrators ' +
      'after lockdown (' + Sddl + '). Delete the folder and run the installer again.';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Root: String;
  ResultCode: Integer;
begin
  // This runs before any file is installed, and returning a message here
  // is what actually stops the install with a failure exit code. An
  // exception in CurStepChanged after the files landed did neither: the
  // smoke test caught setup reporting success with the uninstall entry
  // rolled back and the app still on disk.
  Root := ExpandConstant('{commonappdata}\UltimateWinUI');
  LockdownError := '';
  ForceDirectories(Root + '\work');
  ForceDirectories(Root + '\Staging');
  // Three steps, because /inheritance:r alone is not enough against a
  // pre-planted tree:
  //   1. takeown /A  - a pre-planted directory would be owned by whoever
  //      planted it, and an owner always keeps WRITE_DAC no matter what
  //      the DACL says, so they could grant themselves access back.
  //   2. icacls /reset /T - drops explicit ACL entries someone already
  //      put on the tree; /inheritance:r only removes inherited ones.
  //   3. icacls /inheritance:r /grant:r - the final DACL on the root,
  //      which work\ and Staging\ then inherit.
  // SIDs instead of account names because "Administrators" is localized
  // on non-English Windows. takeown stays best effort, since it can
  // reject its own localized /D answer when there is nothing to take,
  // but the verification below is what decides whether this worked.
  Exec(ExpandConstant('{cmd}'),
    '/C takeown /F "' + Root + '" /A /R /D Y >nul 2>&1',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Log('takeown exited with ' + IntToStr(ResultCode) + ' (best effort).');
  if not Exec(ExpandConstant('{sys}\icacls.exe'),
      '"' + Root + '" /reset /T /C /Q',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    LockdownError := 'icacls could not reset the permissions on ' + Root +
      ' (exit code ' + IntToStr(ResultCode) + '). The app stages elevated ' +
      'scripts there, so nothing has been installed.'
  else if not Exec(ExpandConstant('{sys}\icacls.exe'),
      '"' + Root + '" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" ' +
      '/grant:r "*S-1-5-32-544:(OI)(CI)F" /Q',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    LockdownError := 'icacls could not restrict ' + Root + ' to SYSTEM and ' +
      'Administrators (exit code ' + IntToStr(ResultCode) + '). The app ' +
      'stages elevated scripts there, so nothing has been installed.';
  CheckRestricted(Root, True);
  CheckRestricted(Root + '\work', False);
  CheckRestricted(Root + '\Staging', False);
  Result := LockdownError;
end;

// Uninstall has one trap in it. Several tweaks (DDU, the Defender and
// Services scripts) stage a script under Staging\<guid>, point a RunOnce
// entry at it, and reboot into Safe Mode, where that script is also what
// brings Windows back out. Deleting the whole tree while such a reboot
// is still pending would strand the PC in Safe Mode with nothing to run.
// So the uninstaller reads the RunOnce keys first and keeps any staged
// or work directory an entry still points at, deleting everything else.

var
  KeptForRunOnce: String;

function CollectRunOnce(const RootKey: Integer; const SubKey: String): String;
var
  Names: TArrayOfString;
  I: Integer;
  Value: String;
begin
  Result := '';
  if RegGetValueNames(RootKey, SubKey, Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if RegQueryStringValue(RootKey, SubKey, Names[I], Value) then
        Result := Result + #10 + Value;
end;

function RunOnceReferences: String;
begin
  Result := Lowercase(
    CollectRunOnce(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce') +
    CollectRunOnce(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce') +
    CollectRunOnce(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce'));
end;

procedure DeleteUnreferencedChildren(const Dir: String; const References: String;
  const RecordKept: Boolean);
var
  FindRec: TFindRec;
  Full: String;
begin
  if not DirExists(Dir) then
    Exit;
  if FindFirst(Dir + '\*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          Full := Dir + '\' + FindRec.Name;
          if Pos(Lowercase(Full), References) > 0 then
          begin
            Log('Keeping ' + Full + ': a RunOnce entry still points at it.');
            if RecordKept then
              KeptForRunOnce := KeptForRunOnce + Full + #13#10;
          end
          else if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            DelTree(Full, True, True, True)
          else
            DeleteFile(Full);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
  // Fails harmlessly when something above was kept.
  RemoveDir(Dir);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Root: String;
  References: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  Root := ExpandConstant('{commonappdata}\UltimateWinUI');
  if not DirExists(Root) then
    Exit;
  References := RunOnceReferences;
  KeptForRunOnce := '';
  if Pos(Lowercase(Root), References) = 0 then
  begin
    DelTree(Root, True, True, True);
    Exit;
  end;
  DeleteUnreferencedChildren(Root + '\work', References, True);
  DeleteUnreferencedChildren(Root + '\Staging', References, True);
  // work and Staging match here whenever a child of theirs was kept,
  // since the reference contains their path too. They are not recorded
  // again; the folder that matters already was.
  DeleteUnreferencedChildren(Root, References, False);
  RemoveDir(Root);
  if KeptForRunOnce <> '' then
  begin
    Log('Kept for a pending RunOnce step: ' + KeptForRunOnce);
    if not UninstallSilent then
      MsgBox('UltimateWinUI kept these folders:' + #13#10#13#10 + KeptForRunOnce + #13#10 + 'A tweak you ran has scheduled one of the scripts in there to ' +
        'run at the next restart, most likely a Safe Mode step that also brings ' +
        'Windows back out of Safe Mode. Deleting it now could leave the PC stuck ' +
        'there. Restart to let it finish, then delete ' + Root + ' by hand.',
        mbInformation, MB_OK);
  end;
end;
