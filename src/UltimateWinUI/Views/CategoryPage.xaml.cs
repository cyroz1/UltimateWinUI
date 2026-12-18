using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using UltimateWinUI.Models;

namespace UltimateWinUI.Views;

/// <summary>
/// Renders a whole category (or search results) from the catalog. Every card
/// is built in code from the tweak's control type:
///
///   dropdown -> ComboBox of options + Apply button
///   button   -> a single Run button
///   actions  -> one button per option (open / run / check style scripts)
///
/// A Check button is added whenever the upstream script ships a check option.
/// </summary>
public sealed partial class CategoryPage : Page
{
    private Category? _category;
    private string? _searchQuery;
    private bool _building;

    /// <summary>
    /// Dropdown choices the user has picked but not applied, by tweak id.
    /// Cards are rebuilt from scratch whenever anything runs or detection
    /// finishes, and a rebuilt dropdown used to go straight back to the
    /// detected state, so starting one script quietly threw away every
    /// other choice the user had lined up on the page. Static because the
    /// page itself is recreated on navigation, and a choice shouldn't
    /// evaporate for visiting Logs either.
    /// </summary>
    private static readonly Dictionary<string, string> Pending = new();

    /// <summary>Controls on the current page by automation id, for focus restore.</summary>
    private readonly Dictionary<string, Control> _controls = new();

    // Focus to put back after a rebuild. Kept across a refresh where the
    // control is disabled because its own script is running, so focus lands
    // back on it when the script finishes instead of being lost for good.
    private string? _focusId;
    private FocusState _focusState = FocusState.Programmatic;

    public bool IsSearch => _searchQuery != null;

    /// <summary>Live search updates the page that's already on screen.</summary>
    public void SetSearchQuery(string query)
    {
        _category = null;
        _searchQuery = query;
        // A new result set starts at the top. Keeping the old offset would
        // drop the user into the middle of results they've never seen.
        RefreshCards(preserveScroll: false);
    }

