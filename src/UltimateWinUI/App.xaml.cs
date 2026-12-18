using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UltimateWinUI.Models;
using UltimateWinUI.Services;

namespace UltimateWinUI;

/// <summary>
/// How a run ended. Cancelled has to be its own answer: it used to share
/// "false" with a script that ran and reported errors, so a Check the user
/// backed out of still threw them onto the Logs page, and a failed run
/// couldn't be told apart from one that never happened. Interrupted is
/// separate again: the script did start and the user stopped it, so it may
/// have partly applied and its log is worth showing.
/// </summary>
public enum RunOutcome
{
    Cancelled,
    Succeeded,
    Failed,
    Interrupted,
}

public partial class App : Application
{
    public static CatalogDoc Catalog { get; private set; } = null!;
    public static AppSettings Settings { get; private set; } = null!;
    public static StateStore Store { get; private set; } = null!;
    public static LogService Log { get; private set; } = null!;
    public static Runner Runner { get; private set; } = null!;
    public static MainWindow Window { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
    }

    // Held for the process lifetime. Two elevated instances would each
    // think they own the work directory sweep, the state store and the
    // one-script-at-a-time gate, and none of those survive being shared.
    private static Mutex? _instanceMutex;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _instanceMutex = new Mutex(true, @"Global\UltimateWinUI-single-instance", out var firstInstance);
        if (!firstInstance)
        {
            Exit();
            return;
        }

        Settings = AppSettings.Load();
        Catalog = CatalogService.Load();
        Store = new StateStore();
        Log = new LogService();
        Runner = new Runner(Log);

        Log.Write($"UltimateWinUI started. {CountTweaks()} tweaks loaded from the FR33THY Ultimate library.");

        Window = new MainWindow();
        Window.Activate();
        Window.ApplyTheme(Settings.Theme);
        Window.NavigateStartupPage();

        var wrongUser = WrongUserWarning();
        if (wrongUser != null)
        {
            Log.Write(wrongUser);
            Window.ShowInfo("Per-user tweaks will go to the wrong account", wrongUser, InfoBarSeverity.Warning);
        }

