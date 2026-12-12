using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace SqlPlanViz.Themes;

/// <summary>The ReducedMotion setting: follow Windows, or force it on or off.</summary>
public enum ReducedMotionPreference
{
    System,
    On,
    Off,
}

/// <summary>
/// The runtime half of <see cref="GaugeMotion"/>: whether motion is reduced right now, and the
/// durations to use. Reduced is the ReducedMotion setting combined with Windows' "Animation
/// effects" (UISettings.AnimationsEnabled). Under reduced motion movement becomes a fast
/// crossfade or nothing (Std §9, COMPONENTS.md "Motion").
/// </summary>
public static partial class GaugeMotion
{
    private static Windows.UI.ViewManagement.UISettings? _uiSettings;
    private static ReducedMotionPreference _preference;

    /// <summary>Raised when <see cref="Reduced"/> may have changed.</summary>
    public static event EventHandler? ReducedChanged;

    public static ReducedMotionPreference Preference
    {
        get => _preference;
        set
        {
            _preference = value;
            Refresh();
        }
    }

    /// <summary>True when the app should not move things.</summary>
    public static bool Reduced { get; private set; }

    /// <summary>
    /// Re-reads Windows' animation setting. Called on window activation: the
    /// AnimationsEnabledChanged event needs Windows 11 SDK contracts the app doesn't target.
    /// </summary>
    public static void Refresh()
    {
        bool systemReduced;
        try
        {
            _uiSettings ??= new Windows.UI.ViewManagement.UISettings();
            systemReduced = !_uiSettings.AnimationsEnabled;
        }
        catch (Exception)
        {
            systemReduced = false;
        }

        var reduced = _preference switch
        {
            ReducedMotionPreference.On => true,
            ReducedMotionPreference.Off => false,
            _ => systemReduced,
        };

        if (reduced != Reduced)
        {
            Reduced = reduced;
            ReducedChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static TimeSpan FastNow => Reduced ? ReducedFast : Fast;

    public static TimeSpan BaseNow => Reduced ? ReducedBase : Base;

    public static TimeSpan SlowNow => Reduced ? ReducedSlow : Slow;

    /// <summary>A XAML KeySpline for one of the generated easings.</summary>
    public static KeySpline Spline((Point P1, Point P2) ease) =>
        new() { ControlPoint1 = ease.P1, ControlPoint2 = ease.P2 };

    /// <summary>A Composition cubic-bezier easing for one of the generated easings.</summary>
    public static Microsoft.UI.Composition.CubicBezierEasingFunction Easing(
        Microsoft.UI.Composition.Compositor compositor, (Point P1, Point P2) ease) =>
        compositor.CreateCubicBezierEasingFunction(
            new System.Numerics.Vector2((float)ease.P1.X, (float)ease.P1.Y),
            new System.Numerics.Vector2((float)ease.P2.X, (float)ease.P2.Y));
}
