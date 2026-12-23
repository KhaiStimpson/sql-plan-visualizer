using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SqlPlanViz.Themes;
using SqlPlanViz.ViewModels;
using Windows.Foundation;

namespace SqlPlanViz;

/// <summary>
/// The window shell (Sagaro app standard §3): the inspector's saved, resizable width, the
/// overlay sheet below 1200px, rail counts, and the empty state's lockup.
/// </summary>
public sealed partial class MainPage
{
    /// <summary>Below this window width the inspector is an overlay sheet, not docked.</summary>
    private const double SheetBreakpoint = 1200;

    private const double InspectorMinimum = 300;

    private bool _narrow;
    private bool _sheetOpen;
    private DependencyObject? _sheetOpener;
    private static readonly TimeSpan SheetSuppression = TimeSpan.FromSeconds(1);
    private long? _planLoadedTimestamp;
    private Storyboard? _sheetStoryboard;
    private readonly TranslateTransform _sheetShift = new();

    private void SetUpShell()
    {
        InspectorSplitter.TargetColumn = InspectorColumn;
        InspectorSplitter.WidthRequested += (_, width) => SetInspectorWidth(width);
        InspectorSplitter.ResizeCompleted += (_, _) => SaveInspectorWidth(InspectorColumn.ActualWidth);
        InspectorSplitter.ResetRequested += (_, _) =>
        {
            SetInspectorWidth(SettingsService.DefaultInspectorWidth);
            SaveInspectorWidth(SettingsService.DefaultInspectorWidth);
        };
        InspectorPane.RenderTransform = _sheetShift;

        AttachRailCount(RailFix, RailFixCount);
        AttachRailCount(RailRanked, RailRankedCount);

        // The sheet opens when the user picks an operator or finding, never as a plan loads.
        ViewModel.PlanLoaded += (_, _) => _planLoadedTimestamp = Stopwatch.GetTimestamp();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.SelectedNode) or nameof(MainViewModel.SelectedFinding)
                && _narrow && !_sheetOpen && !IsSheetSuppressed()
                && ViewModel.SelectedNode is not null)
            {
                OpenSheet();
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape && _sheetOpen && !Palette.IsOpen)
            {
                e.Handled = true;
                CloseSheet();
            }
        };

        ActualThemeChanged += (_, _) => UpdateEmptyLockup();
        Loaded += (_, _) => UpdateEmptyLockup();
    }

    private bool IsSheetSuppressed() =>
        _planLoadedTimestamp is { } loaded && Stopwatch.GetElapsedTime(loaded) <= SheetSuppression;

    /// <summary>Docked at ≥1200px, a sheet below; re-clamps the docked width on every resize.</summary>
    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = ActualWidth > 0 && ActualWidth < SheetBreakpoint;
        if (narrow != _narrow)
        {
            _narrow = narrow;
            _sheetOpen = false;
        }

        if (!_narrow)
        {
            SetInspectorWidth(SettingsService.Current.InspectorWidth);
        }

        ApplyInspectorLayout();
    }

    /// <summary>Clamped to [300, half the window].</summary>
    /// <summary>
    /// Remembers the width for the next run. A failure isn't worth a message here: the inspector
    /// keeps the width it was dragged to until the app closes.
    /// </summary>
    private static void SaveInspectorWidth(double width) => _ = SettingsService.Current.SetInspectorWidth(width);

    private void SetInspectorWidth(double width)
    {
        double maximum = Math.Max(InspectorMinimum, Math.Floor(ActualWidth / 2));
        InspectorColumn.Width = new GridLength(Math.Clamp(Math.Round(width), InspectorMinimum, maximum));
    }

    /// <summary>The single place that decides where the inspector is and whether it shows.</summary>
    private void ApplyInspectorLayout()
    {
        bool full = ViewModel.ViewMode is ViewMode.Settings or ViewMode.About;
        ShowInspectorButton.Visibility = _narrow ? Visibility.Visible : Visibility.Collapsed;
        CloseInspectorButton.Visibility = _narrow ? Visibility.Visible : Visibility.Collapsed;
        InspectorSplitter.Visibility = _narrow || full ? Visibility.Collapsed : Visibility.Visible;

        if (_narrow)
        {
            InspectorColumn.Width = new GridLength(0);
            Grid.SetColumn(InspectorPane, 1);
            InspectorPane.HorizontalAlignment = HorizontalAlignment.Right;
            InspectorPane.Width = SettingsService.DefaultInspectorWidth;
            InspectorPane.BorderThickness = new Thickness(1, 0, 0, 0);
            InspectorPane.Shadow ??= new ThemeShadow();
            InspectorPane.Translation = new System.Numerics.Vector3(0, 0, 32);
            Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(InspectorPane, 3);
            InspectorPane.Visibility = _sheetOpen && !full ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            Grid.SetColumn(InspectorPane, 2);
            InspectorPane.HorizontalAlignment = HorizontalAlignment.Stretch;
            InspectorPane.Width = double.NaN;
            InspectorPane.BorderThickness = new Thickness(0);
            InspectorPane.Shadow = null;
            InspectorPane.Translation = System.Numerics.Vector3.Zero;
            InspectorPane.Opacity = 1;
            _sheetShift.X = 0;
            InspectorPane.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnShowInspector(object sender, RoutedEventArgs e) => OpenSheet();

    private void OnCloseInspector(object sender, RoutedEventArgs e) => CloseSheet();

    /// <summary>Slides the sheet in (Gauge panel motion), remembering what opened it.</summary>
    private void OpenSheet()
    {
        if (!_narrow || _sheetOpen)
        {
            return;
        }

        _sheetOpener = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        _sheetOpen = true;
        ApplyInspectorLayout();
        AnimateSheet(opening: true);
    }

    /// <summary>Esc or the close button: out over motion-fast, then focus goes back to the opener.</summary>
    private void CloseSheet()
    {
        if (!_sheetOpen)
        {
            return;
        }

        _sheetOpen = false;
        AnimateSheet(opening: false, then: () =>
        {
            ApplyInspectorLayout();
            if (_sheetOpener is Control control && control.IsLoaded)
            {
                control.Focus(FocusState.Keyboard);
            }
            else if (_sheetOpener is UIElement element)
            {
                element.Focus(FocusState.Keyboard);
            }
            else
            {
                Canvas.Focus(FocusState.Keyboard);
            }

            _sheetOpener = null;
        });
    }

    /// <summary>
    /// Gauge panel: in over motion-base with ease-enter, fading from 0 and sliding 24px from the
    /// right; out over motion-fast with ease-exit. Under reduced motion, a fast crossfade only.
    /// </summary>
    private void AnimateSheet(bool opening, Action? then = null)
    {
        _sheetStoryboard?.Stop();
        bool reduced = GaugeMotion.Reduced;
        TimeSpan duration = opening && !reduced ? GaugeMotion.Base : GaugeMotion.Fast;
        (Point P1, Point P2) ease = opening ? GaugeMotion.EaseEnter : GaugeMotion.EaseExit;
        Storyboard storyboard = new();

        storyboard.Children.Add(Animate(InspectorPane, "Opacity", opening ? 0 : 1, opening ? 1 : 0, duration, ease));
        if (!reduced)
        {
            storyboard.Children.Add(Animate(_sheetShift, "X", opening ? GaugeMotion.ShiftPx : 0, opening ? 0 : GaugeMotion.ShiftPx, duration, ease));
        }
        else
        {
            _sheetShift.X = 0;
        }

        storyboard.Completed += (_, _) =>
        {
            InspectorPane.Opacity = 1;
            _sheetShift.X = 0;
            then?.Invoke();
        };
        _sheetStoryboard = storyboard;
        storyboard.Begin();
    }

    private static DoubleAnimationUsingKeyFrames Animate(DependencyObject target, string property, double from, double to, TimeSpan duration, (Windows.Foundation.Point, Windows.Foundation.Point) ease)
    {
        DoubleAnimationUsingKeyFrames animation = new();
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(duration),
            Value = to,
            KeySpline = GaugeMotion.Spline(ease),
        });
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    /// <summary>A rail count reads fg-3 at rest and fg-2 on a hovered or current item (COMPONENTS.md).</summary>
    private static void AttachRailCount(RadioButton item, TextBlock count)
    {
        bool hovered = false;
        void Update() => count.Style = (Style)Application.Current.Resources[
            hovered || item.IsChecked == true ? "GaugeCountOnHover" : "GaugeCount"];
        item.PointerEntered += (_, _) => { hovered = true; Update(); };
        item.PointerExited += (_, _) => { hovered = false; Update(); };
        item.Checked += (_, _) => Update();
        item.Unchecked += (_, _) => Update();
        item.Loaded += (_, _) => Update();
    }

    /// <summary>The dark lockup on dark, the light one on light.</summary>
    private void UpdateEmptyLockup() =>
        EmptyLockup.Source = new SvgImageSource(new Uri(ActualTheme == ElementTheme.Light
            ? "ms-appx:///Assets/sagaro-lockup.svg"
            : "ms-appx:///Assets/sagaro-lockup-dark.svg"))
        {
            RasterizePixelWidth = 320,
        };
}
