#!/usr/bin/env python3
"""
Catalog generator for UltimateWinUI.

Parses every PowerShell script in the FR33THY Ultimate library and emits
Assets/tweaks.json, which the WinUI app renders data-driven:

  - folder            -> category
  - file name         -> tweak name (leading "N " number stripped, kept as sort order)
  - Write-Host menu   -> options ("1. Power Plan: On (Recommended)" ...)
  - switch-case body  -> the script text the app runs for that option,
                         with the script's own preamble (internet guard,
                         helper functions, setup the cases depend on) in
                         front of it and any post-switch code behind it
  - "Check" option    -> a check action, unless the body turns out to
                         change things, in which case it is an apply
  - no menu at all    -> a single action (button / link style)

For state detection the generator extracts the registry writes each option
performs in its own code (reg add / Set-ItemProperty / New-ItemProperty)
as a "signature", and says whether that signature is complete. It usually
is not: .reg here-strings, services, powercfg, bcdedit, AppX removal and
loops over device keys all change state no registry read-back can confirm,
so the app only claims "Detected" for the options where the signature
really is the whole change.

Danger never blocks a script. A body that restarts the PC, boots to Safe
Mode, wipes startup entries, installs a kernel driver or turns off a
security feature gets classified honestly (it is not a "check", it is not
a launch), and the generator prints a warning when no risk entry in
tools/hardening.py covers it, but the script still ships as upstream
wrote it. Only structural breakage fails the build: a body that calls a
function nobody defined, stages files in C:\\Windows\\Temp, or would
write a literal $UltimateStaging into a RunOnce script.

Usage:
    python3 catalog_gen.py <ultimate-repo-dir> <scripts-out-dir> <json-out>
"""
import hashlib
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import pslex
from descriptions import DESCRIPTIONS
from arch import ARM64_BODIES, ARM64_BODY_SWAPS
from hardening import (
    GENERATOR_VERSION,
    NAME_OVERRIDES,
    apply_hardening,
    danger_hits,
    risk_for,
    validate_body,
)


def arm64_variant(script_path: str, body: str):
    if script_path in ARM64_BODIES:
        return ARM64_BODIES[script_path]
    swaps = ARM64_BODY_SWAPS.get(script_path)
    if not swaps:
        return None
    out = body
    for old, new in swaps:
        if old not in out:
            return None
        out = out.replace(old, new)
    return out if out != body else None

CATEGORY_META = {
    "1 Check":     ("Check",     "Diagnostics and benchmarks for BIOS, storage, RAM, GPU and CPU."),
    "2 Refresh":   ("Refresh",   "Reset, reinstall and Windows refresh helpers."),
    "3 Setup":     ("Setup",     "First-time setup: activation, region, startup and background apps."),
    "4 Installers": ("Installers", "App installers and MSI Afterburner."),
    "5 Graphics":  ("Graphics",  "GPU drivers, vendor settings, DirectX, runtimes and display."),
    "6 Windows":   ("Windows",   "Windows UI, gaming, power, privacy-adjacent and cleanup tweaks."),
    "7 Hardware":  ("Hardware",  "Mouse, controller, monitor and network hardware tuning and tests."),
    "8 Advanced":  ("Advanced",  "High-risk tweaks. Security features, mitigations and driver signing live here."),
}

ADMIN_BLOCK = re.compile(
    r"# SCRIPT RUN AS ADMIN.*?Exit\}\s*", re.DOTALL | re.IGNORECASE)
MENU_LINE = re.compile(r'Write-Host\s+"\s*(\d+)\.\s*([^"]+)"')
READHOST_LOOP = re.compile(r"while\s*\(\$true\)\s*\{", re.IGNORECASE)
REG_ADD = re.compile(
    r'reg\s+add\s+"([^"]+)"\s+/v\s+"([^"]+)"\s+/t\s+(REG_\w+)\s+/d\s+"?([^\s"]+)',
    re.IGNORECASE)
