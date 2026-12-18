"""
Security hardening and risk disclosure for generated catalog bodies.

tools/catalog_gen.py applies these to every script body it emits,
including ARM64 variants, in the same spirit as tools/arch.py (whose
ARM64 swaps also make shipped bodies differ from the pristine upstream
scripts):

  1. Verified downloads. Every FR33THY "Files" mirror asset is pinned
     by SHA256 below and every direct-from-vendor download is checked
     by signer or hash, so no payload is placed on disk unless it is
     the exact file a reviewer pinned or a validly signed vendor file.
     Invoke-VerifiedDownload fails closed and deletes the download on
     any mismatch. The one rolling download that can be neither
     pinned nor signature-checked (the uBlock Origin .xpi, whose URL
     always serves "latest") stays a plain download, and the
     generator puts its source and unverified status in the option's
     confirmation text instead of pretending otherwise.

  2. Private staging. Predictable shared locations (everything under
     C:\\Windows\\Temp: downloaded payloads, extraction trees,
     self-authored .reg/.nip hand-offs, and the RunOnce scripts that
     run in Safe Mode after a reboot) are redirected to a per-run
     randomized directory under C:\\ProgramData\\UltimateWinUI\\Staging
     whose ACL is SYSTEM + Administrators only. Another local user, or
     a medium-integrity process of the same user, cannot pre-plant or
     swap what an elevated script is about to execute, import, or
     register for the next boot. Single-quoted here-strings that end
     up containing the staging variable get it expanded into the text
     before the file is written, because a RunOnce script running
     after reboot has never heard of $UltimateStaging. That exact bug
     shipped once: DDU's Safe Mode script pointed at a literal
     "$UltimateStaging\\ddu\\..." and stranded the user in Safe Mode.

  3. Input validation for the values the app passes in. The USB options
     validate the drive letter and account name they are given, so a typo
     can't point install media at the system drive. That is the whole of
     it: what a tweak itself does stays faithful to the upstream script,
     including the parts that look like mistakes. Cleanup still deletes
     C:\\XboxGames and C:\\inetpub, and NVMe "Default" still deletes the
     whole Policies\\Microsoft key. The app's job is to say so plainly
     before running them, not to quietly rewrite them.

  4. Risk disclosure. OPTION_RISK below gives every dangerous option
     its own level and plain-language text, wherever it lives in the
     categories, and DANGER_PATTERNS spots a body that restarts the PC,
     boots to Safe Mode, wipes startup entries, installs a kernel driver
     or turns off a security feature, so the generator can classify it
     honestly and warn when no risk entry covers it. It never blocks a
     script from shipping. Category membership used
     to decide who got a warning, which is how a "check" that wipes
     every Run key and non-Microsoft scheduled task ran with none.
"""

import re

import pslex

GENERATOR_VERSION = 3

# PowerShell helpers prepended to any body that ends up referencing
# $UltimateStaging or Invoke-VerifiedDownload. Windows PowerShell 5.1
# compatible (the app runs bodies with powershell.exe).
PRELUDE = r"""# --- UltimateWinUI hardening helpers (injected by tools/catalog_gen.py) ---
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
function Get-UltimateStagingDir {
    if ($script:UltimateStagingDir) { return $script:UltimateStagingDir }
    $root = Join-Path $env:ProgramData 'UltimateWinUI\Staging'
    # A pre-planted junction here would redirect every staged payload
    # somewhere the ACL below does not protect. Refuse it outright.
    foreach ($p in @((Split-Path $root -Parent), $root)) {
        if ((Test-Path $p) -and ((Get-Item $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to use $p : it is a reparse point (junction/symlink)."
        }
    }
    $dir = Join-Path $root ([Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    icacls.exe $root /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' /grant:r 'Administrators:(OI)(CI)F' | Out-Null
    icacls.exe $dir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' /grant:r 'Administrators:(OI)(CI)F' | Out-Null
    $script:UltimateStagingDir = $dir
    return $dir
}
$UltimateStaging = Get-UltimateStagingDir

function Invoke-VerifiedDownload {
    param(
        [Parameter(Mandatory = $true)][string]$Url,
        [Parameter(Mandatory = $true)][string]$OutFile,
        [string]$Sha256,
        [string]$Signer,
        [hashtable]$Headers
    )
    if (-not $Sha256 -and -not $Signer) {
        throw "Invoke-VerifiedDownload requires -Sha256 or -Signer; refusing unverified download of $Url"
    }
    $tmp = Join-Path (Get-UltimateStagingDir) ([Guid]::NewGuid().ToString('N') + '.download')
    $request = @{ Uri = $Url; OutFile = $tmp; UseBasicParsing = $true }
    if ($Headers) { $request['Headers'] = $Headers }
    Invoke-WebRequest @request
    if ($Sha256) {
        $actual = (Get-FileHash -Path $tmp -Algorithm SHA256).Hash
        if ($actual -ne $Sha256) {
            Remove-Item $tmp -Force -ErrorAction SilentlyContinue
            throw "SHA256 mismatch for $Url (pinned $Sha256, got $actual). The mirror asset may have been updated since it was pinned, or the download may have been tampered with; either way it was discarded and nothing was run from it."
        }
    }
    if ($Signer) {
        $sig = Get-AuthenticodeSignature -FilePath $tmp
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notlike "*$Signer*") {
            Remove-Item $tmp -Force -ErrorAction SilentlyContinue
            throw "Authenticode check failed for $Url (status $($sig.Status), signer '$($sig.SignerCertificate.Subject)'; expected a signer containing '$Signer'); download discarded."
        }
    }
    $parent = Split-Path $OutFile -Parent
    if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    Move-Item -Path $tmp -Destination $OutFile -Force
}
# --- end of injected helpers ---
"""