        // Detect current states off the UI thread, then refresh whatever is shown.
        _ = Task.Run(() =>
        {
            Detector.DetectAll(Catalog, Store);
            Log.Write("State detection finished.");
            Window.DispatcherQueue.TryEnqueue(() => Window.RefreshCurrentPage());
        });
    }

    private static int CountTweaks()
    {
        var n = 0;
        foreach (var c in Catalog.Categories) n += c.Tweaks.Count;
        return n;
    }

    /// <summary>
    /// The app runs elevated, and elevation doesn't always mean the person
    /// sitting at the PC: "Run as different user", or a UAC prompt answered
    /// with a separate admin account, gives the process that account's
    /// token. Every HKCU tweak then lands in the admin's hive and the
    /// signed-in user sees nothing change, with no error anywhere to
    /// explain it. Comparing the token against the console session user
    /// catches that at startup.
    /// </summary>
    private static string? WrongUserWarning()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var tokenSid = identity.User;
            if (tokenSid == null) return null;
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return null;
            var user = QuerySessionString(session, 5);   // WTSUserName
            var domain = QuerySessionString(session, 7); // WTSDomainName
            if (string.IsNullOrWhiteSpace(user)) return null;
            var account = string.IsNullOrWhiteSpace(domain)
                ? new NTAccount(user)
                : new NTAccount(domain, user);
            if (account.Translate(typeof(SecurityIdentifier)) is not SecurityIdentifier consoleSid ||
                consoleSid.Equals(tokenSid))
                return null;
            return $"UltimateWinUI is running as {identity.Name}, but {account.Value} is signed in " +
                   "at this PC. Tweaks that write HKCU (mouse, theme, Explorer, browser settings " +
                   $"and plenty more) will change {identity.Name}'s profile, not {account.Value}'s, " +
                   "and they'll look like they did nothing. Sign in as an administrator, or " +
                   "elevate with the signed-in account, to fix it.";
        }
        catch
        {
            // A session query that fails (a service session, a locked-down
            // terminal services policy) must not keep the app from starting.
            return null;
        }
    }

    private static string? QuerySessionString(uint sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out _))
            return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    // Runs in flight, by tweak id, so the Cancel button on a busy card can
    // stop its own script without touching one queued behind it. Only the
    // UI thread adds, cancels or removes entries.
    private static readonly Dictionary<string, CancellationTokenSource> _runs = new();

    public static void CancelRun(string tweakId)
    {
        if (_runs.TryGetValue(tweakId, out var run))
            run.Cancel();
    }

    /// <summary>
    /// Shared apply pipeline used by every tweak control: the option's own
    /// risk text, an optional restore point that has to actually exist, a
    /// hidden run, and a verdict based on what the script reported rather
    /// than on its exit code alone.
    /// </summary>
    public static async Task<RunOutcome> ApplyOptionAsync(Tweak tweak, TweakOption option, System.Collections.Generic.IReadOnlyList<string>? inputs = null)
    {
        // The ARM64 body of a no-op explains why there's no equivalent, and
        // a few of them open the right Windows page instead. Running it is
        // useful; prompting about risk, taking a restore point or recording
        // state for it isn't.
        var noop = Runner.IsArm64 && option.Arm64Noop;
        var isAdvanced = tweak.Script.StartsWith("8 Advanced/", StringComparison.Ordinal);
        var riskText = noop ? null : option.RiskText;
        var notes = noop ? null : option.ConfirmationMessage;
        // Risk text is never gated on a setting. The generic Advanced review
        // is the one prompt "Confirm before running Advanced tweaks" controls,
        // and it only appears when the option has nothing specific to say.
        var genericAdvanced = !noop && isAdvanced && option.Kind == "apply" &&
                              string.IsNullOrWhiteSpace(riskText) && Settings.ConfirmAdvanced;

        if (!string.IsNullOrWhiteSpace(riskText) || !string.IsNullOrWhiteSpace(notes) || genericAdvanced)
        {
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = $"Run \"{option.Label}\" for {tweak.Name}?",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (genericAdvanced)
                content.Children.Add(Wrapped(
                    $"\"{tweak.Name}\" is in the Advanced category. These tweaks can disable " +
                    "security features or change low level system behavior. Review the script first if you're unsure."));
            if (!string.IsNullOrWhiteSpace(riskText))
                content.Children.Add(Wrapped(riskText!));
            if (!string.IsNullOrWhiteSpace(notes))
                content.Children.Add(Wrapped(notes!));

            var dialog = new ContentDialog
            {
                Title = option.Risk == "high" ? "This one has real consequences" : "Review before running",
                Content = new ScrollViewer { MaxHeight = 460, Content = content },
                PrimaryButtonText = "Run it",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Window.Content.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return RunOutcome.Cancelled;
        }

        if (_runs.ContainsKey(tweak.Id))
            return RunOutcome.Cancelled;
        using var cancellation = new CancellationTokenSource();
        _runs[tweak.Id] = cancellation;
        tweak.IsBusy = true;
        Window.RefreshCurrentPage();
        try
        {
            // Cancelling during the restore point doesn't kill
            // Checkpoint-Computer mid-flight; the point finishes, and then
            // the tweak itself simply never starts.
            if (!noop && Settings.CreateRestorePointBeforeApply && option.Kind == "apply" &&
                !await Runner.CreateRestorePointAsync() &&
                !cancellation.IsCancellationRequested)
            {
                var proceed = new ContentDialog
                {
                    Title = "The restore point didn't get created",
                    Content = Wrapped(
                        "You asked for a restore point before applying, and Windows didn't make " +
                        "one. System Protection being off for the system drive is the usual " +
                        "reason, and the Logs page has the actual error. Running the tweak now " +
                        "means running it without that safety net."),
                    PrimaryButtonText = "Run without it",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Window.Content.XamlRoot,
                };
                if (await proceed.ShowAsync() != ContentDialogResult.Primary)
                    return RunOutcome.Cancelled;
            }

            var result = await Runner.RunOptionAsync(tweak, option, inputs, cancellation.Token);
            if (result.CancelledBeforeStart)
            {
                Window.ShowInfo($"{tweak.Name}: cancelled before it started",
                    "The script never ran, so it changed nothing. A restore point " +
                    "taken first, if you have that setting on, is still there.",
                    InfoBarSeverity.Informational);
                return RunOutcome.Cancelled;
            }
            if (result.Cancelled)
            {
                // No state is saved for a stopped script, because the app
                // has no evidence about how far it got. Re-detecting lets a
                // complete registry signature speak if it can.
                await Task.Run(() => Detector.Detect(tweak, Store));
                Window.ShowInfo($"{tweak.Name}: cancelled, and it may have partly applied",
                    "The app killed the PowerShell process tree, but everything the " +
                    "script did before that moment is still done, and a restart or " +
                    "Safe Mode step it already scheduled is still scheduled. No " +
                    "state was recorded. The Logs page shows how far the output got.",
                    InfoBarSeverity.Warning);
                return RunOutcome.Interrupted;
            }
            if (result.Launched)
            {
                Window.ShowInfo($"{tweak.Name}: {option.Label}", "Opened. Nothing was changed.",
                    InfoBarSeverity.Informational);
                return RunOutcome.Succeeded;
            }
            if (noop)
            {
                Window.ShowInfo($"{tweak.Name} isn't available on ARM64",
                    "The script explained why in the Logs page and changed nothing, so the app " +
                    "didn't record any state for it.", InfoBarSeverity.Informational);
                return RunOutcome.Succeeded;
            }
            if (option.Kind != "apply")
            {
                var clean = result.Clean;
                Window.ShowInfo($"{tweak.Name}: {option.Label}",
                    clean ? "Finished. The output is in the Logs page."
                          : $"Finished with {ErrorPhrase(result)}. The output is in the Logs page.",
                    clean ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                return clean ? RunOutcome.Succeeded : RunOutcome.Failed;
            }

            var verified = false;
            await Task.Run(() =>
            {
                verified = option.HasSignature && Detector.OptionMatches(option);
                // State is only saved on evidence: the registry now matches
                // what the option writes, or there's no signature to check
                // and the script reported no errors at all. A script that
                // errored its way through half its work used to get recorded
                // as applied because PowerShell still exited 0.
                if (verified || (!option.HasSignature && result.Clean))
                    Store.Set(tweak.Id, option.Label);
                Detector.Detect(tweak, Store);
            });

            if (result.Clean && verified)
                Window.ShowInfo($"{tweak.Name}: {option.Label}",
                    "Done, and the registry matches what this option should have written. " +
                    "Some tweaks only take full effect after a restart.", InfoBarSeverity.Success);
            else if (result.Clean && !option.HasSignature)
                Window.ShowInfo($"{tweak.Name}: {option.Label}",
                    "Done with no errors. This one has no registry signature to check, so the " +
                    "app is taking the script's word for it.", InfoBarSeverity.Success);
            else if (result.Clean)
                Window.ShowInfo($"{tweak.Name} didn't take",
                    "The script reported no errors, but the registry doesn't match what this " +
                    "option should have written. Something else may be overriding it, or the " +
                    "change needs a restart first. The Logs page has the details.",
                    InfoBarSeverity.Warning);
            else if (verified)
                Window.ShowInfo($"{tweak.Name} finished with {ErrorPhrase(result)}",
                    "The registry does match what this option should have written, so the main " +
                    "change landed. Upstream scripts often error on things that don't exist on " +
                    "this PC, but the Logs page is worth a look before you trust the rest.",
                    InfoBarSeverity.Warning);
            else
                Window.ShowInfo($"{tweak.Name} finished with {ErrorPhrase(result)}, state not verified",
                    "The app couldn't confirm the change, so it hasn't recorded it as applied. " +
                    "Open the Logs page to see what the script actually said.",
                    InfoBarSeverity.Warning);
            // A clean script whose registry signature doesn't match didn't
            // take, whatever its exit code said, so the dropdown keeps the
            // choice for a retry instead of clearing it as a success.
            return verified || (result.Clean && !option.HasSignature)
                ? RunOutcome.Succeeded
                : RunOutcome.Failed;
        }
        catch (Exception ex)
        {
            Log.Write($"{tweak.Name} could not run: {ex}");
            Window.ShowInfo($"{tweak.Name} couldn't run", ex.Message, InfoBarSeverity.Error);
            return RunOutcome.Failed;
        }
        finally
        {
            _runs.Remove(tweak.Id);
            tweak.IsBusy = false;
            Window.RefreshCurrentPage();
        }
    }

    private static string ErrorPhrase(RunResult result) => result.ErrorCount switch
    {
        < 0 => "no error report (it may have restarted the PC)",
        1 => "1 error",
        _ => $"{result.ErrorCount} errors",
    };

    private static TextBlock Wrapped(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
    };
}