REG_ADD_LOOSE = re.compile(
    r'reg\s+add\s+(\S+)\s+/v\s+(\S+)\s+/t\s+(REG_\w+)\s+/d\s+"?([^\s"]+)',
    re.IGNORECASE)
REG_DELETE = re.compile(
    r'reg\s+delete\s+"([^"]+)"\s+/v\s+"([^"]+)"', re.IGNORECASE)
SET_ITEMPROP = re.compile(
    r'(?:Set|New)-ItemProperty\s+(?:-Path\s+)?\\?"?([^"\s]+)\\?"?\s+-Name\s+\\?"([^"\\]+)\\?"\s+-Value\s+\$?\(?([0-9]+)',
    re.IGNORECASE)
START_PROCESS = re.compile(r'Start-Process\s+(?:-FilePath\s+)?\\?"([^"\\]+)\\?"', re.IGNORECASE)


def strip_scaffolding(text: str) -> str:
    """Remove the run-as-admin relaunch block and console cosmetics."""
    # Real code only: here-string payloads are other scripts, and their
    # own run-as-admin block is theirs to keep.
    def strip(code):
        code = ADMIN_BLOCK.sub("", code)
        code = re.sub(r"\$Host\.UI\.RawUI\.[^\n]*\n", "", code)
        code = re.sub(r"\$Host\.PrivateData\.[^\n]*\n", "", code)
        return re.sub(r"^\s*Clear-Host\s*$", "", code, flags=re.MULTILINE)
    return pslex.transform_code(text, strip)


def clean_label(label: str) -> str:
    label = label.replace("`n", " ").replace("`t", " ")
    return re.sub(r"\s+", " ", label).strip()


def find_switch_cases(text: str):
    """Return {choice_number: body} for the menu switch in a script."""
    cases = {}
    # locate 'switch ($choice) {' then walk its cases with brace matching
    m = re.search(r"switch\s*\(\s*\$choice\s*\)\s*\{", text, re.IGNORECASE)
    if not m:
        return cases
    i = m.end()
    n = len(text)
    while i < n:
        cm = re.compile(r"\s*(\d+)\s*\{").match(text, i)
        if not cm:
            break
        num = int(cm.group(1))
        # Brace matching over masked text: a .reg here-string full of
        # {GUID} keys used to count toward the case depth.
        j = pslex.match_brace(text, cm.end() - 1)
        cases[num] = text[cm.end():j - 1]
        i = j
        # skip whitespace; stop when the switch block closes
        while i < n and text[i] in " \t\r\n":
            i += 1
        if i < n and text[i] == "}":
            break
    return cases


def extract_menu(text: str):
    """Ordered [(num, label)] using the nearest preceding group header to
    disambiguate duplicate labels (e.g. 'DRIVER UPDATES: 1. Block' and
    'UPDATES: 4. Block' in the same script)."""
    items = []
    seen = set()
    header = ""
    for line in text.splitlines():
        hm = re.search(r'Write-Host\s+"([^"]{2,40})"\s*$', line)
        if hm and not MENU_LINE.search(line):
            cand = hm.group(1).strip()
            if cand.endswith(":") and not cand.lower().startswith(("http", "settings")):
                header = cand.rstrip(":").title()
            continue
        mm = MENU_LINE.search(line)
        if mm:
            num = int(mm.group(1))
            if num in seen:
                continue
            seen.add(num)
            label = clean_label(mm.group(2))
            if header and not label.lower().startswith(header.lower()):
                label = f"{header}: {label}"
            items.append((num, label))
    return items