# SHA256 pins for every asset in the FR33THY "Files" GitHub release, taken
# 2026-12-18 from the digests GitHub itself publishes for the release
# (GET /repos/FR33THYFR33THY/Ultimate/releases/tags/Files; a spot download
# of hidusbf.zip hashed to exactly the published digest). Using the
# published digests is what makes pinning the big installers sane: there
# was no need to pull 252 MB of ubisoft.exe down to hash it.
#
# The release is mutable, so these pins are deliberately a tripwire. When
# FR33THY re-uploads an asset, the affected option fails closed with a
# message saying the pin no longer matches, and someone re-pins it here
# after looking at what changed. That is the intended maintenance cost;
# silently running whatever the URL serves today was the audit finding.
MIRROR_PREFIX = "https://github.com/FR33THYFR33THY/Ultimate/releases/download/Files/"
MIRROR_SHA256 = {
    "7zip.exe": "0859c524b8a63551848f0c246abddcb1d0b7b656b0fbfe879f8d85e61a9e6edd",  # 1.6 MB
    "autoruns.exe": "d8deb836731fdf760898b377347ca4ff57e750c09f07e2cbaab43b0060a89dce",  # 1.8 MB
    "battlenet.exe": "de5d32d4ea5eed5a9e120027fb68b370976dbfecc8f2a8f91305977f0b87fcaf",  # 4.7 MB
    "brave.exe": "9f07ec226b535fbb57b424f5f7258705b14f3f3e226405bdf7c33d40da39add3",  # 153.9 MB
    "bsg.exe": "cdd3c1db4be0e983e5a01b2dca1345a66f17466aeb51fe67e989d523c9c05cfb",  # 146.2 MB
    "chrome.exe": "a0d0845f0cc3e2360da593c4d074e661fdc30400b4479dffa510d006ac758f15",  # 11.0 MB
    "cpuz.exe": "a01369043c9e199747d62b950fb6db3f793ea74feb9c667ae291988405905fbe",  # 7.1 MB
    "cru.exe": "6bd53f11c51bab8fd438478bfa8a757bf8c4950c0fc23ccee385083030f126ef",  # 1.2 MB
    "ddu.exe": "9b2611ec6d5a9d8853936cc071cc4026c6cfe91beed956cd41cc81c0930acd47",  # 1.7 MB
    "directx.exe": "053f76dcbb28802e23341b6a787e3b0791c0fa5c8d4d011b1044172dbf89c73b",  # 95.6 MB
    "discord.exe": "adc0b6b9ff805252fe55166eaee95355a0ad1d2a4368d8960f701945dbff1513",  # 139.1 MB
    "ea.exe": "f7e0ecd6866d1e4024fbd7b4b650634afd218bf15da79a0b055141ad40475c40",  # 2.0 MB
    "edge.exe": "61a2f3ad5b6df4167d2ffafade138fae84cb1603c40251d46aa0a8ffa8bff138",  # 1.6 MB
    "edgewebview.exe": "02c97e5e32a97d896163ec68a3ea3ab0339e57f274348b8689399638b649b2b9",  # 1.6 MB
    "epic.msi": "1513d6cc2afda0367c8375b6f25f490c162da5607ce4b4adbb41906a2d742236",  # 83.3 MB
    "firefox.exe": "86a027237f7408e8a4d18637c57d487455a704cbb2466a32d0d14c2207d2699a",  # 88.5 MB
    "frameview.exe": "3b80047cc110dfbb49502ec352db2da543a348ef3c6561a5835090120e41564d",  # 11.9 MB
    "furmark.zip": "27ab2e723e2e65df720bcafea681d2104744eda4a1e0a0374d7e61eaa820e63b",  # 33.6 MB
    "gamingrepairtool.exe": "1ea33e868bdb2c7d1606fd2098c2bd04495dfaebebd6e794b32fe72f198598db",  # 0.7 MB
    "gog.exe": "826eef5ab19f127a77e79719a5af515d6a6c1ff6d4bf664dbf868a19e6d4287d",  # 0.9 MB
    "gpuz.exe": "6cb0ef29682452de81a9576808881685161411a1fad00938ba04131159979c29",  # 11.1 MB
    "helium.exe": "2bb4cda4ae8d22defbe47ddef2d39af2550f2e06aa9759f30b533bc2e93c1136",  # 126.2 MB
    "hidusbf.zip": "ce941c0b09f224a754448cd441db2f2eb57234d294465fa2a79c739f9ca95b60",  # 0.6 MB
    "inspector.exe": "071f38bfeec4fab0a33261f7fa010940e2c3c96fb21f03d18d490110ddb90b03",  # 1.0 MB
    "league.exe": "cc897ef385ff3ae1481106c251a86ac7382f2b736053e9e577aada327cabeb54",  # 72.3 MB
    "mediacreationtoolw10.exe": "690c8a63769d444fad47b7ddecee7f24c9333aa735d0bd46587d0df5cf15cde5",  # 18.6 MB
    "mediacreationtoolw11.exe": "e887dfff70baf09a8c1debfe8c304dd9f2d9652fae8b7c83b3c24554a79bbd7f",  # 20.6 MB
    "moreclocktool.exe": "0dbfff27523796cd285aa59e14cb67fb71be423b59a7da3f25743a184ff0f807",  # 4.0 MB
    "mousemovementrecorder.exe": "9292bd7ae93f4583d0fc8c6289b16e4ed02a1bcf441e9eedd75b692a21474ca5",  # 0.1 MB
    "msiafterburner.exe": "3c954664ae5c45937a4e0059c4edce3fc3dd535df28f28defd0caaaf9b9e4cd0",  # 41.5 MB
    "notepad++.exe": "7b2a949bf460fb37a3888c9048698f43222a185a48323023df1c51e78a3ca1c2",  # 6.6 MB
    "nvidiaapp.exe": "0a43d4bd1b676b85816f893d345fa130bc7c00453d09654317799147f3b61d9c",  # 174.8 MB
    "nvp.appx": "dd9ca6be34a6f9d90d8eb85ff39c4292f14df32dd7f6e032fec0c8de76b98eeb",  # 5.6 MB
    "obs.exe": "c3a0b880adbe64dc4bcb68f93016916ab5b55ae43fd227115287bf80257d92dc",  # 152.4 MB
    "occt.exe": "449afff33b72040879c6146733a9b05e9de3fc4a2fdea70a7dfd93e7f93b9b8d",  # 190.2 MB
    "omm.exe": "aec76587f1d07c51667c140c730a38f82675fbe2d898e79413372146b9632358",  # 12.5 MB
    "polling.exe": "4707f50bd79956d8b7d99be30894a8d328900044190acf164434328fa551e53d",  # 27.1 MB
    "potplayer.exe": "4b9833adf53b78c2149fe13dd67f2504bf39ee30b45c03f09e5f2c25e43f9cfe",  # 46.9 MB
    "remotedesktopconnection.exe": "b3f79eb8432f5c1ebed1e3bae254541aa87839cdfbcff4add392538b88c46021",  # 0.3 MB
    "roblox.exe": "f542c6b9fca26dad990bf5fb74aeb47d5c06c6a0f3127047ed539a82c4e56904",  # 12.9 MB
    "rockstar.exe": "321886457b7e4ab727a27671c17a815684a3943579eedf7e2248a3b9f0973746",  # 106.3 MB
    "snippingtool.exe": "bdc9e0b26f62ca67e530671eafd41f67ba8b86121ced44c966d008c7e077b321",  # 0.2 MB
    "spotify.exe": "4720571df06393609dba94c9fe47367254345fefd4a8d216a1ad34bf98dacc83",  # 1.0 MB
    "sre.exe": "a16e2e3b2485ffa250fdb924646e1a7406a2e5eeec33cb0731d7db4a0714d74f",  # 0.4 MB
    "steam.exe": "7d3654531c32d941b8cae81c4137fc542172bfa9635f169cb392f245a0a12bcb",  # 2.3 MB
    "ubisoft.exe": "2df8790f7a4aba803dd140ff20e45a55f60d1c7fe3bd34709b4519bcb5c5e3e7",  # 252.5 MB
    "valorant.exe": "72827f012ea95d07caa8f1c7eb6791002a13f1877ecd3ce951edcdfc6405db19",  # 71.7 MB
    "vcredist2005_x64.exe": "4487570bd86e2e1aac29db2a1d0a91eb63361fcaac570808eb327cd4e0e2240d",  # 3.0 MB
    "vcredist2005_x86.exe": "8648c5fc29c44b9112fe52f9a33f80e7fc42d10f3b5b42b2121542a13e44adfd",  # 2.6 MB
    "vcredist2008_x64.exe": "c5e273a4a16ab4d5471e91c7477719a2f45ddadb76c7f98a38fa5074a6838654",  # 5.0 MB
    "vcredist2008_x86.exe": "8742bcbf24ef328a72d2a27b693cc7071e38d3bb4b9b44dec42aa3d2c8d61d92",  # 4.3 MB
    "vcredist2010_x64.exe": "f3b7a76d84d23f91957aa18456a14b4e90609e4ce8194c5653384ed38dada6f3",  # 9.8 MB
    "vcredist2010_x86.exe": "99dce3c841cc6028560830f7866c9ce2928c98cf3256892ef8e6cf755147b0d8",  # 8.6 MB
    "vcredist2012_x64.exe": "681be3e5ba9fd3da02c09d7e565adfa078640ed66a0d58583efad2c1e3cc4064",  # 6.9 MB
    "vcredist2012_x86.exe": "b924ad8062eaf4e70437c8be50fa612162795ff0839479546ce907ffa8d6e386",  # 6.3 MB
    "vcredist2013_x64.exe": "e554425243e3e8ca1cd5fe550db41e6fa58a007c74fad400274b128452f38fb8",  # 6.9 MB
    "vcredist2013_x86.exe": "a22895e55b26202eae166838edbe2ea6aad00d7ea600c11f8a31ede5cbce2048",  # 6.2 MB
    "vcredist2015_2017_2019_2022_x64.exe": "cc0ff0eb1dc3f5188ae6300faef32bf5beeba4bdd6e8e445a9184072096b713b",  # 24.4 MB
    "vcredist2015_2017_2019_2022_x86.exe": "0c09f2611660441084ce0df425c51c11e147e6447963c3690f97e0b25c55ed64",  # 13.3 MB
}

