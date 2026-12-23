namespace SqlPlanViz.Common;

/// <summary>
/// When a loading indicator shows (Std §9, COMPONENTS.md "progress"): only once the work has
/// taken loading-delay (300ms), and then for at least loading-min (400ms), so a quick operation
/// shows nothing and a slow one never flickers. The timing is the GaugeMotion tokens.
/// </summary>
/// <remarks>
/// Pure logic: the clock and the timer are injected, so the rules are unit-tested without a UI.
/// </remarks>
public sealed class LoadingGate
{
    private readonly Action<bool> _setShown;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Func<DateTime> _now;
    private readonly TimeSpan _delay;
    private readonly TimeSpan _minimum;

    private IDisposable? _pending;
    private DateTime _shownAt;
    private bool _active;

    public LoadingGate(
        Action<bool> setShown,
        Func<TimeSpan, Action, IDisposable> schedule,
        Func<DateTime> now,
        TimeSpan? delay = null,
        TimeSpan? minimum = null)
    {
        _setShown = setShown;
        _schedule = schedule;
        _now = now;
        _delay = delay ?? Themes.GaugeMotion.LoadingDelay;
        _minimum = minimum ?? Themes.GaugeMotion.LoadingMin;
    }

    /// <summary>True while the indicator is on screen.</summary>
    public bool IsShown { get; private set; }

    /// <summary>The work started (true) or finished (false).</summary>
    public void SetActive(bool active)
    {
        if (active == _active)
        {
            return;
        }

        _active = active;
        _pending?.Dispose();
        _pending = null;

        if (active)
        {
            if (!IsShown)
            {
                _pending = _schedule(_delay, Show);
            }

            return;
        }

        if (!IsShown)
        {
            return;
        }

        TimeSpan remaining = _minimum - (_now() - _shownAt);
        if (remaining <= TimeSpan.Zero)
        {
            Hide();
        }
        else
        {
            _pending = _schedule(remaining, Hide);
        }
    }

    private void Show()
    {
        _pending = null;
        if (!_active || IsShown)
        {
            return;
        }

        IsShown = true;
        _shownAt = _now();
        _setShown(true);
    }

    private void Hide()
    {
        _pending = null;
        if (_active || !IsShown)
        {
            return;
        }

        IsShown = false;
        _setShown(false);
    }
}