def split_script(text: str):
    """(preamble, postamble) around a script's menu loop.

    The cases were never self-contained. Gamebar and Control Panel call
    Run-Trusted, which the preamble defines; the driver scripts install
    7-Zip or the NVIDIA control panel there; ReBar downloads the profile
    inspector its cases import with; Services makes its restore point
    there; and most of them check for an internet connection before
    offering the menu. Extracting cases alone shipped options that died
    on an undefined function or a missing tool. The two driver-install
    scripts also keep working after the loop (color management, MSI
    mode), and that code was simply dropped.

    What stays out is the menu itself: the show-menu function, its calls,
    and the top-level Write-Host lines that printed the choices.
    """
    m = re.search(r"(?m)^[ \t]*(?::\w+[ \t]+)?while\s*\(\$true\)\s*\{",
                  pslex.mask(text), re.IGNORECASE)
    if not m:
        return "", ""
    pre = text[:m.start()]
    post = text[pslex.match_brace(text, text.index("{", m.start())):]
    defs = pslex.function_definitions(pre)
    if "show-menu" in defs:
        _, a, b = defs["show-menu"]
        pre = pre[:a] + pre[b:]
    depths = pslex.brace_depths(pre)
    masked = pslex.mask(pre, strings=False)
    keep = []
    for line, mline, depth in zip(pre.splitlines(keepends=True),
                                  masked.splitlines(keepends=True), depths):
        stripped = mline.strip()
        if depth == 0 and (stripped.lower().startswith("write-host")
                           or stripped.lower() == "show-menu"):
            continue
        keep.append(line)
    return "".join(keep), post


def clean_body(body: str, drop_top_exit: bool = False) -> str:
    """Remove console cosmetics from real code, and only real code.

    Here-string payloads keep every line: they're files other programs
    run, and the old blanket regexes were editing RunOnce scripts by
    accident. `exit` needs the same care. At the top level it's the end
    of a menu case, so it becomes `return` and the app's error-count
    epilogue still runs. Inside a conditional it's a guard (every one
    upstream is the internet check), and deleting it left the guard
    printing "Internet Connection Required" and then carrying on into
    the downloads anyway, so it becomes a throw the runner reports.
    """
    depths = pslex.brace_depths(body)
    masked = pslex.mask(body)
    out = []
    for line, mline, depth in zip(body.splitlines(keepends=True),
                                  masked.splitlines(keepends=True), depths):
        stripped = mline.strip()
        if re.fullmatch(r"Clear-Host|Pause|show-menu|break\s+MainLoop",
                        stripped, re.IGNORECASE):
            continue
        exit_m = re.fullmatch(r"exit(?:\s+(\d+))?", stripped, re.IGNORECASE)
        if exit_m:
            indent = line[:len(line) - len(line.lstrip())]
            if depth > 0 and exit_m.group(1) is None:
                out.append(indent + 'throw "The script stopped itself at a '
                           'precondition check. The log line above says why."\n')
            elif exit_m.group(1) not in (None, "0"):
                out.append(indent + f'throw "The script exited with code {exit_m.group(1)}."\n')
            elif not drop_top_exit:
                out.append(indent + "return\n")
            continue
        out.append(line)
    return "".join(out).strip("\n").rstrip() + "\n"


def normalize(body: str) -> str:
    body = body.replace('`"', '"').replace("`n", " ").replace("`t", " ")
    return body.replace("\\\\", "\\").replace('\\"', '"')


_UNMODELED = re.compile(
    r"\bregedit(?:\.exe)?\b"
    r"|\bsc(?:\.exe)?\s+(?:config|create|delete|stop|start)\b"
    r"|\bpowercfg\b|\bbcdedit\b"
    r"|\w*AppxPackage\b|WindowsCapability|WindowsOptionalFeature"
    r"|\b\w*MMAgent\b|NetAdapter|BitLocker"
    r"|\b(?:Set|New)-Service\b|\bschtasks\b|ScheduledTask"
    r"|\bRun-Trusted\s+\"|\bInvoke-Expression\b"
    r"|\bInvoke-VerifiedDownload\b|\bIWR\b|\bInvoke-WebRequest\b"
    r"|\b(?:Copy|Move|Remove|New)-Item\b|\bSet-Content\b|\bExpand-Archive\b"
    r"|\bCheckpoint-Computer\b|\bEnable-ComputerRestore\b"
    r"|\bInstallHinfSection\b|\bmsiexec\b|\btakeown\b"
    r"|\bProcessorAffinity\b|\bPriorityClass\b"
    r"|\bshutdown(?:\.exe)?\b|Setup\.exe\b|\bAdd-Type\b|\.Save\("
    r"|\bStart-Process\b[^\r\n]*\.exe",
    re.IGNORECASE)