URL_SHA256 = {
    "https://www.7-zip.org/a/7z2604-arm64.exe":
        "d4117b95495b0e925334ae7b5bddf2853513274603de15dee6acf03999fbc09c",
}
URL_SIGNER = {
    "https://aka.ms/vs/17/release/vc_redist.arm64.exe": "Microsoft Corporation",
}

_IWR = re.compile(r'\bIWR\s+"(https?://[^"]+)"\s+-OutFile\s+"([^"]+)"', re.IGNORECASE)


def _rewrite_downloads(code: str, stats: dict, unverified: list) -> str:
    def sub(m):
        url, out = m.group(1), m.group(2)
        sha = None
        if url.startswith(MIRROR_PREFIX):
            name = url[len(MIRROR_PREFIX):]
            # No pin yet (a new upstream asset): ship the download as
            # upstream wrote it and let the confirmation text say it is
            # unverified, rather than refusing to emit the script.
            sha = MIRROR_SHA256.get(name)
        sha = sha or URL_SHA256.get(url)
        if sha:
            stats["pinned"] = stats.get("pinned", 0) + 1
            return (f'Invoke-VerifiedDownload -Url "{url}" -OutFile "{out}" '
                    f'-Sha256 "{sha}"')
        if url in URL_SIGNER:
            stats["signed"] = stats.get("signed", 0) + 1
            return (f'Invoke-VerifiedDownload -Url "{url}" -OutFile "{out}" '
                    f'-Signer "{URL_SIGNER[url]}"')
        unverified.append(url)
        return m.group(0)
    return _IWR.sub(sub, code)


