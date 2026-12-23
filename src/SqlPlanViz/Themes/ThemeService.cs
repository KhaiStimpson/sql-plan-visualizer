using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace SqlPlanViz.Themes;

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>
/// The user's System / Light / Dark choice, applied to the root element's
/// <see cref="FrameworkElement.RequestedTheme"/> before the window is first shown (so there is
/// no flash of the system theme), and to the caption buttons per Gauge PLATFORMS.md.
/// </summary>
/// <remarks>
/// Persisted as the Theme key of <see cref="SettingsService"/> (settings.json). The theme is
/// changed only in the Settings view (Sagaro app standard §5).
/// </remarks>
public static class ThemeService
{
    private static FrameworkElement? _root;
    private static Window? _window;
    private static bool _loaded;
    private static ThemePreference _preference;

    /// <summary>Raised after the resolved theme changes, whether by the user or the system.</summary>
    public static event EventHandler? ThemeChanged;

    public static ThemePreference Preference
    {
        get
        {
            EnsureLoaded();
            return _preference;
        }
    }

    /// <summary>The theme actually in effect (never Default).</summary>
    public static ElementTheme ActualTheme =>
        _root?.ActualTheme ?? (Application.Current.RequestedTheme == ApplicationTheme.Light
            ? ElementTheme.Light
            : ElementTheme.Dark);

    /// <summary>Applies the stored preference to <paramref name="root"/> and colours the window chrome.</summary>
    public static void Attach(Window window, FrameworkElement root)
    {
        EnsureLoaded();
        _window = window;
        _root = root;
        root.RequestedTheme = ToElementTheme(_preference);
        root.ActualThemeChanged += (_, _) => OnActualThemeChanged();
        window.Activated += (_, _) => ApplyCaptionColors();
        ApplyCaptionColors();
    }

    /// <summary>
    /// Saves the choice, then applies it. Returns why it couldn't be saved, or null; the theme
    /// stays as it was then, so it never changes back by itself at the next launch.
    /// </summary>
    public static string? SetPreference(ThemePreference preference)
    {
        EnsureLoaded();
        if (preference == _preference)
        {
            return null;
        }

        if (SettingsService.Current.SetTheme(preference) is { } problem)
        {
            return problem;
        }

        _preference = preference;

        if (_root is not null)
        {
            _root.RequestedTheme = ToElementTheme(preference);
        }

        return null;
    }

    private static void OnActualThemeChanged()
    {
        ApplyCaptionColors();
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    private static ElementTheme ToElementTheme(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => ElementTheme.Light,
        ThemePreference.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    /// <summary>Caption buttons per PLATFORMS.md: fg-2 glyph (fg-3 inactive), bg-3/bg-4 hover and press.</summary>
    private static void ApplyCaptionColors()
    {
        if (_window is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        GaugeTokenSet t = GaugeTokens.For(ActualTheme);
        AppWindowTitleBar bar = _window.AppWindow.TitleBar;
        bar.BackgroundColor = t.Bg2;
        bar.InactiveBackgroundColor = t.Bg2;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = t.Fg2;
        bar.ButtonInactiveForegroundColor = t.Fg3;
        bar.ButtonHoverBackgroundColor = t.Bg3;
        bar.ButtonHoverForegroundColor = t.Fg0;
        bar.ButtonPressedBackgroundColor = t.Bg4;
        bar.ButtonPressedForegroundColor = t.Fg0;
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _preference = SettingsService.Current.Theme;
    }
}
