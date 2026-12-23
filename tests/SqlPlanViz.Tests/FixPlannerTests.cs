using System.Globalization;
using System.Text;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;
using Xunit.Abstractions;

namespace SqlPlanViz.Tests;

/// <summary>
/// The Fix view's model for the samples. The lookup-storm sample is the reference case: one
/// bad date filter explains the lookups, the bad estimate and the spill, and the planner must
/// hand back exactly one rewrite, one index and one statistics refresh for it.
/// </summary>
public class FixPlannerTests(ITestOutputHelper output)
{
    private const string LookupStormSql =
        "SELECT o.OrderId, o.OrderDate, o.Total\r\n"
        + "FROM dbo.Orders AS o\r\n"
        + "WHERE o.CustomerId = @CustomerId\r\n"
        + "  AND YEAR(o.OrderDate) = 2024\r\n"
        + "ORDER BY o.OrderDate DESC;";

    private static PlanStatement Load(string sample) =>
        ShowplanParser.Parse(SampleLoader.Load(sample)).Statements[0];

    [Fact]
    public void LookupStorm_StatementTextIsTheEditorSql()
    {
        // The rest of these tests rely on the statement text being what the editor shows.
        Assert.Equal(LookupStormSql, Load(SampleLoader.NestedLoopLookupStorm).Summary.StatementText);
    }

    [Fact]
    public void LookupStorm_HasOneCriticalCauseExplainingTheLookupsEstimateAndSpill()
    {
        FixPlan plan = FixPlanner.Build(Load(SampleLoader.NestedLoopLookupStorm));
        output.WriteLine(Dump(plan));

        RootCause critical = Assert.Single(plan.Causes, c => c.Severity == FindingSeverity.Critical);
        Assert.Same(plan.Causes[0], critical);
        Assert.Equal("non-sargable-predicate", critical.Primary.RuleId);
        Assert.Equal("The date filter can't use an index", critical.PlainTitle);

        List<string> symptoms = critical.Symptoms.Select(s => s.Finding.RuleId).ToList();
        Assert.Contains("key-lookup-storm", symptoms);
        Assert.Contains("estimate-blowup-origin", symptoms);
        Assert.Contains("spill-to-tempdb", symptoms);
        Assert.DoesNotContain("fat-inner-side-loop", symptoms); // restates the lookup storm on the same operator
        Assert.DoesNotContain("cost-model-divergence", symptoms);
        Assert.Contains("stale-statistics", symptoms);

        Assert.All(critical.Symptoms, s => Assert.InRange(s.Share, 0, 1));
        Assert.True(critical.Share > 0.9, $"Main cause share was {critical.Share}");
    }

    [Fact]
    public void LookupStorm_CauseSharesAddUpToAtMostOne()
    {
        FixPlan plan = FixPlanner.Build(Load(SampleLoader.NestedLoopLookupStorm));

        Assert.All(plan.Causes, c => Assert.InRange(c.Share, 0, 1));
        Assert.InRange(plan.Causes.Sum(c => c.Share), 0, 1.0000001);
    }

