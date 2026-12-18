using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using UltimateWinUI.Models;

namespace UltimateWinUI.Services;

/// <summary>What a run actually did, as opposed to how it exited.</summary>
/// <param name="ExitCode">PowerShell's exit code, or -1 when it never started.</param>
/// <param name="ErrorCount">
/// Errors the script recorded, from the ULTIMATE_ERRORS epilogue. -1 means
/// the epilogue never ran, which happens when the script restarts the PC
/// or something kills it. Scripts run with Continue, so a script can fail
/// at half of what it tried and still exit 0; this is the number that says so.
/// </param>
/// <param name="Launched">A launch option: something opened, nothing changed.</param>
/// <param name="Cancelled">
/// The user stopped it. When the script had already started, everything it
/// did before the process tree was killed is still done.
/// </param>
/// <param name="CancelledBeforeStart">
/// Cancelled while queued or before PowerShell started, so the script
/// never ran at all.
/// </param>
public sealed record RunResult(int ExitCode, int ErrorCount, bool Launched = false,
                               bool Cancelled = false, bool CancelledBeforeStart = false)
{
    public bool Clean => ExitCode == 0 && ErrorCount == 0;
}

/// <summary>
/// Runs tweak options without ever showing a console:
///
///   apply/check options -> the option's script body is staged in a fresh
///     per-run directory under an ACL-restricted work dir in ProgramData
///     and run with Windows PowerShell, hidden, output piped to the log.
///     One at a time: these scripts stop services, delete folders and
///     rewrite the registry, and two of them at once is how you get a
///     state neither of them intended.
///
///   launch options -> opened through the shell, arguments included, and
///     never queued behind a running script.
///
/// The app itself runs elevated (see app.manifest), so children inherit
/// admin rights and the scripts never relaunch into a visible console.
/// </summary>
public sealed class Runner
{
    private readonly LogService _log;
    private readonly string _workDir;
    private readonly string? _workDirError;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public static bool IsArm64 =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
        System.Runtime.InteropServices.Architecture.Arm64;

