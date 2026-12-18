# UltimateWinUI

A native **WinUI 3** front end for the [FR33THY Ultimate](https://github.com/FR33THYFR33THY/Ultimate)
Windows optimization script library, styled after the Windows Settings app
(the same idea as the AtlasOS toolbox, but for this script library).

![status](https://img.shields.io/badge/platform-Windows%2010%2F11-blue)

## Install

Download an installer from the [latest release](https://github.com/cyroz1/UltimateWinUI/releases):

- **`UltimateWinUI-x64-Setup-<version>.exe`** for a normal Intel or AMD PC.
- **`UltimateWinUI-arm64-Setup-<version>.exe`** for Windows on ARM (Snapdragon
  and friends). The x64 installer would also install there under emulation,
  but the ARM64 one is native and it is the one that knows which tweaks need
  an ARM64 replacement, so use it. See [ARM64](#arm64) for what those
  replacements do and do not do.

You need Windows 10 1809 (build 17763) or later. The app is self-contained,
so there is no .NET or Windows App SDK runtime to install first.

**The installers are not code-signed.** There is no signing certificate for
this project, so Windows SmartScreen will most likely show "Windows protected
your PC" the first time you run one. Getting past it is More info, then Run
anyway. That warning is Windows saying it does not recognize the publisher,
which is true, so check the file before you trust it: every release attaches
`SHA256SUMS.txt` and prints the same checksums in the release notes.

```powershell
Get-FileHash .\UltimateWinUI-x64-Setup-<version>.exe -Algorithm SHA256
```

Compare that hash with the release's `SHA256SUMS.txt`. Releases also carry a
GitHub build provenance attestation, which ties the installer bytes to the
workflow run and commit that built them. A checksum published next to a file
cannot do that, since anyone who can replace the file can replace the checksum
too.

```powershell
gh attestation verify .\UltimateWinUI-x64-Setup-<version>.exe --repo cyroz1/UltimateWinUI
```

**Administrator rights, every time.** Installing needs admin, and so does
launching the app, so expect a UAC prompt on every start. That is deliberate:
the tweak scripts need elevation, and running the app elevated is what lets
them run hidden with their output in the Logs page instead of each one
relaunching itself into a visible PowerShell window.

The installer does not offer a choice of folder. It always installs to
`Program Files\UltimateWinUI`, because the tweak catalog and `consent.json`
(the Advanced confirmation and restore point flags) live next to the
executable, and the app trusts them precisely because only administrators can
write there. A folder under your profile would quietly remove that
protection.

**There is no update check.** The app never phones home to see whether a newer
version exists, and it will not tell you when one ships. Updating means
downloading a newer installer yourself and running it over the top. The only
network traffic the app causes is whatever a tweak script does when you run
it, and some of those scripts do download drivers and tools.

### Uninstalling

Uninstalling removes the app, `consent.json`, and the whole
`%ProgramData%\UltimateWinUI` tree, which is where per-run script files and
downloaded payloads live. Two things stay behind on purpose:

- **Your settings, last-applied state and logs** in
  `%LocalAppData%\UltimateWinUI`. The uninstaller runs elevated and cannot
  reliably know which users have them, and they are what makes a reinstall
  remember your theme and your tweaks. Delete that folder by hand if you want
  them gone.
- **Every tweak you applied.** Uninstalling the front end does not undo
  registry changes, disabled services or removed apps, and it does not delete
  restore points either. Put tweaks back to their default option first if you
  want them reverted.

### Logs and what is in them

Script output goes to the Logs page and to
`%LocalAppData%\UltimateWinUI\logs\app-<date>.log`, one file per day, kept for
30 days. Those files contain whatever the scripts printed, which includes full
paths (so your Windows username), hardware names and registry keys. Read a log
before you paste it into an issue.

## What it does

- **All 104 scripts** from the library, organized in the library's own 8
  categories: Check, Refresh, Setup, Installers, Graphics, Windows, Hardware,
  Advanced.
- **The right control for every tweak**, generated from the script itself:
  - 2+ options -> a **dropdown** + Apply, preselected to the detected or
    last-applied state
  - a script that only opens something -> a **button / link** (settings pages,
    control panel applets, websites, other apps)
  - multi-action scripts -> one button per action
  - scripts with a *Check* option -> a **Check** button that runs it and shows
    the output in Logs
- **State detection.** The catalog generator extracts the registry writes each
  option performs. On launch the app reads those values back from the live
  registry and shows which state a tweak is actually in, for the tweaks that
  have a registry signature to read (45 of the 104 today, and detection only
  reports a state when every value in a signature matches and no other option
  ties it). Detected state is not saved anywhere; the app re-reads the registry
  on every launch, which is the point, since something else may have changed
  those values in the meantime. What does survive restarts is the fallback:
  `state.json` in `%LocalAppData%\UltimateWinUI` remembers the option the app
  last applied successfully, and that is what a tweak shows when the registry
  cannot answer for it. "Last applied" means exactly that, not that the tweak
  is still in that state.
- **No consoles.** The app runs elevated, so scripts never relaunch themselves
  into a visible PowerShell window. Script output is piped into the in-app
  **Logs** page (and a log file). Consoles only exist if you open the log file
  yourself.
- **Safety settings:** a confirmation dialog before running anything from the
  Advanced category (on by default), plus an optional restore point before
  each apply (off by default). Both settings can be changed in Settings.
  Independently of those settings, every Advanced option also carries its
  own confirmation prompt in the catalog, so an Advanced change is never
  applied with no dialog at all. Those two flags are stored in `consent.json`
  in Program Files rather than with your other settings, so a program running
  as you, without admin rights, cannot switch the confirmation dialog off.
  Your theme lives in `%LocalAppData%\UltimateWinUI\settings.json`, where it
  cannot hurt anyone.

## How it works

The app never reimplements tweak logic in C#. `tools/catalog_gen.py` parses
the upstream scripts once and produces `Assets/tweaks.json`:

- folder -> category, file name -> tweak, `Write-Host` menu -> options,
  switch-case bodies -> the script text to run per option
- each option's registry writes become its detection **signature**

That script text is not the upstream text verbatim, and the difference is
worth knowing about. The generator runs every body through the transforms in
`tools/hardening.py` before it writes the catalog: downloads and extractions
that used predictable shared folders like `C:\Windows\Temp` move to a private
per-run directory under `%ProgramData%\UltimateWinUI\Staging`, NVIDIA and AMD
driver downloads get checked for a valid signature from the expected publisher
before the payload is put in place, and Advanced options gain confirmation
text. `tools/arch.py` adds ARM64 replacement bodies on top of that. The tweak
logic itself is upstream's, but if you diff a catalog body against the
original script you will see the hardening, and you should.

One known remainder: downloads that come from the FR33THY "Files" GitHub
release mirror get the private staging treatment but no signature check,
because the scripts themselves do not say who should have signed them and the
mirror, not the vendor, is the source.

At runtime, choosing an option writes its body to a per-run .ps1 under
`%ProgramData%\UltimateWinUI\work`, a directory restricted to SYSTEM and
Administrators, and runs it hidden with Windows PowerShell, elevated, with
stdout/stderr streamed to the log. The original scripts are also bundled under
`Assets/Scripts` untouched. They are there as the reference copy the catalog
was generated from, and they are not what runs.

To refresh the catalog from a newer upstream release:

```powershell
git clone https://github.com/FR33THYFR33THY/Ultimate ..\Ultimate
git -C ..\Ultimate checkout <commit-or-tag-you-are-shipping>
python tools\catalog_gen.py ..\Ultimate src\UltimateWinUI\Assets\Scripts src\UltimateWinUI\Assets\tweaks.json
```

The generator records provenance in the catalog's `upstream` field, and it is
only partly filled in for the catalog that ships today: `treeSha256` holds a
SHA256 digest over every bundled script, while `commit` is `null`. The
generator only records a commit when its input really is a checkout of the
upstream repo, and the committed catalog was regenerated from the bundled
`Assets/Scripts`, so there was no upstream HEAD to name. In other words, the
tree hash tells you exactly which script bytes the catalog came from, and it
does not tell you which upstream commit those bytes belonged to. CI fails if
the committed catalog does not match a regeneration from `Assets/Scripts`, so
the catalog and the bundled scripts cannot drift apart unnoticed, but do not
read that check as proof of a known upstream commit. It is not.

## Build

Requires Windows + the .NET 8 SDK. WinUI 3 cannot be built on Linux/macOS.

```powershell
dotnet publish src\UltimateWinUI\UltimateWinUI.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o artifacts\publish\win-x64
```

Installer, for x64. You need Inno Setup 6.3 or newer, because
`x64compatible` does not exist before that; CI pins 6.7.1.

```powershell
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DAppVersion=1.0.4 /DPublishDir=..\artifacts\publish\win-x64 /DOutName=UltimateWinUI-x64-Setup-1.0.4 /DArchAllowed=x64compatible /DIn64Bit=x64compatible /Oartifacts installer\UltimateWinUI.iss
```

Inno resolves `PublishDir` from the folder holding the .iss file, which is
why the path above starts with `..\` even though you run the command from the
repo root. CI passes an absolute path and does not have to care.

## CI

Two workflows, and they share their checks through composite actions in
`.github/actions/` so they cannot drift apart.

`.github/workflows/build-check.yml` runs on every push to main and every pull
request. It regenerates the catalog and fails if the committed `tweaks.json`
differs, then publishes the app for x64 and ARM64 and compiles a real Inno
Setup installer from each publish. Those installers are thrown away with the
runner. The point is that a broken catalog, a broken build or a broken
installer script shows up on the commit that caused it, not at the next tag.

`.github/workflows/build.yml` runs when a `v*` tag is pushed. It repeats the
catalog check (a tag can point at a commit that never went through a pull
request), builds the self-contained x64 and ARM64 installers, and publishes a
GitHub release with a commit-based changelog, both installers and
`SHA256SUMS.txt` attached. A tag with a hyphen in it, like `v1.1.0-rc.1`,
publishes as a prerelease. There is no CI screenshot job; GitHub-hosted Windows
runners run in session 0, so there is no desktop to capture. The app still
accepts `--page home|logs|settings|category:<name>` if you want to take
screenshots by hand.

What the release workflow does and does not guarantee:

- Every action is pinned to a full commit SHA, Python to 3.12, and Inno Setup
  to 6.7.1, with a step that asserts the installed version really is 6.7.1
  before anything builds with it (ISCC itself will not say; it has no version
  resource and its banner only reads "Inno Setup 6"). That assertion exists
  because the old 6.2.1 pin could not
  compile this installer at all, and CI stayed green by quietly using the
  newer Inno Setup from the runner image. Dependabot proposes moving the pins
  weekly, and nothing merges itself.
- Each build job records a SHA256 digest of its installer and attests its build
  provenance. The publish job verifies the bytes against those digests, refuses
  to overwrite assets on an existing release, and prints the checksums in the
  release notes.
- **Nothing requires a human approval before publishing.** The publish job names
  a `release` environment, but that environment has no protection rules
  configured in the repo settings, so pushing a tag is what publishes a release.
  Adding required reviewers under Settings, then Environments, is all it would
  take to change that.
- The installers are not code-signed, as the install section says. The digests
  and the provenance attestation are the integrity checks you have.

## Layout

```
src/UltimateWinUI/
  App.xaml(.cs)            services bootstrap + shared apply pipeline
  MainWindow.xaml(.cs)     NavigationView shell, search, theme, info bar
  Models/Catalog.cs        catalog types (tweaks.json shape)
  Services/
    CatalogService.cs      catalog load, settings, consent, state, data dir
    Detector.cs            registry signature matching -> live state
    Runner.cs              hidden elevated PowerShell runner + launcher
    LogService.cs          in-app log + log file
  Views/                   Home, Category (data-driven cards), Logs, Settings
  Assets/tweaks.json       generated catalog (do not hand edit)
  Assets/Scripts/          pristine upstream scripts, the reference copy
tools/catalog_gen.py       upstream scripts -> tweaks.json
tools/hardening.py         security transforms applied to catalog bodies
tools/arch.py              ARM64 replacement bodies
installer/UltimateWinUI.iss
.github/workflows/         build check on every push, release on tags
.github/actions/           the catalog check and Inno Setup setup they share
```

## ARM64

The app ships native **win-arm64** builds and a dedicated ARM64 installer, and
every tweak is present in the UI. Present is not the same as effective,
though. Where an x86/x64 step literally cannot work on ARM64, the app runs a
replacement body instead (`tools/arch.py`, shipped as `arm64Body` in the
catalog, 36 options across 18 tweaks today), and for several of those the
honest replacement is a no-op that explains itself and changes nothing:

- **GPU driver tooling** (driver installs, DDU, vendor settings): ARM64
  Windows has no discrete NVIDIA/AMD/Intel driver packages. GPU drivers
  arrive through Windows Update and the device maker, so the replacement
  opens Windows Update (or Device Manager, for driver removal) and logs
  why. It does not install, clean or tune a driver.
- **Kernel-driver tweaks** (controller overclock's hidusbf, MSI
  Afterburner's RTCore64, the WHQL bypass, ReBAR, ULPS, discrete-GPU
  registry tweaks): no ARM64 equivalent exists, so the replacement logs a
  plain explanation and changes nothing, instead of pretending to work. The
  app will still record the option as last applied, because the script ran
  and exited cleanly, so treat "last applied" on those tweaks as "you clicked
  it" rather than "it took effect".
- **Native payloads where they exist:** the Visual C++ script downloads
  Microsoft's official ARM64 redistributable for the 2015-2022 pack
  (2005-2013 packs were never made for ARM64 and install under emulation),
  and scripts that fetch 7-Zip get the official ARM64 installer.
- Everything else (registry, policy, bcdedit, services, user-mode
  downloads under emulation) is architecture neutral and runs as-is.

## Credits and license

All tweak logic is from [FR33THYFR33THY/Ultimate](https://github.com/FR33THYFR33THY/Ultimate),
MIT licensed, (c) FR33THY (see `Assets/UPSTREAM-LICENSE.txt`). This wrapper is
an unofficial front end and is not affiliated with FR33THY. The wrapper itself
does not carry a license file yet, so the MIT terms above cover the upstream
scripts and not this code.
