using SqlPlanViz.Editing;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>The date and time boxes of a date parameter, driven one keystroke at a time.</summary>
public class ParameterDateTimeTests
{
    private readonly ClockTests.FakeClock _clock = new();

    [Fact]
    public void TypingATimeNeverRewritesTheText()
    {
        ParameterBindingItem parameter = Parameter();

        foreach (string typed in Keystrokes("14:30:15"))
        {
            parameter.TimeText = typed;
            Assert.Equal(typed, parameter.TimeText);
        }

        Assert.True(parameter.IsValid);
        Assert.Equal("2026-12-24 14:30:15", parameter.Value);
        Assert.Equal(new DateTime(2026, 12, 24), parameter.DateValue?.Date);
    }

    [Fact]
    public void TypingATimeKeepsTheDateAlreadyChosen()
    {
        ParameterBindingItem parameter = Parameter("2020-02-03 04:05:06");

        parameter.TimeText = string.Empty;
        foreach (string typed in Keystrokes("14:30"))
        {
            parameter.TimeText = typed;
            Assert.Equal(new DateTime(2020, 2, 3), parameter.DateValue?.Date);
        }

        Assert.Equal("2020-02-03 14:30", parameter.Value);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("14")]
    [InlineData("14:")]
    [InlineData("14:3")]
    [InlineData("14:30:")]
    [InlineData("14:30:1")]
    [InlineData("25:00")]
    [InlineData("noon")]
    public void AnUnfinishedOrInvalidTimeStaysVisibleAndBlocksTheRun(string typed)
    {
        SqlEditorViewModel editor = Editor();
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);

        parameter.TimeText = typed;

        Assert.Equal(typed, parameter.TimeText);
        Assert.Contains(typed, parameter.ValidationMessage);
        Assert.False(editor.CanReplan);
    }

    [Fact]
    public void TheBatchCarriesTheTimeAsSoonAsItIsTyped()
    {
        SqlEditorViewModel editor = Editor();

        Assert.Single(editor.Parameters).TimeText = "14:30";

        // What Ctrl+Enter does: refresh the parameters, then compose.
        Assert.True(editor.CanReplan);
        editor.RefreshParameters();
        Assert.Contains("'2026-12-24T14:30:00.000'", editor.Compose().Text);
        Assert.Equal("14:30", Assert.Single(editor.Parameters).TimeText);
    }

    [Fact]
    public void ClearingAnUnfinishedTimeLeavesNoValue()
    {
        ParameterBindingItem parameter = Parameter();

        parameter.TimeText = "1";
        parameter.TimeText = string.Empty;

        Assert.Equal(string.Empty, parameter.Value);
        Assert.Null(parameter.DateValue);
        Assert.False(parameter.IsValid);
    }

    [Fact]
    public void ChoosingADateAloneMeansMidnight()
    {
        ParameterBindingItem parameter = Parameter();

        parameter.DateValue = new DateTimeOffset(new DateTime(2020, 2, 3, 17, 45, 0));

        Assert.Equal("2020-02-03 00:00:00", parameter.Value);
        Assert.Equal("00:00:00", parameter.TimeText);
    }

    [Fact]
    public void ChoosingADateKeepsAnUnfinishedTime()
    {
        ParameterBindingItem parameter = Parameter();
        parameter.TimeText = "14:";

        parameter.DateValue = new DateTimeOffset(new DateTime(2020, 2, 3));

        Assert.Equal("14:", parameter.TimeText);
        Assert.False(parameter.IsValid);
    }

    [Fact]
    public void ThePickerWritingBackTheSameDateIsNotAnEdit()
    {
        ParameterBindingItem parameter = Parameter("2020-02-03 04:05:06.1234567");

        parameter.DateValue = parameter.DateValue;

        Assert.Equal("2020-02-03 04:05:06.1234567", parameter.Value);
    }

    [Fact]
    public void ResettingReplacesAnUnfinishedTime()
    {
        ParameterBindingItem parameter = new(
            new RequiredParameter { Name = "@from", DataType = "datetime2", PlanCompiledValue = "2020-02-03 04:05:06" },
            _clock)
        {
            TimeText = "1",
        };

        parameter.ResetToPlanValue();

        Assert.Equal("04:05:06", parameter.TimeText);
        Assert.Equal(new DateTime(2020, 2, 3), parameter.DateValue?.Date);
        Assert.True(parameter.IsValid);
    }

    private static IEnumerable<string> Keystrokes(string text) =>
        Enumerable.Range(1, text.Length).Select(length => text[..length]);

    private ParameterBindingItem Parameter(string value = "") =>
        new(new RequiredParameter { Name = "@from", DataType = "datetime2" }, _clock) { Value = value };

    private SqlEditorViewModel Editor()
    {
        SqlEditorViewModel editor = new(_clock) { Text = "SELECT 1 WHERE @from > 0" };
        editor.RefreshParameters();
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);
        parameter.DataType = "datetime2";
        parameter.IsNull = false;
        return editor;
    }
}
