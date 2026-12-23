using SqlPlanViz.Diagnostics;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// Each rewrite form, checked by applying its edit to the original text: the span must be
/// exact, the column copied as written, and the result must mean the same rows.
/// </summary>
public class SqlRewriterTests
{
    private static string Apply(string sql, IEnumerable<SqlRewrite> rewrites)
    {
        foreach (SqlEdit? edit in rewrites.Select(r => r.Edit).OrderByDescending(e => e.Start))
        {
            sql = sql[..edit.Start] + edit.Replacement + sql[(edit.Start + edit.Length)..];
        }

        return sql;
    }

    private static void AssertRewrites(string sql, string expected)
    {
        IReadOnlyList<SqlRewrite> rewrites = SqlRewriter.FindSargableRewrites(sql);
        Assert.NotEmpty(rewrites);
        Assert.Equal(expected, Apply(sql, rewrites));
    }

    [Fact]
    public void Year_EqualsIntegerLiteral_BecomesDateRange()
    {
        const string sql = "SELECT o.OrderId FROM dbo.Orders AS o\r\nWHERE o.CustomerId = @c\r\n  AND YEAR(o.OrderDate) = 2024;";

        SqlRewrite rewrite = Assert.Single(SqlRewriter.FindSargableRewrites(sql));

        Assert.Equal("YEAR() wrapping a column", rewrite.Kind);
        Assert.Equal("o.OrderDate", rewrite.Column);
        Assert.Equal("YEAR(o.OrderDate) = 2024", rewrite.Before);
        Assert.Equal("o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'", rewrite.After);
        Assert.Equal(rewrite.After, rewrite.Edit.Replacement);
        Assert.Equal(sql.IndexOf("YEAR(", StringComparison.Ordinal), rewrite.Edit.Start);
        Assert.Equal("YEAR(o.OrderDate) = 2024".Length, rewrite.Edit.Length);
        Assert.Contains("YEAR()", rewrite.PlainReason);
        Assert.True(rewrite.IsRange);
    }

