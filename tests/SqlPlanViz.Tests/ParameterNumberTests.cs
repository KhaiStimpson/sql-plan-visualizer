using System.Globalization;
using SqlPlanViz.Editing;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>The box of a number parameter, and the literal its text becomes in the batch.</summary>
public class ParameterNumberTests
{
    private readonly ClockTests.FakeClock _clock = new();

    [Fact]
    public void TheBatchCarriesEachKeystrokeAndNeverRewritesTheText()
    {
        SqlEditorViewModel editor = Editor("int");
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);
        parameter.Value = "7";

        foreach (string? typed in new[] { "4", "42", "042" })
        {
            parameter.Value = typed;

            // What Ctrl+Enter does: refresh the parameters, then compose.
            Assert.True(editor.CanReplan);
            editor.RefreshParameters();
            Assert.Contains($"DECLARE @p int = {typed.TrimStart('0')};", editor.Compose().Text);
            Assert.Equal(typed, Assert.Single(editor.Parameters).Value);
        }
    }

    [Theory]
    [InlineData("int", "-")]
    [InlineData("int", "abc")]
    [InlineData("int", "1.5")]
    [InlineData("int", "2147483648")]
    [InlineData("float", "1e")]
    [InlineData("float", "1e+")]
    [InlineData("decimal(9, 2)", "1.")]
    [InlineData("decimal(9, 2)", ".")]
    [InlineData("decimal(9, 2)", "1.005")]
    public void AnUnfinishedOrInvalidNumberStaysVisibleAndBlocksTheRun(string dataType, string typed)
    {
        SqlEditorViewModel editor = Editor(dataType);
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);

        parameter.Value = typed;

        Assert.Equal(typed, parameter.Value);
        Assert.Contains($"'{typed}'", parameter.ValidationMessage);
        Assert.False(editor.CanReplan);
        Assert.False(editor.Compose().IsValid);
    }

    [Theory]
    [InlineData("tinyint", "0", "-1")]
    [InlineData("tinyint", "255", "256")]
    [InlineData("smallint", "-32768", "-32769")]
    [InlineData("smallint", "32767", "32768")]
    [InlineData("int", "-2147483648", "-2147483649")]
    [InlineData("int", "2147483647", "2147483648")]
    [InlineData("bigint", "-9223372036854775808", "-9223372036854775809")]
    [InlineData("bigint", "9223372036854775807", "9223372036854775808")]
    [InlineData("smallmoney", "-214748.3648", "-214748.3649")]
    [InlineData("smallmoney", "214748.3647", "214748.3648")]
    [InlineData("money", "-922337203685477.5808", "-922337203685477.5809")]
    [InlineData("money", "922337203685477.5807", "922337203685477.5808")]
    [InlineData("decimal", "999999999999999999", "1000000000000000000")]
    [InlineData("decimal(5, 2)", "-999.99", "-1000")]
    [InlineData("numeric(38,0)", "99999999999999999999999999999999999999", "100000000000000000000000000000000000000")]
    [InlineData("decimal(38, 38)", "0.12345678901234567890123456789012345678", "1")]
    public void EachExactTypeKeepsEveryDigitUpToItsLimit(string dataType, string limit, string beyond)
    {
        AssertLiteral(limit, limit, dataType);
        Assert.Contains("out of range", AssertInvalid(beyond, dataType));
    }

    [Theory]
    [InlineData("float", "1.7976931348623157E308", "1.7976931348623157E+308", "1.8E308")]
    [InlineData("float", "-2.2250738585072014E-308", "-2.2250738585072014E-308", "-2.2E-308")]
    [InlineData("float", "1", "1.0000000000000000E+000", "1E99999999999")]
    [InlineData("float", "1", "1.0000000000000000E+000", "1E-99999999999")]
    [InlineData("real", "3.4028235E38", "3.4028234663852886E+038", "3.5E38")]
    [InlineData("float(24)", "1.1754944E-38", "1.1754943508222875E-038", "1E-38")]
    public void FloatAndRealReachTheirLimits(string dataType, string typed, string literal, string beyond)
    {
        AssertLiteral(literal, typed, dataType);
        Assert.Contains("out of range", AssertInvalid(beyond, dataType));
    }

    [Theory]
    [InlineData("0.1", "1.0000000000000001E-001", "float")]
    [InlineData("-1.5000000000000000e+000", "-1.5000000000000000E+000", "float")]
    [InlineData("3.1415926535897931e+000", "3.1415926535897931E+000", "float")]
    [InlineData("0", "0E0", "real")]
    [InlineData("0.1", "1.0000000149011612E-001", "real")]
    [InlineData("1.0000000149011612e-001", "1.0000000149011612E-001", "real")]
    [InlineData("9007199254740992", "9.0071992547409920E+015", "float")]
    public void AFloatIsWrittenAsAFloatLiteral(string typed, string literal, string dataType) =>
        AssertLiteral(literal, typed, dataType);

    [Theory]
    [InlineData("9007199254740993", "float", "9007199254740992")]
    [InlineData("0.12345678901234567890", "float", "0.12345678901234568")]
    [InlineData("16777217", "real", "16777216")]
    public void ANumberFloatWouldRoundIsRefused(string typed, string dataType, string nearest) =>
        Assert.Contains($"nearest it can hold is {nearest}.", AssertInvalid(typed, dataType));

    [Theory]
    [InlineData(" 42 ", "42", "int")]
    [InlineData("+7", "7", "int")]
    [InlineData("-0", "0", "int")]
    [InlineData("5.00", "5", "int")]
    [InlineData("1e3", "1000", "int")]
    [InlineData("1.50", "1.5", "decimal(9, 1)")]
    [InlineData(".5", "0.5", "decimal(9, 2)")]
    [InlineData("-125e-4", "-0.0125", "decimal(9, 4)")]
    [InlineData("$19.9900", "19.99", "money")]
    [InlineData("-$19.9900", "-19.99", "smallmoney")]
    [InlineData("$-19.9900", "-19.99", "money")]
    public void OtherWaysOfWritingTheSameNumberAreAccepted(string typed, string literal, string dataType) =>
        AssertLiteral(literal, typed, dataType);

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    [InlineData("sv-SE")]
    public void TheRegionNeverChangesWhatANumberMeans(string culture)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            AssertLiteral("-1.234", "-1.234", "decimal(9, 3)");
            Assert.Contains("comma", AssertInvalid("1,234", "decimal(9, 3)"));
            Assert.Contains("comma", AssertInvalid("1.234,5", "float"));
            AssertInvalid("1 234", "int");
            Assert.Contains("-922337203685477.5808 to 922337203685477.5807", AssertInvalid("1e20", "money"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("$5", "int")]
    [InlineData("-$-5", "money")]
    [InlineData("0x10", "int")]
    [InlineData("1;DROP TABLE t", "int")]
    [InlineData("NaN", "float")]
    [InlineData("Infinity", "float")]
    [InlineData("\u0664\u0662", "int")]
    [InlineData("5", "decimal(")]
    [InlineData("5", "decimal(39, 0)")]
    [InlineData("5", "decimal(5, 6)")]
    [InlineData("5", "float(54)")]
    public void AnythingElseIsRefused(string typed, string dataType) => AssertInvalid(typed, dataType);

    [Fact]
    public void AnEmptyNumberNeedsAValueAndNullDoesNot()
    {
        SqlEditorViewModel editor = Editor("bigint");
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);

        parameter.Value = string.Empty;
        Assert.False(editor.CanReplan);

        parameter.IsNull = true;
        Assert.True(editor.CanReplan);
        Assert.Contains("DECLARE @p bigint = NULL;", editor.Compose().Text);
    }

    [Fact]
    public void ResettingPutsBackThePlansNumberDigitForDigit()
    {
        ParameterBindingItem parameter = new(
            new RequiredParameter { Name = "@p", DataType = "bigint", PlanCompiledValue = "9007199254740993" },
            _clock);
        Assert.Equal("9007199254740993", parameter.Value);

        parameter.Value = "-";
        parameter.ResetToPlanValue();

        Assert.Equal("9007199254740993", parameter.Value);
        Assert.True(parameter.IsValid);
    }

    [Fact]
    public void ATableGridWithTheSameColumnsIsLeftAsItIs()
    {
        ParameterBindingItem parameter = new(
            new RequiredParameter { Name = "@ids", DataType = "dbo.IdList", IsTableValued = true }, _clock);
        TvpColumn[] columns = [new() { Name = "Id", DataType = "bigint" }];

        Assert.True(parameter.SetTableColumns(columns));
        TvpColumnItem column = Assert.Single(parameter.Columns);

        Assert.False(parameter.SetTableColumns(columns));
        Assert.Same(column, Assert.Single(parameter.Columns));
        Assert.True(parameter.SetTableColumns([new() { Name = "Id", DataType = "int" }]));
    }

    private static void AssertLiteral(string literal, string typed, string dataType)
    {
        LiteralResult result = SqlLiteral.Format(typed, dataType, isNull: false);
        Assert.Null(result.Error);
        Assert.Equal(literal, result.Text);
    }

    private static string AssertInvalid(string typed, string dataType)
    {
        LiteralResult result = SqlLiteral.Format(typed, dataType, isNull: false);
        Assert.False(result.IsValid, $"{typed} became {result.Text}");
        return result.Error!;
    }

    private SqlEditorViewModel Editor(string dataType)
    {
        SqlEditorViewModel editor = new(_clock) { Text = "SELECT 1 WHERE @p > 0" };
        editor.RefreshParameters();
        ParameterBindingItem parameter = Assert.Single(editor.Parameters);
        parameter.DataType = dataType;
        parameter.IsNull = false;
        return editor;
    }
}
