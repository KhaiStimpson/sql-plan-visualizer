using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SqlPlanViz.Capture;
using SqlPlanViz.Common;
using SqlPlanViz.Themes;

namespace SqlPlanViz.Views;

/// <summary>The Settings view (Sagaro app standard §5). The host wires its requests up.</summary>
public sealed partial class SettingsView : UserControl
{
    private bool _syncing;

    public SettingsView()
    {
        InitializeComponent();
        DataFolderText.Text = AppPaths.DataFolder;
        Sync();
    }

    /// <summary>"Connect" on a profile row.</summary>
    public event EventHandler<ConnectionProfile>? ConnectRequested;

    /// <summary>"Remove" on a profile row; the host confirms it.</summary>
    public event EventHandler<ConnectionProfile>? RemoveRequested;

    /// <summary>"About Sagaro PlanLens".</summary>
    public event EventHandler? AboutRequested;

    /// <summary>
    /// Re-reads the settings and shows <paramref name="profiles"/>, with
    /// <paramref name="problem"/> when they couldn't be read or changed.
    /// </summary>
    public void Refresh(IReadOnlyList<ConnectionProfile> profiles, string? problem)
    {
        Sync();
        ShowSaveResult(null);
        ProfilesList.ItemsSource = profiles;
        bool any = profiles.Count > 0;
        ProfilesTable.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        NoProfilesText.Visibility = any || problem is not null ? Visibility.Collapsed : Visibility.Visible;
        ProfilesProblemText.Text = problem ?? string.Empty;
        ProfilesProblemText.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        if (problem is not null)
        {
            LiveRegion.Announce(ProfilesProblemText);
        }
    }

    /// <summary>Puts keyboard focus on the selected theme segment.</summary>
    public void FocusFirst()
    {
        RadioButton selected = new[] { ThemeSystem, ThemeLight, ThemeDark }.FirstOrDefault(r => r.IsChecked == true) ?? ThemeSystem;
        selected.Focus(FocusState.Programmatic);
    }

    private void Sync()
    {
        _syncing = true;
        try
        {
            SettingsService settings = SettingsService.Current;
            ThemeSystem.IsChecked = settings.Theme == ThemePreference.System;
            ThemeLight.IsChecked = settings.Theme == ThemePreference.Light;
            ThemeDark.IsChecked = settings.Theme == ThemePreference.Dark;
            MotionSystem.IsChecked = settings.ReducedMotion == ReducedMotionPreference.System;
            MotionOn.IsChecked = settings.ReducedMotion == ReducedMotionPreference.On;
            MotionOff.IsChecked = settings.ReducedMotion == ReducedMotionPreference.Off;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnThemeChecked(object sender, RoutedEventArgs e)
    {
        if (!_syncing && sender is RadioButton { Tag: string tag } && Enum.TryParse<ThemePreference>(tag, out ThemePreference theme))
        {
            // Applied straight away; ThemeService writes the Theme key.
            ShowSaveResult(ThemeService.SetPreference(theme));
        }
    }

    private void OnMotionChecked(object sender, RoutedEventArgs e)
    {
        if (!_syncing && sender is RadioButton { Tag: string tag } && Enum.TryParse<ReducedMotionPreference>(tag, out ReducedMotionPreference motion))
        {
            string? problem = SettingsService.Current.SetReducedMotion(motion);
            if (problem is null)
            {
                GaugeMotion.Preference = motion;
            }

            ShowSaveResult(problem);
        }
    }

    /// <summary>After a failed save, goes back to the saved choices and says why. Clears the message after a good one.</summary>
    private void ShowSaveResult(string? problem)
    {
        SaveProblem.Text = problem ?? string.Empty;
        SaveProblem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        if (problem is not null)
        {
            Sync();
            LiveRegion.Announce(SaveProblem);
        }
    }

    private void OnConnectProfile(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionProfile profile })
        {
            ConnectRequested?.Invoke(this, profile);
        }
    }

    private void OnRemoveProfile(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConnectionProfile profile })
        {
            RemoveRequested?.Invoke(this, profile);
        }
    }

    private async void OnOpenDataFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DataFolder);
        await Windows.System.Launcher.LaunchFolderPathAsync(AppPaths.DataFolder);
    }

    private void OnAbout(object sender, RoutedEventArgs e) => AboutRequested?.Invoke(this, EventArgs.Empty);
}
