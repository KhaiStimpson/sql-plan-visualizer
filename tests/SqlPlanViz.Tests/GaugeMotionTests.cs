using System.Globalization;
using System.Text.Json;
using SqlPlanViz.Themes;
using Windows.Foundation;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>The generated GaugeMotion constants match the vendored kit's tokens.json.</summary>
public class GaugeMotionTests
{
    private static JsonElement Tokens()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "design", "gauge", "tokens.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        string json = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "design", "gauge", "tokens.json"));
        return JsonDocument.Parse(json).RootElement;
    }

    private static TimeSpan Ms(JsonElement group, string key)
    {
        string text = group.GetProperty(key).GetString()!;
        Assert.EndsWith("ms", text);
        return TimeSpan.FromMilliseconds(int.Parse(text[..^2], CultureInfo.InvariantCulture));
    }

    private static (double, double, double, double) Bezier(JsonElement group, string key)
    {
        string text = group.GetProperty(key).GetString()!;
        string inner = text["cubic-bezier(".Length..^1];
        double[] n = inner.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        return (n[0], n[1], n[2], n[3]);
    }

    [Fact]
    public void DurationsMatchTokens()
    {
        JsonElement motion = Tokens().GetProperty("motion");
        Assert.Equal(TimeSpan.FromMilliseconds(120), GaugeMotion.Fast);
        Assert.Equal(Ms(motion, "motion-fast"), GaugeMotion.Fast);
        Assert.Equal(Ms(motion, "motion-base"), GaugeMotion.Base);
        Assert.Equal(Ms(motion, "motion-slow"), GaugeMotion.Slow);
        Assert.Equal(Ms(motion, "loading-delay"), GaugeMotion.LoadingDelay);
        Assert.Equal(Ms(motion, "loading-min"), GaugeMotion.LoadingMin);
        Assert.Equal(Ms(motion, "indeterminate-cycle"), GaugeMotion.IndeterminateCycle);
        Assert.Equal(motion.GetProperty("motion-shift").GetString(), $"{GaugeMotion.ShiftPx}px");
    }

    [Fact]
    public void ReducedDurationsMatchTokens()
    {
        JsonElement reduced = Tokens().GetProperty("reduced-motion");
        Assert.Equal(Ms(reduced, "motion-fast"), GaugeMotion.ReducedFast);
        Assert.Equal(Ms(reduced, "motion-base"), GaugeMotion.ReducedBase);
        Assert.Equal(Ms(reduced, "motion-slow"), GaugeMotion.ReducedSlow);
    }

    [Theory]
    [InlineData("ease-standard")]
    [InlineData("ease-enter")]
    [InlineData("ease-exit")]
    public void EasingsMatchTokens(string key)
    {
        (double, double, double, double) expected = Bezier(Tokens().GetProperty("motion"), key);
        (Point P1, Point P2) actual = key switch
        {
            "ease-standard" => GaugeMotion.EaseStandard,
            "ease-enter" => GaugeMotion.EaseEnter,
            _ => GaugeMotion.EaseExit,
        };
        // Windows.Foundation.Point stores floats, so compare to float precision.
        Assert.Equal(expected.Item1, actual.P1.X, 6);
        Assert.Equal(expected.Item2, actual.P1.Y, 6);
        Assert.Equal(expected.Item3, actual.P2.X, 6);
        Assert.Equal(expected.Item4, actual.P2.Y, 6);
    }

    [Fact]
    public void ReducedMotionPreferenceOverridesSystem()
    {
        GaugeMotion.Preference = ReducedMotionPreference.On;
        Assert.True(GaugeMotion.Reduced);
        Assert.Equal(TimeSpan.Zero, GaugeMotion.BaseNow);
        GaugeMotion.Preference = ReducedMotionPreference.Off;
        Assert.False(GaugeMotion.Reduced);
        Assert.Equal(GaugeMotion.Base, GaugeMotion.BaseNow);
    }
}