SIG_CAP = 64
DELETE_CAP = 32


def signature(body: str, whole: str = None):
    """(signature, deletes, complete) from the option's own code.

    Here-string contents don't count. A .reg payload or a RunOnce script
    full of `reg add` lines isn't something this script writes, and
    reading a signature out of it let the app claim it had detected a
    state it had never actually checked.
    """
    code = pslex.mask(body, strings=False)
    whole_code = pslex.mask(whole if whole is not None else body, strings=False)
    normalized = normalize(code)
    sig = []
    seen = set()
    found = REG_ADD.findall(normalized) or REG_ADD_LOOSE.findall(normalized)
    for key, name, reg_type, val in found:
        if key.startswith("$") or name.startswith("$"):
            continue
        if not key.upper().startswith(("HKLM", "HKCU", "HKEY")):
            continue
        ident = (key.lower(), name.lower())
        if ident in seen:
            continue
        seen.add(ident)
        kind = reg_type.upper()
        if kind == "REG_BINARY":
            binary = re.sub(r"[\s,]", "", val)
            binary = re.sub(r"^0x", "", binary, flags=re.IGNORECASE)
            if not binary or not re.fullmatch(r"[0-9a-fA-F]+", binary):
                continue
            sig.append({"key": key, "name": name, "value": binary.upper(), "kind": "binary"})
        elif kind in ("REG_DWORD", "REG_QWORD"):
            try:
                number = int(val, 0)
            except ValueError:
                try:
                    number = int(val, 10)
                except ValueError:
                    continue
            sig.append({"key": key, "name": name, "value": number,
                        "kind": "qword" if kind == "REG_QWORD" else "dword"})
        else:
            sig.append({"key": key, "name": name, "value": val, "kind": "string"})
    for path, name, val in SET_ITEMPROP.findall(normalized):
        key = path.replace("HKLM:", "HKEY_LOCAL_MACHINE").replace("HKCU:", "HKEY_CURRENT_USER")
        ident = (key.lower(), name.lower())
        if ident in seen:
            continue
        seen.add(ident)
        sig.append({"key": key, "name": name, "value": int(val), "kind": "dword"})
    deletes = [{"key": k, "name": n, "kind": "deleted"} for k, n in REG_DELETE.findall(normalized)]

    complete = bool(sig or deletes)
    if len(sig) > SIG_CAP or len(deletes) > DELETE_CAP:
        complete = False
    if _UNMODELED.search(whole_code):
        complete = False
    for line in normalized.splitlines():
        if re.search(r"\breg\s+add\b", line, re.I) and not (
                REG_ADD.search(line) or REG_ADD_LOOSE.search(line)):
            complete = False
        if re.search(r"\breg\s+add\b[^\r\n]*\$", line, re.I):
            complete = False
        if re.search(r"\breg\s+delete\b", line, re.I) and not REG_DELETE.search(line):
            complete = False
        if re.search(r"\b(?:Set|New)-ItemProperty\b", line, re.I) and \
                "IsReadOnly" not in line and not SET_ITEMPROP.search(line):
            complete = False
    if re.search(r"\bforeach\b|\bForEach-Object\b", code, re.I) and \
            re.search(r"\breg\s+(?:add|delete)\b|ItemProperty", code, re.I):
        complete = False
    return sig[:SIG_CAP], deletes[:DELETE_CAP], complete