VERIFIED_SWAPS = [
    ("5 Graphics/2 Driver Updated Install.ps1",
     r'IWR $url -OutFile "$UltimateStaging\nvidiadriver.exe"',
     r'Invoke-VerifiedDownload -Url $url -OutFile "$UltimateStaging\nvidiadriver.exe" -Signer "NVIDIA Corporation"'),
    ("5 Graphics/3 Driver Updated Install & Settings.ps1",
     r'IWR $url -OutFile "$UltimateStaging\nvidiadriver.exe"',
     r'Invoke-VerifiedDownload -Url $url -OutFile "$UltimateStaging\nvidiadriver.exe" -Signer "NVIDIA Corporation"'),
    ("5 Graphics/2 Driver Updated Install.ps1",
     r'IWR $DownloadAmd.href -UseBasicParsing -Headers $spoofwebbrowser -OutFile "$UltimateStaging\amddriver.exe" -ErrorAction SilentlyContinue | Out-Null',
     r'Invoke-VerifiedDownload -Url $DownloadAmd.href -OutFile "$UltimateStaging\amddriver.exe" -Signer "Advanced Micro Devices, Inc." -Headers $spoofwebbrowser'),
    ("5 Graphics/3 Driver Updated Install & Settings.ps1",
     r'IWR $DownloadAmd.href -UseBasicParsing -Headers $spoofwebbrowser -OutFile "$UltimateStaging\amddriver.exe" -ErrorAction SilentlyContinue | Out-Null',
     r'Invoke-VerifiedDownload -Url $DownloadAmd.href -OutFile "$UltimateStaging\amddriver.exe" -Signer "Advanced Micro Devices, Inc." -Headers $spoofwebbrowser'),
]

_USB_VALIDATION = r"""$destination = $destination.Trim().TrimEnd(':', '\')
if ($destination -notmatch '^[A-Za-z]$') { throw "The USB drive letter must be a single letter, like E. Nothing was written." }
if ($destination -ieq $env:SystemDrive.TrimEnd(':')) { throw "Refusing to write install media to the system drive ($env:SystemDrive). Pick the USB drive's letter." }
$destination = $destination.ToUpper() + ":\"
if (-not (Test-Path $destination)) { throw "Drive $destination does not exist. Nothing was written." }"""

_USERNAME_VALIDATION = r"""
if ($username -notmatch '^[A-Za-z0-9._-]{1,20}$') { throw "The account name must be 1-20 letters, digits, dots, underscores or hyphens, with no spaces. Nothing was written." }
"""

# Input validation only. Nothing in this list may change what a tweak
# does with valid input; the script bodies stay faithful to upstream.
BODY_FIXES = [
    ("2 Refresh/4 Autounattend.ps1", '$destination += ":\\"', _USB_VALIDATION),
    ("2 Refresh/5 Updates Drivers Block.ps1", '$destination += ":\\"', _USB_VALIDATION),
    ("2 Refresh/4 Autounattend.ps1",
     "} while ([string]::IsNullOrWhiteSpace($username))",
     "} while ([string]::IsNullOrWhiteSpace($username))" + _USERNAME_VALIDATION),
]


def apply_hardening(script_path: str, body: str, stats: dict):
    """Returns (body, unverified_urls)."""
    out = body
    for path, old, new in BODY_FIXES:
        if path == script_path and old in out:
            stats["fixes"] = stats.get("fixes", 0) + out.count(old)
            out = out.replace(old, new)

    # Everything upstream puts in C:\Windows\Temp is either executed,
    # extracted, imported by regedit, or registered to run after a reboot,
    # so the staging swap is blanket rather than a payload list that drifts.
    staged = out.count("$env:SystemRoot\\Temp\\")
    if staged:
        stats["staging"] = stats.get("staging", 0) + staged
        out = out.replace("$env:SystemRoot\\Temp\\", "$UltimateStaging\\")
    for old, new in (
            (r"$env:SystemDrive\inteldriver", r"$UltimateStaging\inteldriver"),
            ("$Global:tempDir = (([System.IO.Path]::GetTempPath())).trimend('\\')",
             "$Global:tempDir = $UltimateStaging")):
        if old in out:
            stats["staging"] = stats.get("staging", 0) + out.count(old)
            out = out.replace(old, new)

    unverified: list = []
    out = pslex.transform_code(out, lambda c: _rewrite_downloads(c, stats, unverified))
    for path, old, new in VERIFIED_SWAPS:
        if path == script_path and old in out:
            stats["signed"] = stats.get("signed", 0) + out.count(old)
            out = out.replace(old, new)

    # Single-quoted here-strings are literal text. If the staging swap put
    # $UltimateStaging inside one, the file it becomes (usually a RunOnce
    # script) would contain the variable name instead of the path.
    for span in reversed(pslex.here_strings(out)):
        content = out[span["content_start"]:span["content_end"]]
        if span["quote"] == "'" and "$UltimateStaging" in content:
            if not span["var"]:
                raise ValueError(
                    f"{script_path}: a single-quoted here-string that is not a "
                    "plain assignment contains $UltimateStaging; it cannot be "
                    "expanded safely, so the generator refuses to ship it")
            var = span["var"]
            line = (f"\n${var} = ${var}.Replace('$UltimateStaging', $UltimateStaging)"
                    "  # bake in the real staging path; the written file runs without this script's variables")
            out = out[:span["end"]] + line + out[span["end"]:]
            stats["here_string_expansions"] = stats.get("here_string_expansions", 0) + 1

    if "$UltimateStaging" in out or "Invoke-VerifiedDownload" in out:
        out = PRELUDE + "\n" + out
        stats["preludes"] = stats.get("preludes", 0) + 1
    return out, unverified