    [Fact]
    public void LookupStorm_ChangesAreRewriteThenIndexThenStatistics()
    {
        FixPlan plan = FixPlanner.Build(Load(SampleLoader.NestedLoopLookupStorm));

        Assert.Collection(
            plan.Changes,
            rewrite =>
            {
                Assert.Equal("Rewrite the date filter", rewrite.Title);
                Assert.Equal(ChangeKind.QueryRewrite, rewrite.Kind);
                Assert.Equal(ChangeSafety.QueryOnly, rewrite.Safety);
                Assert.Equal(4, rewrite.Line);
                SqlEdit edit = Assert.Single(rewrite.Edits);
                Assert.Equal("YEAR(o.OrderDate) = 2024", LookupStormSql.Substring(edit.Start, edit.Length));
                Assert.Equal("o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'", edit.Replacement);
                Assert.Contains("non-sargable-predicate", rewrite.Resolves);
            },
            index =>
            {
                Assert.Equal("Add one index", index.Title);
                Assert.Equal(ChangeKind.Index, index.Kind);
                Assert.Equal(ChangeSafety.ChangesDatabase, index.Safety);
                Assert.Equal(
                    "CREATE NONCLUSTERED INDEX [IX_Orders_CustomerId_OrderDate]" + Environment.NewLine
                    + "ON [dbo].[Orders] ([CustomerId], [OrderDate] DESC)" + Environment.NewLine
                    + "INCLUDE ([Total]);",
                    index.Script);
                Assert.Contains("50,000", index.Explanation);
                Assert.Contains("sort", index.Explanation);
                Assert.Contains("IX_Orders_CustomerId", index.Explanation);
                Assert.False(string.IsNullOrEmpty(index.Caveat));
                Assert.Contains("key-lookup-storm", index.Resolves);
                Assert.Contains("fat-inner-side-loop", index.Resolves);
                Assert.Contains("spill-to-tempdb", index.Resolves);
                Assert.Contains("missing-index-merge", index.Resolves);
            },
            statistics =>
            {
                Assert.Equal("Refresh statistics", statistics.Title);
                Assert.Equal(ChangeKind.Statistics, statistics.Kind);
                Assert.Equal(ChangeSafety.ChangesDatabase, statistics.Safety);
                Assert.Equal("UPDATE STATISTICS [dbo].[Orders] [IX_Orders_CustomerId];", statistics.Script);
                Assert.Contains("stale-statistics", statistics.Resolves);
            });

        // Every change belongs to the cause it fixes; no hint when better changes exist.
        Assert.Equal(plan.Changes, plan.Causes[0].Changes);
        Assert.DoesNotContain(plan.Changes, c => c.Kind == ChangeKind.Hint);
    }

    [Fact]
    public void LookupStorm_ApplyEditsGivesTheRewrittenSql()
    {
        FixPlan plan = FixPlanner.Build(Load(SampleLoader.NestedLoopLookupStorm));

        Assert.Equal(
            "SELECT o.OrderId, o.OrderDate, o.Total\r\n"
            + "FROM dbo.Orders AS o\r\n"
            + "WHERE o.CustomerId = @CustomerId\r\n"
            + "  AND o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'\r\n"
            + "ORDER BY o.OrderDate DESC;",
            plan.ApplyEdits());
    }

    [Fact]
    public void LookupStorm_EditsTargetTheSqlPassedIn()
    {
        // The editor text can differ from the plan's statement text; offsets follow the editor.
        string editorSql = "-- tuned\n" + LookupStormSql.Replace("\r\n", "\n");
        FixPlan plan = FixPlanner.Build(Load(SampleLoader.NestedLoopLookupStorm), editorSql);

        Assert.Equal(editorSql, plan.SourceSql);
        ProposedChange rewrite = plan.Changes.First(c => c.Kind == ChangeKind.QueryRewrite);
        Assert.Equal(5, rewrite.Line);
        Assert.Contains("AND o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'\n", plan.ApplyEdits());
    }