    [Fact]
    public void Year_LiteralFirst_IsTheSamePredicate()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE 1999 = YEAR(t.d)",
            "SELECT * FROM t WHERE t.d >= '1999-01-01' AND t.d < '2000-01-01'");
    }

    [Theory]
    [InlineData("year")]
    [InlineData("yy")]
    [InlineData("YYYY")]
    public void DatePart_Year_BecomesDateRange(string part)
    {
        string sql = $"SELECT * FROM t WHERE DATEPART({part}, t.d) = 2024";

        SqlRewrite rewrite = Assert.Single(SqlRewriter.FindSargableRewrites(sql));

        Assert.Equal("DATEPART(year) wrapping a column", rewrite.Kind);
        Assert.Equal("SELECT * FROM t WHERE t.d >= '2024-01-01' AND t.d < '2025-01-01'", Apply(sql, [rewrite]));
    }

    [Fact]
    public void DatePart_OtherParts_AreLeftAlone()
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT * FROM t WHERE DATEPART(month, t.d) = 3"));
    }

    [Fact]
    public void Year_EqualsParameter_UsesDateFromParts()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE YEAR(t.d) = @Year",
            "SELECT * FROM t WHERE t.d >= DATEFROMPARTS(@Year, 1, 1) AND t.d < DATEFROMPARTS(@Year + 1, 1, 1)");
    }

    [Fact]
    public void Year_OfAnExpression_IsLeftAlone()
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT * FROM t WHERE YEAR(GETDATE()) = 2024"));
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT * FROM t WHERE YEAR(t.d) = t.y"));
    }

    [Fact]
    public void CastToDate_BecomesOneDayRange()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE CAST(t.CreatedAt AS date) = '2024-03-01'",
            "SELECT * FROM t WHERE t.CreatedAt >= '2024-03-01' AND t.CreatedAt < DATEADD(day, 1, '2024-03-01')");
    }

    [Fact]
    public void ConvertToDate_WithParameter_BecomesOneDayRange()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE CONVERT(date, t.CreatedAt) = @Day",
            "SELECT * FROM t WHERE t.CreatedAt >= @Day AND t.CreatedAt < DATEADD(day, 1, @Day)");
    }

    [Fact]
    public void CastToDate_AgainstADatetimeVariable_IsLeftAlone()
    {
        // Comparing a date to a datetime only matches midnight; a whole-day range would not.
        const string sql = "DECLARE @At datetime = GETDATE();\nSELECT * FROM t WHERE CAST(t.CreatedAt AS date) = @At;";
        Assert.Empty(SqlRewriter.FindSargableRewrites(sql));
    }

    [Fact]
    public void CastToDate_AgainstADateVariable_IsRewritten()
    {
        const string sql = "DECLARE @Day date = '2024-03-01';\nSELECT * FROM t WHERE CAST(t.CreatedAt AS date) = @Day;";
        Assert.Single(SqlRewriter.FindSargableRewrites(sql));
    }

    [Fact]
    public void CastToDate_AgainstALiteralWithATime_IsLeftAlone()
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT * FROM t WHERE CAST(t.CreatedAt AS date) = '2024-03-01 10:00'"));
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT * FROM t WHERE CONVERT(date, t.CreatedAt, 112) = '20240301'"));
    }

    [Fact]
    public void Left_WithMatchingLiteral_BecomesLike()
    {
        AssertRewrites(
            "SELECT * FROM c WHERE LEFT(c.Code, 3) = 'ABC'",
            "SELECT * FROM c WHERE c.Code LIKE 'ABC%'");
        AssertRewrites(
            "SELECT * FROM c WHERE N'XY' = LEFT(c.Code, 2)",
            "SELECT * FROM c WHERE c.Code LIKE N'XY%'");
    }

    [Theory]
    [InlineData("SELECT * FROM c WHERE LEFT(c.Code, 4) = 'ABC'")] // length differs
    [InlineData("SELECT * FROM c WHERE LEFT(c.Code, 3) = 'A%C'")] // a LIKE wildcard
    [InlineData("SELECT * FROM c WHERE LEFT(c.Code, 3) = 'A_C'")]
    [InlineData("SELECT * FROM c WHERE LEFT(c.Code, 3) = 'AB '")] // '=' pads trailing spaces, LIKE doesn't
    public void Left_WhenLikeWouldMatchDifferently_IsLeftAlone(string sql)
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites(sql));
    }

    [Fact]
    public void IsNull_WithFallbackThatCannotMatch_ComparesTheColumn()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE ISNULL(t.Status, 0) = 5",
            "SELECT * FROM t WHERE t.Status = 5");
        AssertRewrites(
            "SELECT * FROM t WHERE ISNULL(t.Region, 'none') = 'EU'",
            "SELECT * FROM t WHERE t.Region = 'EU'");
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE ISNULL(t.Status, 0) = 0")] // NULL rows match too
    [InlineData("SELECT * FROM t WHERE ISNULL(t.Region, 'eu') = 'EU'")] // equal under a case-insensitive collation
    [InlineData("SELECT * FROM t WHERE ISNULL(t.Status, @x) = 5")] // fallback not a literal
    [InlineData("SELECT * FROM t WHERE NOT (ISNULL(t.Status, 0) = 5)")] // NOT turns FALSE and UNKNOWN apart
    public void IsNull_WhenNullRowsWouldBehaveDifferently_IsLeftAlone(string sql)
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites(sql));
    }

    [Fact]
    public void UnderOr_TheRangeIsParenthesised()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE t.a = 1 OR YEAR(t.d) = 2024",
            "SELECT * FROM t WHERE t.a = 1 OR (t.d >= '2024-01-01' AND t.d < '2025-01-01')");
    }

    [Fact]
    public void UnderNot_TheRangeIsParenthesised()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE NOT YEAR(t.d) = 2024",
            "SELECT * FROM t WHERE NOT (t.d >= '2024-01-01' AND t.d < '2025-01-01')");
    }

    [Fact]
    public void UnderAnd_OrInsideParentheses_NoExtraParentheses()
    {
        AssertRewrites(
            "SELECT * FROM t WHERE t.a = 1 AND (YEAR(t.d) = 2024)",
            "SELECT * FROM t WHERE t.a = 1 AND (t.d >= '2024-01-01' AND t.d < '2025-01-01')");
    }

    [Fact]
    public void JoinOnAndHaving_AreRewrittenToo()
    {
        AssertRewrites(
            "SELECT a.Id FROM a JOIN b ON b.Id = a.Id AND YEAR(b.d) = 2023 GROUP BY a.Id, b.Code HAVING LEFT(b.Code, 1) = 'X'",
            "SELECT a.Id FROM a JOIN b ON b.Id = a.Id AND b.d >= '2023-01-01' AND b.d < '2024-01-01' GROUP BY a.Id, b.Code HAVING b.Code LIKE 'X%'");
    }

    [Fact]
    public void SelectListAndOrderBy_AreNotFilters()
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT YEAR(t.d) FROM t ORDER BY YEAR(t.d)"));
        Assert.Empty(SqlRewriter.FindSargableRewrites("SELECT CASE WHEN YEAR(t.d) = 2024 THEN 1 END FROM t"));
    }

    [Fact]
    public void ColumnText_IsCopiedVerbatim()
    {
        const string sql = "select * from [Sales].[Orders] as [o] where year( [o].[Order Date] ) = 2024";

        SqlRewrite rewrite = Assert.Single(SqlRewriter.FindSargableRewrites(sql));

        Assert.Equal("[o].[Order Date]", rewrite.Column);
        Assert.Equal("year( [o].[Order Date] ) = 2024", rewrite.Before);
        Assert.Equal(
            "select * from [Sales].[Orders] as [o] where [o].[Order Date] >= '2024-01-01' AND [o].[Order Date] < '2025-01-01'",
            Apply(sql, [rewrite]));
    }

    [Fact]
    public void SeveralRewrites_InOneBatch_DoNotOverlapAndApplyTogether()
    {
        const string sql =
            "SELECT * FROM t WHERE YEAR(t.d) = 2024 AND LEFT(t.c, 2) = 'AB';\n"
            + "SELECT * FROM u WHERE EXISTS (SELECT 1 FROM v WHERE v.k = u.k AND ISNULL(v.s, 0) = 1);";

        IReadOnlyList<SqlRewrite> rewrites = SqlRewriter.FindSargableRewrites(sql);

        Assert.Equal(3, rewrites.Count);
        Assert.True(rewrites.Zip(rewrites.Skip(1)).All(p => p.First.Edit.Start + p.First.Edit.Length <= p.Second.Edit.Start));
        Assert.Equal(
            "SELECT * FROM t WHERE t.d >= '2024-01-01' AND t.d < '2025-01-01' AND t.c LIKE 'AB%';\n"
            + "SELECT * FROM u WHERE EXISTS (SELECT 1 FROM v WHERE v.k = u.k AND v.s = 1);",
            Apply(sql, rewrites));
    }

    [Theory]
    [InlineData("")]
    [InlineData("SELECT * FROM WHERE YEAR(t.d) = 2024")]
    [InlineData("this is not sql")]
    public void TextThatDoesNotParse_GivesNoRewrites(string sql)
    {
        Assert.Empty(SqlRewriter.FindSargableRewrites(sql));
    }
}