    public CategoryPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        switch (e.Parameter)
        {
            case Category cat:
                _category = cat;
                _searchQuery = null;
                break;
            case string s when s.StartsWith("search:", StringComparison.Ordinal):
                _category = null;
                _searchQuery = s["search:".Length..];
                break;
        }
        RefreshCards();
    }

    public void RefreshCards(bool preserveScroll = true)
    {
        if (_building) return;
        _building = true;
        try
        {
            CaptureFocus();
            var offset = preserveScroll ? Scroller.VerticalOffset : 0;
            _controls.Clear();
            RootPanel.Children.Clear();

            var title = _searchQuery != null ? $"Results for \"{_searchQuery}\"" : _category?.Name ?? "";
            var titleBlock = new TextBlock
            {
                Text = title,
                Style = (Style)Application.Current.Resources["PageTitleStyle"],
            };
            AutomationProperties.SetHeadingLevel(titleBlock, AutomationHeadingLevel.Level1);
            RootPanel.Children.Add(titleBlock);
            if (_category != null)
            {
                RootPanel.Children.Add(new TextBlock
                {
                    Text = _category.Description,
                    Style = (Style)Application.Current.Resources["CaptionStyle"],
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 0, 12),
                });
            }

            var tweaks = GetTweaks();
            if (_searchQuery != null)
            {
                RootPanel.Children.Add(new TextBlock
                {
                    Text = tweaks.Count == 1 ? "1 tweak" : $"{tweaks.Count} tweaks",
                    Style = (Style)Application.Current.Resources["CaptionStyle"],
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 0, 12),
                });
            }
            if (tweaks.Count == 0)
            {
                RootPanel.Children.Add(new TextBlock
                {
                    Text = _searchQuery != null
                        ? "No tweaks match. Try fewer words, or a word from the description."
                        : "No tweaks here.",
                    Style = (Style)Application.Current.Resources["CaptionStyle"],
                    Margin = new Thickness(0, 12, 0, 0),
                });
            }
            else
            {
                foreach (var tweak in tweaks)
                    RootPanel.Children.Add(BuildCard(tweak));
            }

            // Clearing the panel can clamp the scroll offset to the height
            // of a page that briefly had nothing in it. Put it back once the
            // new cards have been measured.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                Scroller.ChangeView(null, offset, null, disableAnimation: true);
                RestoreFocus();
            });
        }
        finally
        {
            _building = false;
        }
    }

    /// <summary>
    /// Remembers which card control had keyboard focus. Focus outside the
    /// cards, the search box above all, clears the memory rather than
    /// storing it: the user moved deliberately, and a refresh must never
    /// pull focus out of the box they're typing in.
    /// </summary>
    private void CaptureFocus()
    {
        if (XamlRoot == null) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused == null) return; // keep a control we're waiting to re-enable
        if (focused is FrameworkElement element &&
            AutomationProperties.GetAutomationId(element) is { Length: > 0 } id &&
            _controls.ContainsKey(id))
        {
            _focusId = id;
            _focusState = element is Control { FocusState: not FocusState.Unfocused } control
                ? control.FocusState
                : FocusState.Programmatic;
        }
        else
        {
            _focusId = null;
        }
    }

    private void RestoreFocus()
    {
        if (_focusId == null) return;
        if (!_controls.TryGetValue(_focusId, out var control))
        {
            _focusId = null; // filtered out of the results, nothing to return to
            return;
        }
        if (!control.IsEnabled) return; // its script is running; retry next refresh
        _focusId = null;
        if (control.IsLoaded)
            control.Focus(_focusState);
        else
            control.Loaded += FocusOnLoaded;

        void FocusOnLoaded(object sender, RoutedEventArgs e)
        {
            control.Loaded -= FocusOnLoaded;
            control.Focus(_focusState);
        }
    }

    private void Register(Control control, string id, string name, string? helpText = null)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
        if (!string.IsNullOrWhiteSpace(helpText))
            AutomationProperties.SetHelpText(control, helpText);
        _controls[id] = control;
    }

    private List<Tweak> GetTweaks()
    {
        if (_searchQuery == null)
            return _category != null ? new List<Tweak>(_category.Tweaks) : new List<Tweak>();

        // Every word has to match something, but not the same field, so
        // "advanced defender" and "power plan windows" both work. The old
        // search took the whole query as one substring of the name or the
        // script path, which meant word order alone could return nothing
        // and the descriptions the catalog carries weren't searchable at all.
        var terms = _searchQuery.ToLowerInvariant()
            .Split(new[] { ' ', '\t', '-', '_', '/', '\\', '&', ':', ',', '.' },
                   StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return new List<Tweak>();

        var scored = new List<(Tweak Tweak, int Score)>();
        foreach (var cat in App.Catalog.Categories)
            foreach (var tweak in cat.Tweaks)
            {
                var name = tweak.Name.ToLowerInvariant();
                var category = cat.Name.ToLowerInvariant();
                var description = tweak.Description.ToLowerInvariant();
                // Script path and option labels are worth matching, just not
                // worth outranking a tweak that's actually called that.
                var rest = (tweak.Script + " " +
                            string.Join(" ", tweak.Options.Select(o => o.Label))).ToLowerInvariant();

                var score = 0;
                var matched = true;
                foreach (var term in terms)
                {
                    if (name.Contains(term)) score += 4;
                    else if (category.Contains(term)) score += 2;
                    else if (description.Contains(term)) score += 1;
                    else if (!rest.Contains(term)) { matched = false; break; }
                }
                if (matched) scored.Add((tweak, score));
            }
        // OrderByDescending is stable, so equal scores keep catalog order.
        return scored.OrderByDescending(x => x.Score).Select(x => x.Tweak).ToList();
    }

    // ------------------------------------------------------------ card layout

    private Border BuildCard(Tweak tweak)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Row 1 stays empty until the card gets narrow, when the controls
        // move down here instead of squeezing the text column to nothing.
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var icon = new FontIcon
        {
            Glyph = tweak.Parent?.IconGlyph ?? "\uE8A5",
            FontSize = 20,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw); // decorative
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        textStack.Children.Add(new TextBlock
        {
            Text = tweak.Name,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrWhiteSpace(tweak.Description))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = tweak.Description,
                Style = (Style)Application.Current.Resources["CaptionStyle"],
                FontSize = 12.5,
            });
        }
        // The status line repeats the full option label, tweak name and all.
        // Show the same short form the dropdown uses.
        var status = tweak.StatusText;
        if (tweak.CurrentOptionLabel is { Length: > 0 } current)
        {
            var options = tweak.ChoiceOptions;
            var index = options.FindIndex(o => o.Label == current);
            if (index >= 0)
                status = status.Replace(current, OptionLabels(tweak, options)[index]);
        }
        if (Pending.TryGetValue(tweak.Id, out var pending) && pending != tweak.CurrentOptionLabel)
            status += " · choice not applied yet";
        if (_searchQuery != null && tweak.Parent != null)
            status = tweak.Parent.Name + " · " + status;
        status += "  ·  " + tweak.Script;
        var statusBlock = new TextBlock
        {
            Text = status,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
        };
        textStack.Children.Add(statusBlock);
        if (tweak.Risk == "high")
        {
            var warn = new TextBlock
            {
                Text = "High risk: can disable security features or change low level system behavior.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            };
            if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var brush) && brush is Brush b)
                warn.Foreground = b;
            textStack.Children.Add(warn);
        }
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // A Grid rather than a horizontal StackPanel: a StackPanel measures
        // its children with unlimited width, so a ComboBox in one can never
        // shrink below its longest item. In a Grid the dropdown sits in a
        // star column and gives width back when the card runs out of it.
        var controlHost = new Grid
        {
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
        };
        BuildControls(tweak, controlHost);
        if (tweak.IsBusy)
        {
            var ring = new ProgressRing { IsActive = true, Width = 22, Height = 22 };
            AutomationProperties.SetName(ring, $"{tweak.Name} is running");
            AddControl(controlHost, ring);
            // The card's other controls are disabled while it runs, but
            // stopping it has to stay possible. Cancelling a queued script
            // means it never runs; cancelling a running one kills the
            // PowerShell process tree, and the result dialog is honest
            // about the part that may already have applied.
            var cancel = new Button { Content = "Cancel" };
            AutomationProperties.SetName(cancel, $"Cancel the running script for {tweak.Name}");
            cancel.Click += (_, _) =>
            {
                cancel.IsEnabled = false;
                cancel.Content = "Stopping...";
                App.CancelRun(tweak.Id);
            };
            AddControl(controlHost, cancel);
        }
        Grid.SetColumn(controlHost, 2);
        grid.Children.Add(controlHost);

        var card = new Border
        {
            Style = (Style)Application.Current.Resources["TweakCardStyle"],
            Child = grid,
            Opacity = tweak.IsBusy ? 0.6 : 1.0,
        };
        AutomationProperties.SetName(card, tweak.Name);
        AutomationProperties.SetHelpText(card, status);

        // Below the breakpoint the controls drop under the text, the way the
        // Windows Settings app reflows its own cards. Dropdown rows need
        // more room than a lone Run button, so they stack sooner, and a
        // Check button next to the dropdown pushes it sooner still.
        var breakpoint = tweak.Control != "dropdown"
            ? tweak.Options.Count > 1 ? 680 : 420
            : tweak.CheckOption != null ? 680 : 600;
        var stacked = false;
        card.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0) return;
            var narrow = e.NewSize.Width < breakpoint;
            if (narrow == stacked) return;
            stacked = narrow;
            if (narrow)
            {
                Grid.SetRow(controlHost, 1);
                Grid.SetColumn(controlHost, 1);
                Grid.SetColumnSpan(controlHost, 2);
                controlHost.Margin = new Thickness(0, 10, 0, 0);
                controlHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                Grid.SetRow(controlHost, 0);
                Grid.SetColumn(controlHost, 2);
                Grid.SetColumnSpan(controlHost, 1);
                controlHost.Margin = new Thickness(16, 0, 0, 0);
                controlHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
        };
        return card;
    }

    /// <summary>
    /// Appends a control to the card's control grid. The flexible control
    /// (the dropdown) gets a bounded star column; everything else sizes to
    /// its content.
    /// </summary>
    private static void AddControl(Grid host, FrameworkElement control, bool flexible = false)
    {
        host.ColumnDefinitions.Add(flexible
            ? new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140, MaxWidth = 240 }
            : new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(control, host.ColumnDefinitions.Count - 1);
        host.Children.Add(control);
    }

    // ------------------------------------------------------------ controls

    /// <summary>
    /// Renders every option the catalog carries, exactly once.
    ///
    /// The old switch could drop options the current catalog happens not to
    /// have: a "button" tweak rendered only ChoiceOptions[0], CheckOption
    /// returns only the first check, an unrecognised kind fell out of
    /// ChoiceOptions altogether, and a dropdown or button with no choice
    /// options fell through to the actions branch and then got a second,
    /// duplicate Check button on top. Checked against the integrated
    /// tweaks.json, none of that bites today (104 tweaks: 60
    /// dropdowns, 28 buttons, 16 actions, 2 checks, both on
    /// dropdowns), so this keeps today's cards identical and stops a
    /// catalog regeneration from silently losing a control.
    /// </summary>
    private void BuildControls(Tweak tweak, Grid host)
    {
        var enabled = !tweak.IsBusy;
        var rendered = new HashSet<TweakOption>();

        if (tweak.Control == "dropdown" && tweak.ChoiceOptions.Count > 0)
        {
            // Short labels, matched back to options by index. Feeding the
            // ComboBox full labels like "Device Manager Power Savings &
            // Wake: Off (Recommended)" is what blew up these rows: the
            // control sized itself to the longest one and left the text
            // column with nothing. The card already shows the tweak name,
            // so the dropdown only needs the value.
            var options = tweak.ChoiceOptions;
            var combo = new ComboBox
            {
                IsEnabled = enabled,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            Register(combo, tweak.Id + "|combo", $"{tweak.Name} option", tweak.Description);
            foreach (var label in OptionLabels(tweak, options)) combo.Items.Add(label);
            foreach (var option in options) rendered.Add(option);

            // A choice the user lined up wins over the detected state.
            // Detection finishing in the background shouldn't decide for them.
            var wanted = Pending.TryGetValue(tweak.Id, out var pending)
                ? pending
                : tweak.CurrentOptionLabel;
            combo.SelectedIndex = options.FindIndex(o => o.Label == wanted);

            var apply = new Button { Content = "Apply" };
            Register(apply, tweak.Id + "|apply", $"Apply selected option for {tweak.Name}");
            // With nothing detected and nothing picked there's nothing to
            // apply, and an enabled button that does nothing on click reads
            // as a broken app.
            void Sync()
            {
                apply.IsEnabled = enabled && combo.SelectedIndex >= 0;
                // A few labels stay long even shortened, and the closed
                // ComboBox clips them. The tooltip carries the full text.
                ToolTipService.SetToolTip(combo,
                    combo.SelectedIndex >= 0 ? options[combo.SelectedIndex].Label : null);
            }
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex >= 0 && combo.SelectedIndex < options.Count)
                    Pending[tweak.Id] = options[combo.SelectedIndex].Label;
                Sync();
            };
            Sync();
            apply.Click += async (_, _) =>
            {
                // The combo items and this list were built together, in the
                // same order, and the runner takes the option object itself.
                // There's no id or label lookup in between to get wrong.
                if (combo.SelectedIndex >= 0 && combo.SelectedIndex < options.Count)
                    await RunWithInputsAsync(tweak, options[combo.SelectedIndex]);
            };
            AddControl(host, combo, flexible: true);
            AddControl(host, apply);
        }
        else
        {
            // button, actions, and anything unrecognised: a button per
            // option. Today's catalog gives each of these exactly one.
            foreach (var option in tweak.Options)
            {
                AddOptionButton(tweak, host, option, enabled);
                rendered.Add(option);
            }
            return;
        }

        // Whatever the dropdown didn't cover, checks included.
        foreach (var option in tweak.Options)
            if (!rendered.Contains(option))
                AddOptionButton(tweak, host, option, enabled);
    }

    private void AddOptionButton(Tweak tweak, Grid host, TweakOption option, bool enabled)
    {
        var label = option.Kind == "check" ? "Check" : ShortLabel(tweak, option);
        var btn = new Button { Content = label, IsEnabled = enabled };
        // "Check" and "Run" on their own tell a screen reader user nothing
        // about which of the cards on the page they're about to run.
        Register(btn, $"{tweak.Id}|option:{tweak.Options.IndexOf(option)}",
                 $"{label} for {tweak.Name}", tweak.Description);
        ToolTipService.SetToolTip(btn, option.Label);
        btn.Click += async (_, _) =>
        {
            var outcome = await RunWithInputsAsync(tweak, option);
            // A check's output is the whole point of running it, so a check
            // that ran goes to Logs whether it came back clean or not. One
            // the user cancelled didn't produce any output, and it shouldn't
            // move them anywhere.
            if (option.Kind == "check" && outcome != RunOutcome.Cancelled)
                App.Window.NavigateTo("logs");
        };
        AddControl(host, btn);
    }

    /// <summary>
    /// Some scripts ask for values (account name, USB drive letter, a game exe
    /// id). Collect them in a dialog and feed them to the script over stdin.
    /// </summary>
    private async Task<RunOutcome> RunWithInputsAsync(Tweak tweak, TweakOption option)
    {
        if (option.Inputs is not { Count: > 0 } prompts)
            return await FinishRunAsync(tweak, option, null);

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        var boxes = new List<TextBox>();
        foreach (var prompt in prompts)
        {
            panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
            var box = new TextBox();
            AutomationProperties.SetName(box, prompt);
            boxes.Add(box);
            panel.Children.Add(box);
        }
        var dialog = new ContentDialog
        {
            Title = tweak.Name,
            Content = panel,
            PrimaryButtonText = "Run",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        // Cancelling changes nothing, so the page isn't rebuilt either. It
        // used to be, which is one of the ways a lined-up dropdown choice
        // and the user's place in the tab order went missing.
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return RunOutcome.Cancelled;

        // Answers stay in prompt order; the script reads them off stdin in
        // the order it asked for them.
        var answers = new List<string>();
        foreach (var box in boxes) answers.Add(box.Text.Trim());
        return await FinishRunAsync(tweak, option, answers);
    }

    private static async Task<RunOutcome> FinishRunAsync(
        Tweak tweak, TweakOption option, List<string>? answers)
    {
        var outcome = await App.ApplyOptionAsync(tweak, option, answers);
        // Applied cleanly, so the card can go back to showing the real
        // detected or applied state. A failure keeps the choice for a retry,
        // and a check never clears a dropdown choice it didn't touch.
        if (outcome == RunOutcome.Succeeded && option.Kind != "check" &&
            Pending.TryGetValue(tweak.Id, out var pending) && pending == option.Label)
            Pending.Remove(tweak.Id);
        return outcome;
    }

    /// <summary>"Power Plan: On (Recommended)" -> "On (Recommended)" when it just repeats the tweak name.</summary>
    private static string ShortLabel(Tweak tweak, TweakOption option)
    {
        var label = option.Label;
        var prefix = tweak.Name + ":";
        if (label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            label = label[prefix.Length..].Trim();
        if (option.Kind == "check" && !label.Contains("Check", StringComparison.OrdinalIgnoreCase))
            label = "Check";
        return label.Length == 0 ? option.Kind : label;
    }

    /// <summary>
    /// Short labels for a whole set of options. ShortLabel handles the ones
    /// that repeat the tweak name exactly, but upstream isn't consistent:
    /// "Ulps" offers "Amd Ultra Low Power Saving: On (Default)", and
    /// "Signout Lockscreen Wallpaper Black" offers "Signout Lockscreen
    /// Wallpaper: Black (Recommended)". When every option shares the same
    /// prefix before a colon, that prefix can't be telling them apart, so it
    /// goes too. Sets where the prefix does carry meaning, like
    /// "Driver Updates: Block" beside "Updates: Block", don't share one and
    /// stay untouched.
    /// </summary>
    private static List<string> OptionLabels(Tweak tweak, List<TweakOption> options)
    {
        var labels = new List<string>();
        foreach (var option in options) labels.Add(ShortLabel(tweak, option));
        if (labels.Count < 2) return labels;

        string? common = null;
        foreach (var label in labels)
        {
            var colon = label.IndexOf(':');
            if (colon <= 0) return labels;
            var prefix = label[..colon].Trim();
            if (common == null) common = prefix;
            else if (!string.Equals(common, prefix, StringComparison.OrdinalIgnoreCase)) return labels;
        }

        var shortened = new List<string>();
        foreach (var label in labels)
        {
            var rest = label[(label.IndexOf(':') + 1)..].Trim();
            if (rest.Length == 0 || shortened.Contains(rest)) return labels;
            shortened.Add(rest);
        }
        return shortened;
    }
}