def validate_body(script_path: str, label: str, body: str):
    for span in pslex.here_strings(body):
        content = body[span["content_start"]:span["content_end"]]
        if span["quote"] == "'" and "$UltimateStaging" in content:
            following = body[span["end"]:span["end"] + 300]
            if not span["var"] or f"${span['var']}.Replace('$UltimateStaging'" not in following:
                raise ValueError(
                    f"{script_path} :: {label}: single-quoted here-string "
                    "contains $UltimateStaging without an expansion line after it")
    if "$env:SystemRoot\\Temp\\" in pslex.mask(body, strings=False, comments=False):
        raise ValueError(f"{script_path} :: {label}: still stages files in C:\\Windows\\Temp")
    if re.search(r"(?m)^[ \t]*show-menu[ \t]*$", pslex.mask(body)):
        raise ValueError(f"{script_path} :: {label}: still calls the console show-menu")

# --------------------------------------------------------------------------
# Risk disclosure. OPTION_RISK is keyed by (script path, option label);
# SCRIPT_RISK covers every option of a script whose options all carry the
# same danger, and an exact option entry wins. "high" always prompts,
# whatever the settings say; "medium" prompts too, because a warning
# nobody sees is not a warning. The ConfirmAdvanced setting only controls
# the extra generic Advanced review text, never these.
# --------------------------------------------------------------------------

_REBOOT = "Save your work first: this restarts the PC by itself."
_SAFE_MODE = ("This reboots the PC twice. It registers a script to run on the next "
              "boot, switches Windows to Safe Mode, restarts, does the work there, "
              "then removes Safe Mode and restarts again. Do not interrupt it, and "
              "expect to sign in along the way. " + _REBOOT)
_DRIVER = ("Installing a display driver can blank the screen for a minute and can "
           "leave you with a broken driver if it goes wrong. Close games and "
           "anything using the GPU first.")
_BROWSER_UPDATER = ("After installing, this deletes the browser's update services "
                    "and scheduled tasks, so the browser will not update itself "
                    "again. Browsers ship security fixes constantly; you take over "
                    "updating it by hand.")
_DRIVER_RESTART = ("When it finishes, the upstream script applies its trailing settings "
        "(automatic color management off, MSI mode for every GPU, hidden "
        "taskbar icons shown) and then restarts the PC by itself. Save your "
        "work first.")
_USB = ("This writes setup files to the USB drive whose letter you enter, and they "
        "run automatically at the end of any Windows install made from that drive, "
        "which then restarts the new install. Check the letter twice.")

SCRIPT_RISK = {
    "5 Graphics/1 Driver Clean.ps1": ("high",
        "DDU removes your display drivers completely, including monitors, audio "
        "bus drivers and vendor control panels, and it blocks Windows Update from "
        "putting a driver back. You will be on the basic display driver at low "
        "resolution until you install a new one. " + _SAFE_MODE),
    "6 Windows/33 Defender Optimize.ps1": ("high",
        "This changes Defender, SmartScreen, exploit protection and Defender's "
        "scheduled tasks as TrustedInstaller, with tamper protection switched off "
        "to do it. \"Optimize\" leaves Defender running with less protection than "
        "Windows ships with; \"Default\" walks the same road back. " + _SAFE_MODE),
    "8 Advanced/1 Defender.ps1": ("high",
        "\"Disable\" turns Windows Defender off as TrustedInstaller and leaves this "
        "PC with no antivirus at all unless you run another one. \"Enable\" walks "
        "the same road back. " + _SAFE_MODE),
    "8 Advanced/17 Services.ps1": ("high",
        "This rewrites the start type of hundreds of Windows services from a .reg "
        "file as TrustedInstaller. Turning them off is a common reason printing, "
        "search, Bluetooth, the Store or sign-in stops working, and the script "
        "itself tries to make a restore point first because it knows that. "
        + _SAFE_MODE),
    "8 Advanced/18 Start Search Shell Mobsync.ps1": ("high",
        "\"Off\" takes ownership of the Start menu, Search and shell experience "
        "system apps, kills them, and moves their folders out of SystemApps. "
        "Search and parts of the shell will not work until you run \"Default\", and "
        "a Windows update in between can make the way back messy."),
    "8 Advanced/19 NVME Faster Driver.ps1": ("high",
        "This switches your NVMe drives to a newer Microsoft driver through "
        "feature overrides. Storage drivers are boot-critical: if your drive "
        "does not like it, Windows may not start, and the upstream script "
        "warns it breaks DirectStorage. \"Default\" doesn't just remove the "
        "four overrides: it deletes the whole "
        "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Policies\\Microsoft key, "
        "along with the Safe Boot entries, so anything else stored under that "
        "key goes too. Keep install media or a recovery plan handy."),
    "6 Windows/22 Control Panel Settings.ps1": ("medium",
        "This imports a very large .reg file (over a thousand lines) and applies "
        "part of it as TrustedInstaller. It touches privacy, app permissions and "
        "Control Panel behavior across the whole system, and the app cannot verify "
        "the result value by value. \"Default\" imports the matching restore file."),
    "5 Graphics/4 Driver Debloat Install & Settings.ps1": ("high",
        "You download the driver yourself and pick the file, then this strips "
        "components out of the package, deletes vendor services (audio, crash "
        "defender, telemetry and friends), and installs what's left. Deleted "
        "services do not come back without a clean driver reinstall. " + _DRIVER
        + " " + _DRIVER_RESTART),
}

