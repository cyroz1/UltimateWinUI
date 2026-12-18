; UltimateWinUI installer (Inno Setup 6)
; Build: iscc /DAppVersion=1.0.4 /DPublishDir=<dotnet publish output> UltimateWinUI.iss
; CI passes both defines; the defaults below work for a local publish to ..\artifacts\publish\win-x64
;
; Needs Inno Setup 6.3 or newer: x64compatible (the default ArchAllowed)
; does not exist in earlier versions, so an older ISCC cannot compile
; this script at all. CI pins 6.7.1.

#ifndef AppVersion
  #define AppVersion "1.0.4"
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
; Elevated scratch space, created here so the [Run] step below can lock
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
; Restrict the ProgramData tree to SYSTEM and Administrators. This entry
; has no postinstall flag, so Inno runs it while the install is still
; finishing, strictly before the postinstall launch below, and it also
; runs for silent installs.
;
; Three steps, because /inheritance:r alone is not enough against a
; pre-planted tree:
;   1. takeown /A  - a pre-planted directory would be owned by whoever
;      planted it, and an owner always keeps WRITE_DAC no matter what
;      the DACL says, so they could grant themselves access back.
;   2. icacls /reset /T - drops explicit ACL entries someone already
;      put on the tree; /inheritance:r only removes inherited ones.
;   3. icacls /inheritance:r /grant:r - the final DACL on the root,
;      which work\ and Staging\ then inherit.
; SIDs instead of account names because "Administrators" is localized
; on non-English Windows: S-1-5-18 is SYSTEM, S-1-5-32-544 is the
; built-in Administrators group. The steps are chained with & so a
; takeown that has nothing to do (or a localized /D prompt answer it
; rejects) cannot stop the icacls steps from running.
Filename: "{cmd}"; Parameters: "/C takeown /F ""{commonappdata}\UltimateWinUI"" /A /R /D Y >nul 2>&1 & icacls ""{commonappdata}\UltimateWinUI"" /reset /T /C /Q & icacls ""{commonappdata}\UltimateWinUI"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" /grant:r ""*S-1-5-32-544:(OI)(CI)F"" /Q"; StatusMsg: "Restricting the UltimateWinUI data directory..."; Flags: runhidden waituntilterminated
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
; Staging holds downloaded drivers and other payloads, some of them
; large, plus whatever a crashed script left mid-extraction. work holds
; per-run script files a crash may have left behind. Neither is user
; data worth keeping, and leaving an admin-only tree full of executables
; after uninstall would be worse than deleting it.
Type: filesandordirs; Name: "{commonappdata}\UltimateWinUI"
; Per-user settings, applied state and logs under
; %LocalAppData%\UltimateWinUI are deliberately NOT deleted: the
; uninstaller runs elevated and cannot reliably know which users have
; them, and they are what makes a reinstall remember the user's theme
; and last-applied tweaks. README says so.
