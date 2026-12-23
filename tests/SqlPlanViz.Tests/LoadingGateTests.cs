using SqlPlanViz.Common;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>A loader shows after 300ms and then stays for at least 400ms (Std §9).</summary>
public class LoadingGateTests
{
    /// <summary>A fake clock and timer queue: time only moves when the test says so.</summary>
    private sealed class FakeTime
    {
        private readonly List<(DateTime At, Action Run, Handle Handle)> _timers = [];

        public DateTime Now { get; private set; } = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

        public IDisposable Schedule(TimeSpan delay, Action run)
        {
            Handle handle = new();
            _timers.Add((Now + delay, run, handle));
            return handle;
        }

        public void Advance(int ms)
        {
            DateTime until = Now.AddMilliseconds(ms);
            while (true)
            {
                (DateTime At, Action Run, Handle Handle) due = _timers.Where(t => !t.Handle.Disposed && t.At <= until).OrderBy(t => t.At).FirstOrDefault();
                if (due.Run is null)
                {
                    break;
                }

                _timers.Remove(due);
                Now = due.At;
                due.Run();
            }

            Now = until;
        }

        public sealed class Handle : IDisposable
        {
            public bool Disposed { get; private set; }

            public void Dispose() => Disposed = true;
        }
    }

    private static (LoadingGate Gate, FakeTime Time, List<(bool Shown, DateTime At)> Log) Create()
    {
        FakeTime time = new();
        List<(bool, DateTime)> log = new();
        LoadingGate gate = new(
            shown => log.Add((shown, time.Now)),
            time.Schedule,
            () => time.Now,
            TimeSpan.FromMilliseconds(300),
            TimeSpan.FromMilliseconds(400));
        return (gate, time, log);
    }

    [Fact]
    public void WorkUnder300MsShowsNothing()
    {
        (LoadingGate? gate, FakeTime? time, List<(bool Shown, DateTime At)>? log) = Create();
        gate.SetActive(true);
        time.Advance(250);
        gate.SetActive(false);
        time.Advance(1000);

        Assert.Empty(log);
        Assert.False(gate.IsShown);
    }

    [Fact]
    public void WorkOf350MsShowsForAtLeast400Ms()
    {
        (LoadingGate? gate, FakeTime? time, List<(bool Shown, DateTime At)>? log) = Create();
        DateTime start = time.Now;
        gate.SetActive(true);
        time.Advance(350);
        gate.SetActive(false);
        time.Advance(1000);

        Assert.Equal(2, log.Count);
        Assert.True(log[0].Shown);
        Assert.Equal(start.AddMilliseconds(300), log[0].At);
        Assert.False(log[1].Shown);
        Assert.Equal(TimeSpan.FromMilliseconds(400), log[1].At - log[0].At);
    }

    [Fact]
    public void LongWorkHidesAsSoonAsItEnds()
    {
        (LoadingGate? gate, FakeTime? time, List<(bool Shown, DateTime At)>? log) = Create();
        gate.SetActive(true);
        time.Advance(2000);
        gate.SetActive(false);

        Assert.Equal(2, log.Count);
        Assert.False(gate.IsShown);
    }

    [Fact]
    public void RestartingDuringTheMinimumKeepsItShown()
    {
        (LoadingGate? gate, FakeTime? time, List<(bool Shown, DateTime At)>? log) = Create();
        gate.SetActive(true);
        time.Advance(320);
        gate.SetActive(false);
        time.Advance(100);
        gate.SetActive(true);
        time.Advance(1000);

        Assert.Single(log);
        Assert.True(gate.IsShown);
    }

    [Fact]
    public void DefaultsComeFromTheMotionTokens()
    {
        FakeTime time = new();
        bool shown = false;
        LoadingGate gate = new(s => shown = s, time.Schedule, () => time.Now);
        gate.SetActive(true);
        time.Advance((int)Themes.GaugeMotion.LoadingDelay.TotalMilliseconds - 1);
        Assert.False(shown);
        time.Advance(1);
        Assert.True(shown);
    }
}
