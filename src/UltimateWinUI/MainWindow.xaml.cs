using System;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UltimateWinUI.Views;

namespace UltimateWinUI;

public sealed partial class MainWindow : Window
{
    private bool _suppressSelection;
    // Where the user was before searching, so clearing the search box can
    // put them back instead of dumping them on Home.
    private string _pageBeforeSearch = "home";
    private bool _searching;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _searchTimer;

    public MainWindow()
    {
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        GetAppWindow().SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "UltimateWinUI.ico"));
        SizeWindowForDisplay();
        Title = "UltimateWinUI";

        // Live search, but not on every keystroke: rebuilding the cards is
        // cheap for this catalog, yet doing it mid-word still makes the page
        // flicker under the user's hands. A short pause is enough.
        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = TimeSpan.FromMilliseconds(200);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += (_, _) => RunSearch(SearchBox.Text);

        BuildNavigation();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>
    /// Opens at 1180x780 logical pixels, centred, and never bigger than the
    /// work area.
    ///
    /// AppWindow.Resize takes physical pixels, so the old flat 1180x780
    /// shrank as the display scale went up: at 150% it opened at about
    /// 787x520 logical, at 200% about 590x390, which is where a lot of the
    /// clipping people saw came from. XamlRoot isn't up yet in the
    /// constructor, so the scale comes from GetDpiForWindow instead.
    /// </summary>
    private void SizeWindowForDisplay()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var appWindow = GetAppWindow();
        var dpi = GetDpiForWindow(hwnd);
        var scale = (dpi == 0 ? 96 : dpi) / 96.0;

        var width = (int)Math.Round(1180 * scale);
        var height = (int)Math.Round(780 * scale);

        // A scaled 1180 can be wider than a small or heavily scaled screen.
        // Clamp to the work area and centre in it, rather than opening with
        // an edge off the display.
        var work = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        width = Math.Min(width, work.Width);
        height = Math.Min(height, work.Height);
        appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            work.X + Math.Max(0, (work.Width - width) / 2),
            work.Y + Math.Max(0, (work.Height - height) / 2),
            width,
            height));

        // No minimum size here: OverlappedPresenter.PreferredMinimumWidth
        // isn't in the Windows App SDK version this project references, and
        // the layout now holds up at narrow widths anyway, since the pane
        // collapses and the cards stack their controls.
    }

    private AppWindow GetAppWindow()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var id = Win32Interop.GetWindowIdFromWindow(hwnd);
        return AppWindow.GetFromWindowId(id);
    }

    private static NavigationViewItem NavItem(string content, string glyph, string tag)
    {
        var item = new NavigationViewItem
        {
            Content = content,
            Icon = new FontIcon { Glyph = glyph },
            Tag = tag,
        };
        // Content is a string, which a screen reader usually picks up, but
        // in compact and minimal modes the text isn't shown at all. Name it
        // outright so the rail isn't a row of unnamed icons.
        AutomationProperties.SetName(item, content);
        ToolTipService.SetToolTip(item, content);
        return item;
    }

    private void BuildNavigation()
    {
        var home = NavItem("Home", "\uE80F", "home");
        NavView.MenuItems.Add(home);

        NavView.MenuItems.Add(new NavigationViewItemSeparator());
        foreach (var cat in App.Catalog.Categories)
        {
            var item = NavItem(cat.Name, cat.IconGlyph, "category:" + cat.Name);
            AutomationProperties.SetHelpText(item, cat.Description);
            NavView.MenuItems.Add(item);
        }

        NavView.FooterMenuItems.Add(NavItem("Logs", "\uE8A5", "logs"));
        NavView.FooterMenuItems.Add(NavItem("Settings", "\uE713", "settings"));

        _suppressSelection = true;
        NavView.SelectedItem = home;
        _suppressSelection = false;
    }

    /// <summary>Supports --page home|logs|settings|category:&lt;name&gt; for CI screenshots.</summary>
    public void NavigateStartupPage()
    {
        var target = "home";
        var args = Environment.GetCommandLineArgs();
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == "--page")
                target = args[i + 1];
        NavigateTo(target);
    }

    public void NavigateTo(string tag)
    {
        // Search is a page of its own, so it has to take the highlight off
        // the pane. Leaving the old item selected didn't just look wrong:
        // NavigationView raises no SelectionChanged when the user clicks the
        // item that's already selected, so that one page became unreachable
        // until they visited somewhere else first.
        if (tag.StartsWith("search:", StringComparison.Ordinal))
        {
            ShowSearch(tag["search:".Length..]);
            return;
        }

        // An unknown tag (a bad --page argument, say) shouldn't strand the
        // search box pointing back at a page that doesn't exist.
        if (tag is not ("home" or "logs" or "settings"))
        {
            var known = false;
            if (tag.StartsWith("category:", StringComparison.Ordinal))
                foreach (var cat in App.Catalog.Categories)
                    if (cat.Name == tag["category:".Length..]) known = true;
            if (!known) return;
        }

        _searching = false;
        _pageBeforeSearch = tag;
        switch (tag)
        {
            case "home":
                ContentFrame.Navigate(typeof(HomePage));
                SelectNavigationItem(tag);
                break;
            case "logs":
                ContentFrame.Navigate(typeof(LogsPage));
                SelectNavigationItem(tag);
                break;
            case "settings":
                ContentFrame.Navigate(typeof(SettingsPage));
                SelectNavigationItem(tag);
                break;
            default:
                if (tag.StartsWith("category:", StringComparison.Ordinal))
                {
                    var name = tag["category:".Length..];
                    foreach (var cat in App.Catalog.Categories)
                        if (cat.Name == name)
                        {
                            ContentFrame.Navigate(typeof(CategoryPage), cat);
                            SelectNavigationItem(tag);
                            break;
                        }
                }
                break;
        }
    }

    private void ShowSearch(string query)
    {
        _searching = true;
        ClearNavigationSelection();
        // Update the page in place when it's already showing results.
        // Navigating the frame on every pause in typing would throw away
        // scroll state and risk pulling keyboard focus out of the search box.
        if (ContentFrame.Content is CategoryPage page && page.IsSearch)
            page.SetSearchQuery(query);
        else
            ContentFrame.Navigate(typeof(CategoryPage), "search:" + query);
    }

    private void ClearNavigationSelection()
    {
        if (NavView.SelectedItem == null) return;
        _suppressSelection = true;
        try
        {
            NavView.SelectedItem = null;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void SelectNavigationItem(string tag)
    {
        foreach (var candidate in NavView.MenuItems)
            if (candidate is NavigationViewItem item && item.Tag is string itemTag && itemTag == tag)
            {
                SetSelectedNavigationItem(item);
                return;
            }

        foreach (var candidate in NavView.FooterMenuItems)
            if (candidate is NavigationViewItem footerItem && footerItem.Tag is string footerTag && footerTag == tag)
            {
                SetSelectedNavigationItem(footerItem);
                return;
            }
    }

    private void SetSelectedNavigationItem(NavigationViewItem item)
    {
        // Reference equality on purpose, these are the same item objects the
        // pane holds. Spelled out so the compiler stops warning about it.
        if (ReferenceEquals(NavView.SelectedItem, item)) return;

        _suppressSelection = true;
        try
        {
            NavView.SelectedItem = item;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (e.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            NavigateTo(tag);
    }

    // --------------------------------------------------------------- search

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _searchTimer.Stop();
        RunSearch(args.QueryText);
    }

    private void RunSearch(string? text)
    {
        var query = (text ?? "").Trim();
        if (query.Length == 0)
        {
            // Clearing the box is how you leave search. Only move if search
            // is what's on screen, since the text can also be cleared after
            // the user has already clicked off to a category.
            if (_searching)
                NavigateTo(_pageBeforeSearch);
            return;
        }
        ShowSearch(query);
    }

    public void ShowInfo(string title, string message, InfoBarSeverity severity)
    {
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }

    /// <summary>Re-runs the current page's navigation so cards re-render with fresh state.</summary>
    public void RefreshCurrentPage()
    {
        if (ContentFrame.Content is CategoryPage page)
            page.RefreshCards();
        else if (ContentFrame.Content is HomePage home)
            home.RefreshStats();
    }

    public void ApplyTheme(string theme)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }
    }
}