    public Runner(LogService log)
    {
        _log = log;
        _workDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "UltimateWinUI", "work");
        _workDirError = PrepareWorkDir(_workDir);
        if (_workDirError != null)
            _log.Write("Work directory refused: " + _workDirError);
        else
            SweepStale();
    }

    public async Task<RunResult> RunOptionAsync(
        Tweak tweak, TweakOption option, IReadOnlyList<string>? inputs = null,
        CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
            return new RunResult(-1, -1, Cancelled: true, CancelledBeforeStart: true);
        if (option.Kind == "launch" && !(IsArm64 && option.Arm64Noop))
        {
            Launch(option);
            _log.Write($"{tweak.Name}: opened {option.Target} {option.Arguments}".TrimEnd());
            return new RunResult(0, 0, Launched: true);
        }
        if (_workDirError != null)
            throw new InvalidOperationException(_workDirError);

        if (_gate.CurrentCount == 0)
            _log.Write($"{tweak.Name} is queued behind the script that's already running.");
        try
        {
            await _gate.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            _log.Write($"{tweak.Name} was cancelled while it was queued. It never ran.");
            return new RunResult(-1, -1, Cancelled: true, CancelledBeforeStart: true);
        }
        try
        {
            if (token.IsCancellationRequested)
                return new RunResult(-1, -1, Cancelled: true, CancelledBeforeStart: true);
            var body = IsArm64 && option.Arm64Body != null ? option.Arm64Body : option.Body;
            if (IsArm64 && option.Arm64Body != null)
                _log.Write(option.Arm64Noop
                    ? "This tweak has no ARM64 equivalent. The ARM64 body explains why and changes nothing."
                    : "Using the ARM64 variant of this script (native ARM64 payload).");
            _log.Write($"--- {tweak.Name} -> {option.Label} ---");
            var result = await RunScriptAsync(
                $"{Sanitize(tweak.Id)}-{Sanitize(option.Label)}.ps1", Wrap(body), inputs, token);
            if (result.Cancelled)
                _log.Write(result.CancelledBeforeStart
                    ? $"--- {tweak.Name} was cancelled before PowerShell started ---"
                    : $"--- {tweak.Name} was cancelled by the user; the script may have partly applied ---");
            else
                _log.Write(result.ErrorCount < 0
                ? $"--- {tweak.Name} finished (exit {result.ExitCode}, no error report; the script may have restarted the PC) ---"
                : $"--- {tweak.Name} finished (exit {result.ExitCode}, {result.ErrorCount} errors) ---");
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The body runs inside a script block so its own `return` (the end of a
    /// menu case) and its guard throws (no internet, a download that failed
    /// verification) land here instead of taking the epilogue with them.
    /// $Error is cleared first, so the count belongs to this script alone.
    /// Note that -ErrorAction SilentlyContinue still records into $Error:
    /// upstream uses it for "this may not exist" as much as for real
    /// failures, which is why the app treats a non-zero count as "not
    /// verified" rather than "failed", and lets a matching registry
    /// signature speak for itself.
    /// </summary>
    private static string Wrap(string body) =>
        "$ErrorActionPreference = 'Continue'\n" +
        "$ProgressPreference = 'SilentlyContinue'\n" +
        "$Error.Clear()\n" +
        "$UltimateFatal = $false\n" +
        "try {\n& {\n" + body + "\n}\n} catch {\n" +
        "$UltimateFatal = $true\n" +
        "Write-Host \"Script stopped: $($_.Exception.Message)\"\n" +
        "}\n" +
        "$UltimateErrors = $Error.Count\n" +
        "if ($UltimateFatal -and $UltimateErrors -eq 0) { $UltimateErrors = 1 }\n" +
        "Write-Output \"ULTIMATE_ERRORS=$UltimateErrors\"\n" +
        "if ($UltimateFatal) { exit 1 }\n";

    public void Launch(TweakOption option)
    {
        if (string.IsNullOrWhiteSpace(option.Target))
        {
            if (!string.IsNullOrWhiteSpace(option.Body))
                _ = RunInlineAsync(option.Body);
            return;
        }
        Process.Start(new ProcessStartInfo
        {
            FileName = option.Target,
            Arguments = option.Arguments ?? "",
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// Creates a restore point and then checks that one actually exists.
    /// Checkpoint-Computer fails quietly for the most ordinary reasons
    /// (System Protection off, a point already made today), and the old
    /// version reported success either way, which is worse than not
    /// offering the setting at all.
    /// </summary>
    public async Task<bool> CreateRestorePointAsync()
    {
        if (_workDirError != null)
        {
            _log.Write("Restore point skipped: " + _workDirError);
            return false;
        }
        _log.Write("Creating restore point (UltimateWinUI)...");
        await _gate.WaitAsync();
        try
        {
            var result = await RunScriptAsync("restore-point.ps1", RestorePointScript, null);
            var ok = result.ExitCode == 0;
            _log.Write(ok
                ? "Restore point created and verified."
                : "Restore point FAILED. The log above says why; System Protection " +
                  "being off for the system drive is the usual reason.");
            return ok;
        }
        finally
        {
            _gate.Release();
        }
    }

    private const string RestorePointScript = """
        $ErrorActionPreference = 'Stop'
        $key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
        $before = Get-ComputerRestorePoint -ErrorAction SilentlyContinue |
            Sort-Object SequenceNumber -Descending | Select-Object -First 1
        $beforeSeq = if ($before) { $before.SequenceNumber } else { 0 }
        $previous = (Get-ItemProperty -Path $key -Name 'SystemRestorePointCreationFrequency' -ErrorAction SilentlyContinue).SystemRestorePointCreationFrequency
        try {
            # Without this, Windows refuses a second point within 24 hours
            # and Checkpoint-Computer just throws.
            New-ItemProperty -Path $key -Name 'SystemRestorePointCreationFrequency' -Value 0 -PropertyType DWord -Force | Out-Null
            Enable-ComputerRestore -Drive "$env:SystemDrive\" -ErrorAction Stop
            Checkpoint-Computer -Description 'UltimateWinUI' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop
        } finally {
            if ($null -eq $previous) {
                Remove-ItemProperty -Path $key -Name 'SystemRestorePointCreationFrequency' -ErrorAction SilentlyContinue
            } else {
                Set-ItemProperty -Path $key -Name 'SystemRestorePointCreationFrequency' -Value $previous
            }
        }
        $newest = Get-ComputerRestorePoint | Sort-Object SequenceNumber -Descending | Select-Object -First 1
        if ($null -eq $newest -or $newest.SequenceNumber -le $beforeSeq -or $newest.Description -ne 'UltimateWinUI') {
            throw "Checkpoint-Computer returned, but no new 'UltimateWinUI' restore point exists (newest is #$($newest.SequenceNumber) '$($newest.Description)')."
        }
        Write-Output "Restore point #$($newest.SequenceNumber) created at $($newest.CreationTime)."
        Write-Output "ULTIMATE_ERRORS=0"
        """;

    private async Task RunInlineAsync(string body)
    {
        try
        {
            if (_workDirError != null) return;
            await RunScriptAsync($"inline-{Guid.NewGuid():N}.ps1", Wrap(body), null);
        }
        catch (Exception ex)
        {
            _log.Write("Inline launch failed: " + ex.Message);
        }
    }

    private async Task<RunResult> RunScriptAsync(
        string fileName, string script, IReadOnlyList<string>? inputs,
        CancellationToken token = default)
    {
        var runDir = Path.Combine(_workDir, $"run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(runDir);
        try
        {
            var path = Path.Combine(runDir, fileName);
            // Windows PowerShell 5.1 reads a BOM-less file as the system ANSI
            // code page, which mangles every non-ASCII character in the body.
            await File.WriteAllTextAsync(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            // Hold the file open before hashing it, so the logged hash is the
            // hash of the bytes that ran and nothing can swap them in between.
            await using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (var sha = SHA256.Create())
                _log.Write($"Staged script SHA256: {Convert.ToHexString(sha.ComputeHash(hold))}");
            return await RunPowerShellHiddenAsync(path, runDir, inputs, token);
        }
        finally
        {
            try { Directory.Delete(runDir, recursive: true); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Work directory
    //
    // ProgramData rather than the user's local app data: the installer can
    // create it hardened, and a dev build that finds it missing creates it
    // the same way. If it's already there and isn't what it should be, the
    // app refuses to use it instead of repairing it, because a directory
    // an unprivileged user owns may already contain something planted for
    // the next elevated run.
    // ------------------------------------------------------------------

    private string? PrepareWorkDir(string workDir)
    {
        try
        {
            var parent = Path.GetDirectoryName(workDir)!;
            if (Directory.Exists(parent) && IsReparsePoint(parent))
                return $"{parent} is a reparse point (junction or symlink), so scripts " +
                       "staged under it wouldn't be where the app thinks they are. " +
                       "Delete it and restart the app.";
            if (!Directory.Exists(parent))
                CreateHardened(parent);

            if (!Directory.Exists(workDir))
                CreateHardened(workDir);

            if (IsReparsePoint(workDir))
                return $"{workDir} is a reparse point (junction or symlink). Delete it and restart the app.";
            var owner = new DirectoryInfo(workDir).GetAccessControl()
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null || (owner.Value != "S-1-5-32-544" && owner.Value != "S-1-5-18"))
                return $"{workDir} is owned by {owner?.Value ?? "an unknown account"}, not " +
                       "Administrators or SYSTEM. An owner keeps WRITE_DAC whatever the ACL " +
                       "says, so the app won't stage elevated scripts there. Delete the " +
                       "folder and restart the app, and it will recreate it hardened.";
            return null;
        }
        catch (Exception ex)
        {
            return $"the work directory {workDir} could not be prepared: {ex.Message}";
        }
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void CreateHardened(string dir)
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[]
                 {
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), admins,
                 })
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(admins);
        // Creating it with the ACL in one step leaves no window where the
        // directory exists with ProgramData's permissive default ACL.
        security.CreateDirectory(dir);
    }

    /// <summary>
    /// Removes run directories a crash left behind and staging directories
    /// older than a week, skipping anything a RunOnce entry still points at.
    /// Those are the Safe Mode scripts for a reboot that hasn't happened
    /// yet, and deleting one would leave Windows booting into Safe Mode
    /// with nothing to bring it back out.
    /// </summary>
    private void SweepStale()
    {
        try
        {
            var referenced = RunOnceReferences();
            bool Referenced(string dir) =>
                referenced.Exists(v => v.Contains(dir, StringComparison.OrdinalIgnoreCase));

            foreach (var dir in Directory.GetDirectories(_workDir, "run-*"))
                if (!Referenced(dir) && !IsReparsePoint(dir))
                    try { Directory.Delete(dir, recursive: true); } catch { }

            var staging = Path.Combine(Path.GetDirectoryName(_workDir)!, "Staging");
            if (!Directory.Exists(staging) || IsReparsePoint(staging)) return;
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var dir in Directory.GetDirectories(staging))
                if (!Referenced(dir) && !IsReparsePoint(dir) &&
                    Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    try { Directory.Delete(dir, recursive: true); } catch { }
        }
        catch (Exception ex)
        {
            _log.Write("Could not sweep stale run directories: " + ex.Message);
        }
    }

    private static List<string> RunOnceReferences()
    {
        var values = new List<string>();
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            foreach (var path in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                         @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
                     })
            {
                try
                {
                    using var key = hive.OpenSubKey(path);
                    if (key == null) continue;
                    foreach (var name in key.GetValueNames())
                        if (key.GetValue(name) is string value)
                            values.Add(value);
                }
                catch { }
            }
        return values;
    }

    private async Task<RunResult> RunPowerShellHiddenAsync(
        string scriptPath, string runDir, IReadOnlyList<string>? inputs = null,
        CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
            return new RunResult(-1, -1, Cancelled: true, CancelledBeforeStart: true);
        // The full path, not "powershell.exe": PATH is user-writable in
        // places, and this process is elevated.
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var psi = new ProcessStartInfo
        {
            FileName = powershell,
            WorkingDirectory = runDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var arg in new[]
                 { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", scriptPath })
            psi.ArgumentList.Add(arg);

        var errorCount = -1;
        var outputClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                outputClosed.TrySetResult(true);
                return;
            }
            if (e.Data.StartsWith("ULTIMATE_ERRORS=", StringComparison.Ordinal) &&
                int.TryParse(e.Data["ULTIMATE_ERRORS=".Length..], out var n))
                errorCount = n;
            else
                _log.Write(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) errorClosed.TrySetResult(true);
            else _log.Write("ERR: " + e.Data);
        };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            _log.Write("Failed to start PowerShell: " + ex.Message);
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return new RunResult(-1, -1);
        }

        // Cancellation kills the whole tree, not just PowerShell: the
        // script may have started a driver installer or a cleanup tool,
        // and leaving that running wouldn't be cancelling anything the
        // user cares about. Registering after Start means a cancel that
        // landed during startup fires this immediately. Work the script
        // already scheduled elsewhere, a Safe Mode RunOnce entry say, is
        // not in the tree and stays scheduled; the UI says so.
        using var killOnCancel = token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            if (inputs != null)
                foreach (var line in inputs)
                    proc.StandardInput.WriteLine(line);
        }
        catch (Exception ex)
        {
            _log.Write("Failed to send input to PowerShell: " + ex.Message);
        }
        finally
        {
            try { proc.StandardInput.Close(); } catch { }
        }

        // No timeout on the script itself: driver installs legitimately take
        // as long as they take. The pipes are another matter. A child the
        // script started can inherit them and hold them open long after
        // PowerShell exits, and waiting on that forever hangs the app.
        await proc.WaitForExitAsync();
        var pipes = Task.WhenAll(outputClosed.Task, errorClosed.Task);
        if (await Task.WhenAny(pipes, Task.Delay(TimeSpan.FromSeconds(5))) != pipes)
            _log.Write("PowerShell exited but a child process is still holding its " +
                       "output pipes, so the app stopped waiting for more log lines.");
        // An error report means the body ran to its end before the kill
        // landed, so a cancel clicked in the last instant still counts as
        // the finished run it actually was.
        var cancelled = token.IsCancellationRequested && errorCount < 0;
        if (cancelled)
            _log.Write("Cancelled. The PowerShell process tree was killed, and " +
                       "whatever the script did before that is still done.");
        return new RunResult(proc.ExitCode, errorCount, Cancelled: cancelled);
    }

    private static string Sanitize(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '-' && chars[i] != '_')
                chars[i] = '-';
        var s = new string(chars);
        return s.Length > 60 ? s[..60] : s;
    }
}