READHOST_PROMPT = re.compile(r'Read-Host\s+(?:-Prompt\s+)?"([^"]*)"', re.IGNORECASE)


def extract_inputs(body: str):
    code = pslex.mask(body, strings=False)
    return [p.strip() for p in READHOST_PROMPT.findall(code) if p.strip()]


_RESTART = re.compile(
    r"\bshutdown(?:\.exe)?\b[^\r\n]*\s[-/](?:fw|r|s)(?=[\s\"']|$)"
    r"|\b(?:Restart|Stop)-Computer\b", re.IGNORECASE)


def interaction_notes(body: str, inputs, has_risk: bool, unverified):
    """What will happen on screen, minus the console chatter.

    The old version pasted every Write-Host line into a dialog, which
    meant nearly every option prompted and the prompts stopped meaning
    anything. Console output goes to the log while the script runs.
    """
    notes = []
    if not has_risk:
        if _RESTART.search(body):
            notes.append("This restarts or shuts down the PC by itself. Save your work first.")
        if re.search(r"bcdedit[^\r\n]*safeboot\s+minimal", body, re.I):
            notes.append("This switches Windows to Safe Mode for the next boot.")
        if re.search(r"CurrentVersion\\RunOnce`?\"\s+/v", body, re.I):
            notes.append("This registers a script to run automatically on the next boot.")
    code = pslex.mask(body, strings=False)
    if re.search(r"\b(?:ShowDialog|OpenFileDialog|PromptForChoice|ReadKey)\b", code, re.I):
        notes.append("A file picker or dialog opens while this runs, and the script "
                     "waits for you. It may open behind other windows.")
    if len(re.findall(r"\bRead-Host\b", code, re.I)) > len(inputs):
        notes.append("The script asks for console input beyond what the app collects, "
                     "so that part may not get an answer.")
    if re.search(r"RadeonSoftware\.exe", body, re.I):
        notes.append("AMD Software opens briefly while the settings are applied.")
    for url in dict.fromkeys(unverified):
        notes.append(f"One download isn't verified before it's used: {url}. There's "
                     "no pinned hash or signature to check it against here, so the "
                     "app uses whatever that URL serves. Everything else this option "
                     "downloads is hash-pinned or signature-checked before it's used.")
    return "\n\n".join(notes) if notes else None


_LAUNCH = re.compile(
    r'^Start-Process\s+(?:-FilePath\s+)?(?:"([^"]+)"|(\S+))'
    r'(?:\s+-ArgumentList\s+"([^"]*)")?\s*$', re.IGNORECASE)


def parse_launch(body: str):
    """(target, arguments) when the whole option is one Start-Process.

    Anything more than one statement runs as a script instead. The old
    version took the first Start-Process target from bodies of up to six
    lines and threw the rest away, arguments included, so Pointer
    Precision opened Control Panel's front page instead of the mouse
    tab and the UWP check never listed a single package.
    """
    lines = [l.strip() for l in pslex.mask(body, strings=False).splitlines()
             if l.strip() and l.strip().lower() != "return"]
    if len(lines) != 1:
        return None
    m = _LAUNCH.match(lines[0])
    if not m:
        return None
    target = m.group(1) or m.group(2)
    if target.lower().startswith(("powershell", "cmd", "$")):
        return None
    return target, m.group(3)


def control_for(options) -> str:
    applies = [o for o in options if o["kind"] == "apply"]
    if not applies:
        return "actions"
    if len(applies) == 1 and len(options) == 1:
        return "button"
    return "dropdown"


def check_functions(script_path: str, label: str, body: str, known: set):
    defined = set(pslex.function_definitions(body))
    masked = pslex.mask(body)
    for name in known:
        if name in defined:
            continue
        if re.search(r"(?i)\b" + re.escape(name) + r"\b", masked):
            raise ValueError(
                f"{script_path} :: {label}: calls {name}, which this body "
                "never defines (preamble capture missed it?)")