OPTION_RISK = {
    ("1 Check/1 Bios Check.ps1", "Run"): ("high",
        "This is not just a check. After printing the BIOS advice it restarts the "
        "PC straight into BIOS/UEFI setup, with no pause in the app. " + _REBOOT),
    ("2 Refresh/7 To Bios.ps1", "Run"): ("high",
        "This restarts the PC into BIOS/UEFI setup immediately. " + _REBOOT),
    ("8 Advanced/7 ReBar Force.ps1", "TO BIOS"): ("high",
        "This restarts the PC into BIOS/UEFI setup immediately. " + _REBOOT),
    ("2 Refresh/3 Reinstall.ps1", "Reinstall: W10"): ("medium",
        "This downloads Microsoft's Media Creation Tool and launches Windows setup. "
        "Setup asks its own questions before it changes anything, but the path it "
        "offers includes erasing this install, so read every screen."),
    ("2 Refresh/3 Reinstall.ps1", "Reinstall: W11"): ("medium",
        "This downloads Microsoft's Media Creation Tool and launches Windows setup. "
        "Setup asks its own questions before it changes anything, but the path it "
        "offers includes erasing this install, so read every screen."),
    ("2 Refresh/4 Autounattend.ps1", "Run"): ("high",
        "The autounattend.xml this writes creates a local administrator account "
        "with no password, skips the account screens, and bypasses the TPM, Secure "
        "Boot, CPU, RAM and storage checks during setup. Any PC installed from "
        "that USB starts life with a passwordless admin anyone at the keyboard can "
        "use. Set a password on first sign-in, and don't leave the USB lying around. "
        + _USB),
    ("2 Refresh/5 Updates Drivers Block.ps1", "Driver Updates: Block"): ("medium",
        "This stops Windows Update delivering drivers through policy. New hardware "
        "may sit driverless and driver security fixes stop arriving until you "
        "unblock them or install drivers yourself."),
    ("2 Refresh/5 Updates Drivers Block.ps1", "Updates: Block"): ("high",
        "This points Windows Update at a dead server and disables it through "
        "policy. The PC gets no security updates at all until you run Unblock, and "
        "nothing in Windows will nag you that it's off."),
    ("2 Refresh/5 Updates Drivers Block.ps1", "Driver Updates: Block (Bootable USB)"): ("medium", _USB),
    ("2 Refresh/5 Updates Drivers Block.ps1", "Updates: Block (Bootable USB)"): ("high",
        "The installed system will have Windows Update pointed at a dead server, so "
        "it gets no security updates until someone unblocks them. " + _USB),
    ("3 Setup/1 BitLocker.ps1", "BitLocker: Off (Recommended)"): ("high",
        "This decrypts every BitLocker volume on the PC. Afterwards anyone who can "
        "pull the drive or boot another system can read your files without your "
        "password. Decryption runs in the background and takes a while; turning "
        "BitLocker back on later means setting it up again in Control Panel, "
        "because the \"On\" option only opens that page."),
    ("3 Setup/12 Updates Pause.ps1", "Run"): ("high",
        "This pauses Windows Updates for 365 days, feature and quality updates "
        "both. That's a year without security fixes unless you remember to resume "
        "them in Settings, which this opens so you can see the date."),
    ("3 Setup/10 Edge Settings.ps1", "Edge Settings: Optimize (Recommended)"): ("medium",
        "Alongside the policies, this deletes Edge's update services and scheduled "
        "tasks, so Edge will not update itself again until you run \"Default\" or "
        "reinstall it."),
    ("4 Installers/1 Installers.ps1", "Brave"): ("medium", _BROWSER_UPDATER),
    ("4 Installers/1 Installers.ps1", "Google Chrome"): ("medium", _BROWSER_UPDATER),
    ("4 Installers/1 Installers.ps1", "Helium"): ("medium", _BROWSER_UPDATER),
    ("5 Graphics/2 Driver Updated Install.ps1", "NVIDIA"): ("medium", _DRIVER),
    ("5 Graphics/2 Driver Updated Install.ps1", "AMD"): ("medium", _DRIVER),
    ("5 Graphics/3 Driver Updated Install & Settings.ps1", "NVIDIA"): ("medium", _DRIVER + " " + _DRIVER_RESTART),
    ("5 Graphics/3 Driver Updated Install & Settings.ps1", "AMD"): ("medium", _DRIVER + " " + _DRIVER_RESTART),
    ("5 Graphics/3 Driver Updated Install & Settings.ps1", "INTEL"): ("medium",
        "This opens Intel's driver page and then asks you to pick the downloaded "
        "driver file, which it installs. " + _DRIVER + " " + _DRIVER_RESTART),
    ("6 Windows/13 Bloatware.ps1", "Remove : All Bloatware (Recommended)"): ("high",
        "\"All bloatware\" is close to literal. This removes nearly every AppX "
        "package for all users (the Store included, with a short keep-list for "
        "things that break Explorer), nearly every optional Windows capability and "
        "legacy feature, OneDrive, Remote Desktop Connection, the old Snipping "
        "Tool, GameInput and the braille service, whose folder it takes ownership "
        "of and deletes. The install options on this card bring some of it back; "
        "not all of it, and not always cleanly."),
    ("6 Windows/19 Gamebar.ps1", "Gamebar Xbox: Off (Recommended)"): ("medium",
        "This uninstalls the Xbox and Game Bar apps for all users and applies part "
        "of the change as TrustedInstaller. PC Game Pass and Xbox sign-in in games "
        "will break until you run \"Default\"."),
    ("6 Windows/19 Gamebar.ps1", "Gamebar Xbox: Default"): ("medium",
        "This reinstalls the Xbox and Game Bar apps and applies part of the change "
        "as TrustedInstaller."),
    ("6 Windows/20 Edge & WebView.ps1", "Edge & WebView: Uninstall (Recommended)"): ("high",
        "WebView2 is the embedded browser a lot of apps render with, Outlook, "
        "Teams and plenty of launchers included. Uninstalling Edge and WebView2 "
        "breaks those apps in ways that don't mention Edge, and Windows may put "
        "Edge back on the next feature update anyway. It also deletes the whole "
        "C:\\Program Files (x86)\\Microsoft folder, not just Edge's corner of it."),
    ("6 Windows/20 Edge & WebView.ps1", "Edge & WebView: Default"): ("medium",
        "This reinstalls Edge and WebView2, then deletes Edge's update services "
        "again, so Edge still will not update itself."),
    ("6 Windows/9 Copilot.ps1", "Copilot: Off (Recommended)"): ("medium",
        "This uninstalls the Copilot app package for all users and disables it by "
        "policy. \"Default\" re-registers it where Windows still has the package."),
    ("6 Windows/27 Network IPv4 Only.ps1", "Network IPv4: Only (Recommended)"): ("high",
        "This unbinds everything except IPv4 from every network adapter: IPv6, file "
        "and printer sharing (both directions), network discovery and QoS. Shared "
        "folders, network printers and IPv6-only networks stop working until you "
        "run \"Default\", and if this PC is reached over the network, you may cut "
        "yourself off."),
    ("6 Windows/28 Write Cache Buffer Flushing.ps1",
     "Write Cache Buffer Flushing: Off (Recommended)"): ("high",
        "This tells Windows every SCSI and NVMe drive has power-protected cache, "
        "so it stops flushing the write cache. Unless your drives really have "
        "power-loss protection (most consumer drives don't), a power cut or crash "
        "can lose or corrupt data that programs were told was safely written."),
    ("6 Windows/28 Write Cache Buffer Flushing.ps1",
     "Write Cache Buffer Flushing: Default"): ("medium",
        "This deletes the whole Disk device-parameters key for every SCSI and NVMe "
        "drive, not just the value the \"Off\" option set. Anything else stored "
        "there goes with it, though Windows normally recreates what it needs."),
    ("6 Windows/29 Power Plan.ps1", "Power Plan: On (Recommended)"): ("high",
        "This imports the Ultimate plan and then deletes every other power plan, "
        "custom ones included, with no export first. It also disables hibernate, "
        "sleep, fast startup and power throttling, unparks cores, and sets battery "
        "levels to do nothing at 0%, which on a laptop means it will run the "
        "battery flat instead of warning you. \"Default\" restores the stock plans "
        "only; your custom plans are gone unless you exported them."),
    ("6 Windows/29 Power Plan.ps1", "Power Plan: Default"): ("medium",
        "Restoring the default schemes deletes every custom power plan on the PC, "
        "the Ultimate one included, then turns hibernate and fast startup back on."),
    ("6 Windows/30 Timer Resolution.ps1", "Timer Resolution: On (Recommended)"): ("high",
        "This compiles a C# program on the spot and installs it as an automatic "
        "Windows service running as LocalSystem, the most privileged account on "
        "the PC, from an executable in C:\\Windows. It holds the timer resolution "
        "at its minimum the whole time the PC is on, which costs idle power and "
        "heat. \"Default\" deletes the service and the executable."),
    ("6 Windows/30 Timer Resolution.ps1", "Timer Resolution: Default"): ("medium",
        "This stops and deletes the Set Timer Resolution service and its executable."),
    ("6 Windows/31 UAC.ps1", "UAC: Off (Recommended)"): ("high",
        "Turning User Account Control off (EnableLUA 0) means every program you "
        "run, including anything a browser or a game mod drops on disk, runs with "
        "full administrator rights and no prompt. It also breaks Microsoft Store "
        "apps, which refuse to run without UAC. The change needs a restart, and "
        "\"Default\" is the way back."),
    ("6 Windows/34 Autoruns Startup Tasks & Apps Check.ps1", "Run"): ("high",
        "Despite the upstream name, this checks nothing before it deletes. It wipes "
        "every Run, RunOnce and RunNotification key for you and for the machine "
        "(32-bit included), empties both Startup folders, and removes every "
        "scheduled task that isn't Microsoft's, some of it as TrustedInstaller. "
        "Launchers, updaters, audio and RGB software, backup jobs and anything "
        "else that started with Windows will stop doing so, and the only record of "
        "what was there is a restore point the script tries to make first. Then it "
        "downloads Autoruns and opens it on what's left."),
    ("6 Windows/35 Cleanup.ps1", "Run"): ("high",
        "This permanently deletes both temp folders, C:\\Windows.old (your way "
        "back from the last Windows upgrade, gone), the whole "
        "SoftwareDistribution update cache after stopping the update service, "
        "PerfLogs, a few log files, C:\\XboxGames with every installed game in "
        "it, and C:\\inetpub with any IIS sites, then opens Disk Cleanup. "
        "Nothing goes to the Recycle Bin."),
    ("7 Hardware/4 Controller Overclock.ps1", "Run"): ("high",
        "This installs hidusbf, a third-party kernel-mode USB filter driver, and "
        "the setup tool then raises your controller's polling rate through it. "
        "Kernel drivers can blue-screen the PC, anti-cheat systems may refuse to "
        "run with this one loaded, and Secure Boot or memory integrity may block "
        "it outright. Removing it means uninstalling the driver, not just deleting "
        "the folder."),
    ("8 Advanced/2 Firewall.ps1", "Firewall: Disable"): ("high",
        "This turns the Windows Firewall off for the public and standard profiles "
        "in the registry. Note what it doesn't touch: the domain profile, so on a "
        "domain-joined PC this is not \"the firewall is off\" everywhere, and "
        "Defender's own UI may not agree with the registry until a restart. On any "
        "network you don't control, the PC is reachable in the meantime."),
    ("8 Advanced/3 Spectre Meltdown.ps1", "Spectre Meltdown: Disable"): ("high",
        "This disables the CPU's Spectre and Meltdown mitigations for a small "
        "performance gain. It reopens hardware vulnerabilities that let one "
        "program read another's memory, browsers included. Needs a restart."),
    ("8 Advanced/4 Data Execution Prevention.ps1",
     "Data Execution Prevention: Disable"): ("high",
        "This sets DEP to AlwaysOff in the boot configuration, removing a basic "
        "exploit mitigation from every process. Secure Boot must be off for it to "
        "take, which is its own downgrade. Needs a restart."),
    ("8 Advanced/4 Data Execution Prevention.ps1",
     "Data Execution Prevention: Enable (Default)"): ("medium",
        "This removes the DEP override from the boot configuration. Needs a restart."),
    ("8 Advanced/5 File Download Security Warning.ps1",
     "File Download Security Warning: Disable"): ("high",
        "This stops Windows warning you before it runs files that came from the "
        "internet. That prompt is often the last thing between a downloaded "
        "executable and your PC."),
    ("8 Advanced/15 Driver Whql Secure Boot Bypass.ps1",
     "Driver Whql Secure Boot Bypass: On"): ("high",
        "This relaxes driver signing policy so unsigned or test-signed kernel "
        "drivers can load. Anything that can get a driver onto the PC then gets "
        "kernel access, and anti-cheat may refuse to run while it's on."),
    ("8 Advanced/16 Keyboard Shortcuts.ps1", "Keyboard Shortcuts: Off"): ("medium",
        "This installs a scancode map that disables the Windows and Alt keys and "
        "rebinds Escape, for every user, and stops the HID service behind media "
        "keys. It takes effect after sign-out, and getting back in to undo it is "
        "harder without those keys, so know your way to this card first."),
    ("8 Advanced/7 ReBar Force.ps1", "FORCE ON"): ("medium",
        "Forcing Resizable BAR on for every game through a driver profile can "
        "crash or slow down games NVIDIA didn't whitelist. The whitelist option "
        "is the way back."),
    ("8 Advanced/7 ReBar Force.ps1", "FORCE OFF"): ("medium",
        "This forces Resizable BAR off through a driver profile, including for "
        "games that gain from it."),
}

