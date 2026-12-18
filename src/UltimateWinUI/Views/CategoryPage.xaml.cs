using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    public void RefreshCards()
    {
        if (_building) return;
        _building = true;
        try
        {
            RootPanel.Children.Clear();

            var title = _searchQuery != null ? $"Results for \"{_searchQuery}\"" : _category?.Name ?? "";
            RootPanel.Children.Add(new TextBlock
            {
                Text = title,
                Style = (Style)Application.Current.Resources["PageTitleStyle"],
            });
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
            if (tweaks.Count == 0)
            {
                RootPanel.Children.Add(new TextBlock
                {
                    Text = "No tweaks match.",
                    Style = (Style)Application.Current.Resources["CaptionStyle"],
                    Margin = new Thickness(0, 12, 0, 0),
                });
                return;
            }
            foreach (var tweak in tweaks)
                RootPanel.Children.Add(BuildCard(tweak));
        }
        finally
        {
            _building = false;
        }
    }

    private List<Tweak> GetTweaks()
    {
        var list = new List<Tweak>();
        if (_searchQuery == null)
        {
            if (_category != null) list.AddRange(_category.Tweaks);
            return list;
        }
        var q = _searchQuery.ToLowerInvariant();
        foreach (var cat in App.Catalog.Categories)
            foreach (var tweak in cat.Tweaks)
                if (tweak.Name.ToLowerInvariant().Contains(q) ||
                    tweak.Script.ToLowerInvariant().Contains(q))
                    list.Add(tweak);
        return list;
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
            AddControl(controlHost, new ProgressRing { IsActive = true, Width = 22, Height = 22 });
        Grid.SetColumn(controlHost, 2);
        grid.Children.Add(controlHost);

        var card = new Border
        {
            Style = (Style)Application.Current.Resources["TweakCardStyle"],
            Child = grid,
            Opacity = tweak.IsBusy ? 0.6 : 1.0,
        };

        // Below the breakpoint the controls drop under the text, the way the
        // Windows Settings app reflows its own cards. Dropdown rows need
        // more room than a lone Run button, so they stack sooner, and a
        // Check button next to the dropdown pushes it sooner still.
        var breakpoint = tweak.Control != "dropdown" ? 420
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

    private void BuildControls(Tweak tweak, Grid host)
    {
        var enabled = !tweak.IsBusy;
        switch (tweak.Control)
        {
            case "dropdown" when tweak.ChoiceOptions.Count > 0:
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
                foreach (var label in OptionLabels(tweak, options)) combo.Items.Add(label);
                combo.SelectedIndex = options.FindIndex(o => o.Label == tweak.CurrentOptionLabel);
                // A few labels stay long even shortened, and the closed
                // ComboBox clips them. The tooltip carries the full text.
                void UpdateToolTip() => ToolTipService.SetToolTip(combo,
                    combo.SelectedIndex >= 0 ? options[combo.SelectedIndex].Label : null);
                combo.SelectionChanged += (_, _) => UpdateToolTip();
                UpdateToolTip();
                var apply = new Button { Content = "Apply", IsEnabled = enabled };
                apply.Click += async (_, _) =>
                {
                    if (combo.SelectedIndex >= 0 && combo.SelectedIndex < options.Count)
                        await RunWithInputsAsync(tweak, options[combo.SelectedIndex]);
                };
                AddControl(host, combo, flexible: true);
                AddControl(host, apply);
                break;
            }
            case "button" when tweak.ChoiceOptions.Count > 0:
            {
                var option = tweak.ChoiceOptions[0];
                var btn = new Button { Content = ShortLabel(tweak, option), IsEnabled = enabled };
                btn.Click += async (_, _) => await RunWithInputsAsync(tweak, option);
                AddControl(host, btn);
                break;
            }
            default: // actions: one button per option
            {
                foreach (var option in tweak.Options)
                {
                    var btn = new Button { Content = ShortLabel(tweak, option), IsEnabled = enabled };
                    var captured = option;
                    btn.Click += async (_, _) => await RunWithInputsAsync(tweak, captured);
                    AddControl(host, btn);
                }
                break;
            }
        }

        // Scripts with a separate Check option get a Check button next to any control type.
        if (tweak.Control != "actions" && tweak.CheckOption is { } check)
        {
            var btn = new Button { Content = "Check", IsEnabled = enabled };
            btn.Click += async (_, _) =>
            {
                await RunWithInputsAsync(tweak, check);
                App.Window.NavigateTo("logs");
            };
            AddControl(host, btn);
        }
    }

    /// <summary>
    /// Some scripts ask for values (account name, USB drive letter, a game exe
    /// id). Collect them in a dialog and feed them to the script over stdin.
    /// </summary>
    private async Task RunWithInputsAsync(Tweak tweak, TweakOption option)
    {
        if (option.Inputs is not { Count: > 0 } prompts)
        {
            if (!await App.ApplyOptionAsync(tweak, option))
                RefreshCards();
            return;
        }

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        var boxes = new List<TextBox>();
        foreach (var prompt in prompts)
        {
            panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
            var box = new TextBox();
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            RefreshCards();
            return;
        }

        var answers = new List<string>();
        foreach (var box in boxes) answers.Add(box.Text.Trim());
        if (!await App.ApplyOptionAsync(tweak, option, answers))
            RefreshCards();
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