def main() -> int:
    src = Path(sys.argv[1])
    scripts_out = Path(sys.argv[2])
    json_out = Path(sys.argv[3])
    scripts_out.mkdir(parents=True, exist_ok=True)
    categories = []
    total = 0
    stats = {"dropdown": 0, "button": 0, "actions": 0}
    hardening_stats: dict = {}
    problems = []
    warnings = []

    for folder in sorted(p for p in src.iterdir() if p.is_dir() and p.name in CATEGORY_META):
        cat_name, cat_desc = CATEGORY_META[folder.name]
        tweaks = []
        for ps1 in sorted(folder.glob("*.ps1")):
            raw = ps1.read_text(encoding="utf-8", errors="replace")
            text = strip_scaffolding(raw)
            stem = ps1.stem
            m = re.match(r"(\d+)\s+(.*)", stem)
            order, name = (int(m.group(1)), m.group(2)) if m else (99, stem)
            script_path = f"{folder.name}/{ps1.name}"
            name = NAME_OVERRIDES.get(script_path, name)
            known_functions = set(pslex.function_definitions(text)) | {
                "invoke-verifieddownload", "get-ultimatestagingdir"}

            menu_items = extract_menu(text)
            cases = find_switch_cases(text)
            raw_options = []
            if menu_items and cases:
                preamble, postamble = split_script(text)
                for num, label in menu_items:
                    if num not in cases:
                        continue
                    case = clean_body(cases[num], drop_top_exit=bool(postamble.strip()))
                    if not case.strip() or case.strip() == "return":
                        continue
                    # A one-statement case (open a page, restart to BIOS)
                    # needs none of the setup around it, and making TO BIOS
                    # download a profile inspector first would let a dead
                    # mirror block a reboot.
                    statements = [l for l in pslex.mask(case, strings=False).splitlines()
                                  if l.strip() and l.strip() != "return"]
                    if len(statements) <= 1:
                        raw_options.append((label, case, f"{script_path}#opt{num}", case))
                        continue
                    parts = [clean_body(preamble, drop_top_exit=True)] if preamble.strip() else []
                    parts.append(case)
                    if postamble.strip():
                        parts.append(clean_body(postamble))
                    raw_options.append((label, "\n".join(p for p in parts if p.strip()),
                                        f"{script_path}#opt{num}", case))
            else:
                full = clean_body(text)
                raw_options.append(("Run", full, f"{script_path}#full", full))

            options = []
            for label, body, body_file, case in raw_options:
                # The ARM64 variant is derived before hardening so the arch
                # swaps keep matching upstream text, then it goes through
                # exactly the same hardening as the x64 body. It used to
                # skip it entirely, Temp staging and all.
                variant = arm64_variant(script_path, body)
                noop = script_path in ARM64_BODIES
                body, unverified = apply_hardening(script_path, body, hardening_stats)
                launch = parse_launch(body)
                risk = risk_for(script_path, label)
                hits = danger_hits(body)
                if hits and not risk:
                    # A missing warning is worth shouting about, but it is
                    # not a reason to drop an upstream script.
                    warnings.append(
                        f"{script_path} :: {label}: {', '.join(hits)}, but "
                        "hardening.py has no risk entry for it")

                if launch and not hits:
                    opt = {"label": "Open" if label == "Run" else label,
                           "kind": "launch", "target": launch[0], "body": body}
                    if launch[1]:
                        opt["arguments"] = launch[1]
                else:
                    kind = "check" if ("check" in label.lower() and not hits) else "apply"
                    opt = {"label": label, "kind": kind,
                           "bodyFile": body_file, "body": body}
                    sig, dels, complete = signature(case, whole=body)
                    if sig:
                        opt["signature"] = sig
                    if dels:
                        opt["deletes"] = dels
                    if sig or dels:
                        opt["signatureComplete"] = complete
                inputs = extract_inputs(body)
                if inputs:
                    opt["inputs"] = inputs
                if risk:
                    opt["risk"], opt["riskText"] = risk
                notes = interaction_notes(body, inputs, bool(risk), unverified)
                if notes:
                    opt["confirmation"] = notes
                if variant:
                    variant, _ = apply_hardening(script_path, variant, hardening_stats)
                    opt["arm64Body"] = variant
                    if noop:
                        opt["arm64Noop"] = True
                try:
                    validate_body(script_path, label, body)
                    check_functions(script_path, label, body, known_functions)
                    if variant:
                        validate_body(script_path, label + " (ARM64)", variant)
                except ValueError as e:
                    problems.append(str(e))
                options.append(opt)

            # Advanced options without a specific risk entry get the
            # generic Advanced review in the app, which is the one prompt
            # the ConfirmAdvanced setting is allowed to turn off.

            control = control_for(options)
            stats[control] += 1
            recommended = next((o["label"] for o in options
                                if "recommended" in o["label"].lower()), None)
            tweak = {
                "id": f"{cat_name.lower()}-{order}-{re.sub(r'[^a-z0-9]+', '-', (m.group(2) if m else stem).lower()).strip('-')}",
                "name": name,
                "description": DESCRIPTIONS.get(script_path, ""),
                "order": order,
                "script": script_path,
                "control": control,
                "options": options,
            }
            if recommended:
                tweak["recommended"] = recommended
            if cat_name == "Advanced" or any(o.get("risk") == "high" for o in options):
                tweak["risk"] = "high"
            tweaks.append(tweak)
            total += 1
            dst = scripts_out / folder.name
            dst.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ps1, dst / ps1.name)
        categories.append({"name": cat_name, "folder": folder.name,
                             "description": cat_desc, "tweaks": tweaks})

    for warning in warnings:
        print(f"WARNING: no risk entry: {warning}", file=sys.stderr)
    if problems:
        print("REFUSING to emit the catalog (structural breakage only):", file=sys.stderr)
        for problem in problems:
            print(f"  - {problem}", file=sys.stderr)
        return 1

    digest = hashlib.sha256()
    for ps1 in sorted(src.rglob("*.ps1")):
        digest.update(ps1.relative_to(src).as_posix().encode())
        digest.update(b"\0")
        digest.update(ps1.read_bytes())
        digest.update(b"\0")
    upstream_commit = None
    try:
        remote = subprocess.run(
            ["git", "-C", str(src), "remote", "get-url", "origin"],
            capture_output=True, text=True, timeout=10).stdout.strip()
        if "fr33thyfr33thy/ultimate" in remote.lower():
            upstream_commit = subprocess.run(
                ["git", "-C", str(src), "rev-parse", "HEAD"],
                capture_output=True, text=True, timeout=10).stdout.strip() or None
    except Exception:
        upstream_commit = None

    doc = {
        "library": "FR33THY Ultimate",
        "source": "https://github.com/FR33THYFR33THY/Ultimate",
        "license": "MIT (c) FR33THY",
        "generator": {"tool": "tools/catalog_gen.py", "version": GENERATOR_VERSION},
        "upstream": {"commit": upstream_commit, "treeSha256": digest.hexdigest()},
        "categories": categories,
    }
    missing = [t["script"] for c in categories for t in c["tweaks"] if not t["description"]]
    if missing:
        print(f"WARNING: {len(missing)} tweaks have no description: {missing[:5]}")
    json_out.parent.mkdir(parents=True, exist_ok=True)
    json_out.write_text(json.dumps(doc, indent=1, ensure_ascii=False), encoding="utf-8")
    print(f"tweaks: {total}  controls: {stats}")
    print(f"hardening: {hardening_stats}")
    print(f"upstream: commit={upstream_commit} treeSha256={digest.hexdigest()}")
    print(f"json: {json_out} ({json_out.stat().st_size/1024:.0f} KB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
