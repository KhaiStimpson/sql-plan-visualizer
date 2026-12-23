using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// A real SQL Server 2019 capture of the lookup-storm query. The server writes the lookup as
/// a Clustered Index Seek with <c>IndexScan Lookup="1"</c>, not as "Key Lookup", so these
/// tests pin the parser's translation and the fix-first pipeline on genuine output rather
/// than the hand-shaped samples.
/// </summary>
public class LiveLookupParsingTests
{
    private const string Sql =
        "SELECT o.OrderId, o.OrderDate, o.Total\r\nFROM dbo.Orders AS o\r\nWHERE o.CustomerId = @CustomerId\r\n  AND YEAR(o.OrderDate) = 2024\r\nORDER BY o.OrderDate DESC;";

    private static Model.PlanStatement Load() =>
        ShowplanParser.Parse(SampleLoader.Load("sql2019-lookup-actual.sqlplan")).Statements
            .OrderByDescending(s => s.Summary.TotalSubtreeCost).First();

    [Fact]
    public void LookupFlaggedClusteredSeek_IsParsedAsKeyLookup()
    {
        PlanStatement statement = Load();
        PlanNode lookup = Assert.Single(statement.AllNodes, n => n.PhysicalOp == "Key Lookup");
        Assert.Equal(50_000, lookup.ActualExecutions);
        Assert.Contains(statement.Findings, f => f.RuleId == "key-lookup-storm");
    }

    [Fact]
    public void LiveCapture_GetsTheRewriteAndTheCoveringIndex()
    {
        FixPlan plan = FixPlanner.Build(Load(), Sql);

        ProposedChange rewrite = Assert.Single(plan.Changes, c => c.Kind == ChangeKind.QueryRewrite);
        Assert.Equal(4, rewrite.Line);
        Assert.Contains("o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'", plan.ApplyEdits());

        ProposedChange index = Assert.Single(plan.Changes, c => c.Kind == ChangeKind.Index);
        Assert.True(index.Script!.Contains("([CustomerId], [OrderDate] DESC)"), index.Script);
        Assert.True(index.Script.Contains("INCLUDE ([Total])"), index.Script);
    }
}

/// <summary>
/// The same query after the fix (rewrite + covering index) on the same SQL Server 2019
/// database: a dynamic seek with no lookup and no sort.
/// </summary>
public class LiveAfterFixTests
{
    private static Model.PlanStatement Before() =>
        ShowplanParser.Parse(SampleLoader.Load("sql2019-lookup-actual.sqlplan")).Statements
            .OrderByDescending(s => s.Summary.TotalSubtreeCost).First();

    private static Model.PlanStatement After() =>
        ShowplanParser.Parse(SampleLoader.Load("sql2019-after-fix-actual.sqlplan")).Statements
            .OrderByDescending(s => s.Summary.TotalSubtreeCost).First();

    [Fact]
    public void DynamicSeekRange_ReadsAsOneStep()
    {
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(After());

        ExecutionStep range = Assert.Single(steps, s => s.Sentence == "Work out the range of values to search for");
        Assert.Contains("Merge Interval", range.Technical);
        Assert.DoesNotContain(steps, s => s.Node.PhysicalOp is "Constant Scan" or "Compute Scalar" or "Concatenation");
        Assert.Equal(3, steps.Count); // range, index seek, nested loops
        Assert.Equal(Enumerable.Range(1, steps.Count), steps.Select(s => s.Number));
    }

    [Fact]
    public void Fix_IsMeasuredAsBetter()
    {
        OutcomeComparison? outcome = OutcomeComparison.Compare(Before(), After());

        Assert.NotNull(outcome);
        Assert.True(outcome.IsMeasured);
        Assert.Equal(OutcomeDirection.Better, outcome.Direction);
        Assert.Contains(outcome.Metrics, m => m.Label == "Rows read" && m.Direction == OutcomeDirection.Better);
        Assert.DoesNotContain(After().Findings, f => f.RuleId == "key-lookup-storm");
    }
}

public class LiveAfterFixWordingTests
{
    [Fact]
    public void DynamicSeekSteps_HideInternalExpressions()
    {
        PlanStatement statement = ShowplanParser.Parse(SampleLoader.Load("sql2019-after-fix-actual.sqlplan")).Statements
            .OrderByDescending(s => s.Summary.TotalSubtreeCost).First();
        string sql = "SELECT o.OrderId, o.OrderDate, o.Total\r\nFROM dbo.Orders AS o\r\nWHERE o.CustomerId = @CustomerId\r\n  AND o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'\r\nORDER BY o.OrderDate DESC;";

        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(statement, sql);

        Assert.All(steps, s => Assert.DoesNotMatch(@"\bExpr\d+\b", s.Sentence));
        Assert.Contains(steps, s => s.Sentence.Contains("within the range worked out in the step before"));
        Assert.Contains(steps, s => s.Sentence.Contains("once for each range"));
    }
}
