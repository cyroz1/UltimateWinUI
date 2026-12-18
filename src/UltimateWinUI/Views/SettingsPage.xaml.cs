using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UltimateWinUI.Services;

namespace UltimateWinUI.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        RestorePointToggle.IsOn = App.Settings.CreateRestorePointBeforeApply;
        ConfirmAdvancedToggle.IsOn = App.Settings.ConfirmAdvanced;
        ThemeCombo.SelectedIndex = App.Settings.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0,
        };
        VersionText.Text = ("UltimateWinUI " + AppVersion()).TrimEnd();
        _loading = false;
    }

    /// <summary>
    /// The version the build was actually stamped with. The About card used
    /// to hardcode "1.0.4", which no release step ever updated, so every
    /// release after that would have lied about itself. The release workflow
    /// already passes the tag through as -p:Version, so reading it back off
    /// the assembly is the whole fix and no workflow change is needed. A
    /// local build shows the csproj default, which is honest enough for a
    /// build nobody released.
    /// </summary>
    private static string AppVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        // Informational version keeps any prerelease suffix the tag carried,
        // where AssemblyVersion is numbers only. The SDK may append
        // "+<commit>", which isn't part of the version anyone needs here.
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }
        return assembly.GetName().Version?.ToString(3) ?? "";
    }

    private void RestorePointToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.CreateRestorePointBeforeApply = RestorePointToggle.IsOn;
        App.Settings.Save();
    }

    private void ConfirmAdvancedToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.ConfirmAdvanced = ConfirmAdvancedToggle.IsOn;
        App.Settings.Save();
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Theme = ThemeCombo.SelectedIndex switch
        {
            1 => "Light",
            2 => "Dark",
            _ => "System",
        };
        App.Settings.Save();
        App.Window.ApplyTheme(App.Settings.Theme);
    }

    private void Redetect_Click(object sender, RoutedEventArgs e)
    {
        App.Log.Write("Re-detecting all tweak states...");
        System.Threading.Tasks.Task.Run(() =>
        {
            Detector.DetectAll(App.Catalog, App.Store);
            DispatcherQueue.TryEnqueue(() =>
                App.Window.ShowInfo("State detection finished", "Cards now show live detected states where available.", InfoBarSeverity.Success));
        });
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo { FileName = CatalogService.DataDir, UseShellExecute = true });

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(App.Log.LogFilePath);
        if (dir != null)
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }
}