for _script, _labels in {
    "8 Advanced/8 Smt Ht.ps1": ("Smt/Ht: Off: Already Running", "Smt/Ht: Off: Startup"),
    "8 Advanced/9 Core 1 Thread 1.ps1": ("Core 1 Thread 1: Off: Already Running",
                                         "Core 1 Thread 1: Off: Startup"),
    "8 Advanced/10 Priority.ps1": ("Priority: Already Running", "Priority: Startup"),
}.items():
    for _label in _labels:
        OPTION_RISK[(_script, _label)] = ("medium",
            "This changes CPU affinity or process priority for the game executable "
            "you pick. The startup variants write a launcher script and a shortcut "
            "that apply it on every launch, so the change outlives this session "
            "until you delete them. Anti-cheat sometimes objects to affinity "
            "tampering, and the wrong executable ID applies it to the wrong process.")
del _script, _labels, _label

NAME_OVERRIDES = {
    "6 Windows/34 Autoruns Startup Tasks & Apps Check.ps1":
        "Autoruns (Wipes Startup Entries)",
    "1 Check/1 Bios Check.ps1": "Bios Check (Restarts to BIOS)",
}

# Patterns run against the whole body, here-string payloads included,
# because a RunOnce script that restarts the PC is still this option
# restarting the PC.
DANGER_PATTERNS = {
    "restarts or shuts down the PC":
        r"\bshutdown(?:\.exe)?\b[^\r\n]*\s[-/](?:fw|r|s)(?=[\s\"']|$)|\b(?:Restart|Stop)-Computer\b",
    "boots into Safe Mode": r"bcdedit[^\r\n]*safeboot\s+minimal",
    "registers a RunOnce script": r"CurrentVersion\\RunOnce`?\"\s+/v",
    "edits the boot configuration": r"\bbcdedit\b[^\r\n]*(?:/set|/deletevalue)",
    "bulk-deletes system locations":
        r"Remove-Item[^\r\n]*(?:Windows\.old|SoftwareDistribution|XboxGames|inetpub|brltty)",
    "wipes startup entries or scheduled tasks":
        r"reg delete[^\r\n]*CurrentVersion\\(?:Run|RunOnce|RunNotification)`?\"\s+/f"
        r"|TaskCache\\Tree|System32\\Tasks",
    "turns UAC off": r"EnableLUA`?\"[^\r\n]*/d\s+`?\"?0",
    "decrypts drives": r"Disable-BitLocker",
    "pauses or blocks Windows Update":
        r"PauseUpdatesExpiryTime|(?:DoNotConnectToWindowsUpdate\w*|NoAutoUpdate)`?\"[^\r\n]*/d\s+1",
    "deletes power plans": r"powercfg\s+/delete|-restoredefaultschemes",
    "installs or deletes services": r"\bNew-Service\b|sc(?:\.exe)?\s+(?:create|delete)\b",
    "installs a kernel driver or relaxes driver signing":
        r"InstallHinfSection|WHQLSettings`?\"[^\r\n]*/d\s+`?\"?1",
    "removes app packages, capabilities or features":
        r"Remove-AppxPackage|Remove-WindowsCapability|Disable-WindowsOptionalFeature",
    "runs code as TrustedInstaller": r"\bRun-Trusted\s+\"",
    "takes ownership of system files": r"\btakeown(?:\.exe)?\b",
    "writes unattended-setup bypasses": r"BypassTPMCheck",
    "claims power-protected disk cache": r"CacheIsPowerProtected",
    "removes display drivers": r"Display Driver Uninstaller|-CleanAllGpus",
    "turns the firewall off": r"EnableFirewall`?\"[^\r\n]*/d\s+`?\"?0",
    "disables CPU or download mitigations":
        r"FeatureSettingsOverride`?\"[^\r\n]*/d|nx AlwaysOff|DisableSecuritySettingsCheck",
    "unbinds network protocols": r"Disable-NetAdapterBinding",
    "installs a display driver": r"nvidiadriver|amddriver|inteldriver",
    "launches Windows setup": r"mediacreationtool",
    "remaps the keyboard": r"Scancode Map`?\"[^\r\n]*/t REG_BINARY",
    "changes process affinity or priority": r"ProcessorAffinity|PriorityClass",
    "rewrites service start types": r"services(?:off|on)\.reg",
    "changes Defender as a whole": r"TamperProtection|DisableAntiSpyware",
    "switches the storage driver": r"735209102",
    "uninstalls Edge or WebView":
        r"--(?:force-)?uninstall|EdgeWebView[^\r\n]*uninstall",
}


def risk_for(script_path: str, label: str):
    return OPTION_RISK.get((script_path, label)) or SCRIPT_RISK.get(script_path)


def danger_hits(body: str):
    return [name for name, pat in DANGER_PATTERNS.items()
            if re.search(pat, body, re.IGNORECASE)]


ADVANCED_CONFIRMATION = (
    "This is an Advanced tweak: \"{label}\" changes security-relevant or "
    "low-level system state."
)