    [Fact]
    public void LookupStorm_VerdictAndSummaryArePlainAndUseThePlansNumbers()
    {
        PlanStatement statement = Load(SampleLoader.NestedLoopLookupStorm);
        FixPlan plan = FixPlanner.Build(statement);

        Assert.Contains("50,000", plan.Verdict);
        Assert.Equal(
            "This query reads 50,000 orders to return one year of them. "
            + "Filter the date in a way the index can use and add one covering index.",
            plan.Verdict);

        Assert.StartsWith("One cause explains ", plan.Summary);
        Assert.Contains($"of the {statement.Findings.Count} findings", plan.Summary);
        Assert.Contains("4.21 s", plan.Summary);

        foreach (string? jargon in new[] { "tempdb", "key lookup", "sargable", "cardinality" })
        {
            Assert.DoesNotContain(jargon, plan.Verdict, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(jargon, plan.Summary, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void LookupStorm_EstimateIsTimeBasedAndConservative()
    {
        FixPlan plan = FixPlanner.Build(Load(SampleLoader.NestedLoopLookupStorm));

        EstimatedOutcome estimate = Assert.IsType<EstimatedOutcome>(plan.Estimate);
        Assert.True(estimate.IsTime);
        Assert.Equal(4206, estimate.Before);
        Assert.InRange(estimate.After, 0, estimate.Before - 1);

        // 3.1 s of lock waiting is not the plan's to give back.
        Assert.True(estimate.After >= 3104, $"After was {estimate.After}");
        Assert.Equal(100_000, estimate.RowsReadBefore);
        Assert.Equal(50_000, estimate.RowsReadAfter);
    }

    [Theory]
    [InlineData(SampleLoader.OrdersActual)]
    [InlineData(SampleLoader.OrdersEstimated)]
    public void OtherSamples_ProduceSanePlans(string sample)
    {
        PlanStatement statement = Load(sample);
        FixPlan plan = FixPlanner.Build(statement);
        output.WriteLine(Dump(plan));

        Assert.Equal(statement.Summary.StatementText, plan.SourceSql);
        Assert.False(string.IsNullOrWhiteSpace(plan.Verdict));
        Assert.False(string.IsNullOrWhiteSpace(plan.Summary));
        Assert.InRange(plan.Causes.Sum(c => c.Share), 0, 1.0000001);
        // Restating findings (cost-model divergence, fat inner side, index merge) are explained but not listed.
        Assert.InRange(plan.Causes.Sum(c => 1 + c.Symptoms.Count), 0, statement.Findings.Count);
        Assert.Equal(plan.SourceSql, plan.ApplyEdits()); // nothing non-sargable in these queries
        Assert.All(plan.Changes, c => Assert.False(string.IsNullOrWhiteSpace(c.Explanation)));
        if (plan.Estimate is { } estimate)
        {
            Assert.InRange(estimate.After, 0, estimate.Before);
        }
    }

    [Fact]
    public void NoFindings_ReturnsEmptyWithSourceSql()
    {
        PlanStatement statement = new()
        {
            Summary = new PlanSummary { StatementText = "SELECT 1;", TotalSubtreeCost = 0.01 },
            Root = new PlanNode { PhysicalOp = "Constant Scan", EstimatedRows = 1, EstimatedSubtreeCost = 0.01 },
        };

        FixPlan plan = FixPlanner.Build(statement);

        Assert.Equal(FixPlan.Empty.Verdict, plan.Verdict);
        Assert.Equal("SELECT 1;", plan.SourceSql);
        Assert.False(plan.HasChanges);
    }

    /// <summary>A readable rendering of a plan, for test output and review.</summary>
    internal static string Dump(FixPlan plan)
    {
        StringBuilder sb = new();
        sb.AppendLine("Verdict: " + plan.Verdict);
        sb.AppendLine("Summary: " + plan.Summary);
        foreach (RootCause cause in plan.Causes)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Cause [{cause.Severity}] {cause.Share:P1} — {cause.PlainTitle}  ({cause.TechnicalTitle})");
            foreach (Symptom symptom in cause.Symptoms)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    symptom {symptom.Share:P1} — {symptom.Finding.RuleId}: {symptom.PlainTitle}");
            }

            sb.AppendLine("    changes: " + string.Join(", ", cause.Changes.Select(c => c.Title)));
        }

        foreach (ProposedChange change in plan.Changes)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Change: {change.Title} [{change.Kind}, {change.Safety}] line {change.Line?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
            foreach (SqlEdit edit in change.Edits)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    edit @{edit.Start}+{edit.Length}: \"{plan.SourceSql.Substring(edit.Start, edit.Length)}\" -> \"{edit.Replacement}\"");
            }

            if (change.Script is not null)
            {
                sb.AppendLine("    script:");
                foreach (string line in change.Script.Split(Environment.NewLine))
                {
                    sb.AppendLine("      " + line);
                }
            }

            sb.AppendLine("    why: " + change.Explanation);
            sb.AppendLine("    caveat: " + (change.Caveat ?? "-"));
            sb.AppendLine("    resolves: " + string.Join(", ", change.Resolves));
        }

        if (plan.Estimate is { } e)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"Estimate: {e.Before:0.##} -> {e.After:0.##} ({(e.IsTime ? "ms" : "cost")}); rows read {e.RowsReadBefore?.ToString("N0", CultureInfo.InvariantCulture) ?? "-"} -> {e.RowsReadAfter?.ToString("N0", CultureInfo.InvariantCulture) ?? "-"}");
        }

        return sb.ToString();
    }
}
