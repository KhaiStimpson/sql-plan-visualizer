using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SqlPlanViz.Common;
using SqlPlanViz.Themes;

namespace SqlPlanViz.Controls;

/// <summary>
/// Gauge's indeterminate progress (Std §9): a 4px bg-4 track with an accent segment that loops
/// every indeterminate-cycle (1100ms). It always goes with a written label (LabeledBy). It
/// shows after loading-delay and stays for at least loading-min (<see cref="LoadingGate"/>);
/// <see cref="Companion"/> (a label, or a whole busy overlay) shows and hides with it. Under
/// reduced motion the segment holds still. No spinners or progress rings in the app.
/// </summary>
public sealed partial class LoadingBar : UserControl
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(LoadingBar), new PropertyMetadata(false, (d, e) => ((LoadingBar)d)._gate.SetActive((bool)e.NewValue)));

    public static readonly DependencyProperty CompanionProperty = DependencyProperty.Register(
        nameof(Companion), typeof(UIElement), typeof(LoadingBar), new PropertyMetadata(null));

    private const double SegmentFraction = 0.3;

    private readonly LoadingGate _gate;
    private Storyboard? _loop;

    public LoadingBar()
    {
        InitializeComponent();

        DispatcherQueue queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
#pragma warning disable SR5000 // This is where LoadingGate gets its real clock; tests pass their own.
        _gate = new LoadingGate(SetShown, (delay, action) => Schedule(queue, delay, action), () => DateTime.UtcNow);
#pragma warning restore SR5000
        SizeChanged += (_, _) => Restart();
        GaugeMotion.ReducedChanged += (_, _) => DispatcherQueue?.TryEnqueue(Restart);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>An element that shows and hides with the bar: its label, or a busy overlay.</summary>
    public UIElement? Companion
    {
        get => (UIElement?)GetValue(CompanionProperty);
        set => SetValue(CompanionProperty, value);
    }

    private void SetShown(bool shown)
    {
        Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (Companion is { } companion)
        {
            companion.Visibility = Visibility;
        }

        Restart();
    }

    private void Restart()
    {
        _loop?.Stop();
        _loop = null;
        double width = ActualWidth;
        Segment.Width = Math.Max(8, width * SegmentFraction);
        Track.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, width), Math.Max(0, ActualHeight)) };
        if (Visibility != Visibility.Visible || width <= 0 || GaugeMotion.Reduced)
        {
            Shift.X = 0;
            return;
        }

        DoubleAnimationUsingKeyFrames animation = new() { RepeatBehavior = RepeatBehavior.Forever };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = -Segment.Width });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(GaugeMotion.IndeterminateCycle),
            Value = width,
            KeySpline = GaugeMotion.Spline(GaugeMotion.EaseStandard),
        });
        Storyboard.SetTarget(animation, Shift);
        Storyboard.SetTargetProperty(animation, "X");
        _loop = new Storyboard();
        _loop.Children.Add(animation);
        _loop.Begin();
    }

    private static IDisposable Schedule(Microsoft.UI.Dispatching.DispatcherQueue queue, TimeSpan delay, Action action)
    {
        DispatcherQueueTimer timer = queue.CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
        return new Stopper(timer);
    }

    private sealed class Stopper(Microsoft.UI.Dispatching.DispatcherQueueTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }
}
