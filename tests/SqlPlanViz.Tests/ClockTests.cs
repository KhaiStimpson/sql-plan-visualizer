using System.Text.Json;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Editing;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>Behaviour that depends on the time, run on a clock the test controls.</summary>
public class ClockTests
{
    /// <summary>22:30 UTC on the 23rd, which is 08:30 on the 24th in a UTC+10 local zone.</summary>
    internal sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 23, 22, 30, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("UTC+10", TimeSpan.FromHours(10), "UTC+10", "UTC+10");

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _utcNow.Ticks;

        public void Advance(int milliseconds) => _utcNow = _utcNow.AddMilliseconds(milliseconds);
    }

    private readonly FakeClock _clock = new();

    [Fact]
    public void TypingWithinTheWindowIsOneUndoStep()
    {
        SqlDocument document = new(_clock);
        document.Insert(0, "a");
        _clock.Advance(900);
        document.Insert(1, "b");

        // The window runs from the last keystroke, not the first.
        _clock.Advance(900);
        document.Insert(2, "c");

        document.Undo();
        Assert.Equal(string.Empty, document.Text);
    }

    [Fact]
    public void TypingAfterAPauseIsANewUndoStep()
    {
        SqlDocument document = new(_clock);
        document.Insert(0, "a");
        _clock.Advance(901);
        document.Insert(1, "b");

        document.Undo();
        Assert.Equal("a", document.Text);
    }

    [Fact]
    public void ATimeWithNoDateGetsTodaysLocalDate()
    {
        SqlEditorViewModel editor = new(_clock) { Text = "DECLARE @unused int; SELECT 1 WHERE @from > 0" };
        editor.RefreshParameters();
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);
        parameter.Value = string.Empty;

        parameter.TimeText = "09:15:00";

        Assert.Equal("2026-12-24 09:15:00", parameter.Value);
    }

    [Fact]
    public void ATimeKeepsTheDateAlreadyEntered()
    {
        ParameterBindingItem parameter = new(new RequiredParameter { Name = "@from", DataType = "datetime2" }, _clock)
        {
            Value = "2020-02-03 04:05:06",
        };

        parameter.TimeText = "09:15:00";

        Assert.Equal("2020-02-03 09:15:00", parameter.Value);
    }

    [Fact]
    public void ARegressionBaselineIsStampedInUtc()
    {
        string path = Path.GetTempFileName();
        try
        {
            PlanRegressionBaselineStore.Save(Statement(), path, _clock);

            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("2026-12-23T22:30:00Z", json.RootElement.GetProperty("CreatedUtc").GetString());
            Assert.True(PlanRegressionBaselineStore.Check(Statement(), path).Success);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ARegressionBaselineWithoutATimestampStillChecks()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""{ "Fingerprint": "{{Statement().Fingerprint}}" }""");
            Assert.True(PlanRegressionBaselineStore.Check(Statement(), path).Success);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static PlanStatement Statement() =>
        ShowplanParser.Parse(SampleLoader.Load(SampleLoader.OrdersActual), SampleLoader.OrdersActual).Statements[0];
}
