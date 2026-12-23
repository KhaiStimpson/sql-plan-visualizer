using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

public class OutcomeComparisonTests
{
    private static PlanStatement Load(string sample) =>
        ShowplanParser.Parse(SampleLoader.Load(sample)).Statements[0];

    /// <summary>A one-operator plan: a seek with the given cost, and runtime stats when <paramref name="elapsedMs"/> is set.</summary>
    private static PlanStatement Simple(double cost, double? elapsedMs = null, double rows = 100) => new()
    {
        Summary = new PlanSummary { TotalSubtreeCost = cost, QueryElapsedMs = elapsedMs, StatementText = "SELECT 1" },
        Root = new PlanNode
        {
            PhysicalOp = "Clustered Index Seek",
            LogicalOp = "Clustered Index Seek",
            ObjectName = "dbo.Orders.PK_Orders",
            ObjectTable = "Orders",
            EstimatedRows = rows,
            ActualRows = elapsedMs is null ? null : rows,
            ActualElapsedMs = elapsedMs,
            EstimatedSubtreeCost = cost,
            EstimatedOperatorCost = cost,
        },
    };

    [Fact]
    public void Null_on_either_side_gives_no_card()
    {
        PlanStatement plan = Load(SampleLoader.NestedLoopLookupStorm);
        Assert.Null(OutcomeComparison.Compare(null, plan));
        Assert.Null(OutcomeComparison.Compare(plan, null));
    }

    [Fact]
    public void Same_plan_twice_is_no_change_everywhere()
    {
        PlanStatement plan = Load(SampleLoader.NestedLoopLookupStorm);
        OutcomeComparison result = OutcomeComparison.Compare(plan, Load(SampleLoader.NestedLoopLookupStorm))!;

        Assert.True(result.IsMeasured);
        Assert.Equal(OutcomeDirection.Same, result.Direction);
        Assert.All(result.Metrics, m => Assert.Equal(OutcomeDirection.Same, m.Direction));
        Assert.All(result.Metrics, m => Assert.Equal("no change", m.Change));
        Assert.Equal(["Time", "Rows read", "Disk spills", "Findings", "Memory"], result.Metrics.Select(m => m.Label));
        Assert.StartsWith("Measured: no real change", result.Verdict);
    }

    [Fact]
    public void Lookup_storm_to_orders_actual_is_measured_and_faster()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Load(SampleLoader.NestedLoopLookupStorm), Load(SampleLoader.OrdersActual))!;

        Assert.True(result.IsMeasured);
        Assert.Equal(OutcomeDirection.Better, result.Direction);

        OutcomeMetric time = result.Metrics.Single(m => m.Label == "Time");
        Assert.Equal("4.21 s", time.Before);
        Assert.Equal("1.89 s", time.After);
        Assert.Equal("2.2× faster", time.Change);

        Assert.Equal(OutcomeDirection.Worse, result.Metrics.Single(m => m.Label == "Rows read").Direction);
        Assert.Equal(OutcomeDirection.Better, result.Metrics.Single(m => m.Label == "Findings").Direction);
        Assert.StartsWith("Measured: 2.2× faster", result.Verdict);
    }

    [Fact]
    public void Reverse_direction_is_worse_and_says_revert()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Load(SampleLoader.OrdersActual), Load(SampleLoader.NestedLoopLookupStorm))!;

        Assert.Equal(OutcomeDirection.Worse, result.Direction);
        Assert.StartsWith("Worse:", result.Verdict);
        Assert.EndsWith("Revert to go back.", result.Verdict);
    }

    [Fact]
    public void Actual_against_estimated_is_not_measured_and_uses_cost()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Load(SampleLoader.NestedLoopLookupStorm), Load(SampleLoader.OrdersEstimated))!;

        Assert.False(result.IsMeasured);
        Assert.Equal("Estimated cost", result.Metrics[0].Label);
        Assert.DoesNotContain(result.Metrics, m => m.Label is "Time" or "Disk spills" or "Memory");
        Assert.StartsWith("Estimated: cost down", result.Verdict);
        Assert.EndsWith("Run it for real to measure.", result.Verdict);
    }

    [Fact]
    public void Big_measured_win_reads_as_a_multiple_and_counts_cleared_findings()
    {
        PlanStatement before = Load(SampleLoader.NestedLoopLookupStorm);
        PlanStatement after = Simple(cost: 0.01, elapsedMs: 30);

        OutcomeComparison result = OutcomeComparison.Compare(before, after)!;

        Assert.Equal("140× faster", result.Metrics[0].Change);
        Assert.Equal($"Measured: 140× faster, and all {before.Findings.Count} findings cleared.", result.Verdict);
        Assert.Equal("fixed", result.Metrics.Single(m => m.Label == "Findings").Change);
        OutcomeMetric spills = result.Metrics.Single(m => m.Label == "Disk spills");
        Assert.Equal("None", spills.After);
        Assert.Equal("fixed", spills.Change);
    }

    [Fact]
    public void Estimated_cost_up_is_worse_with_a_percentage()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Simple(10), Simple(11.2))!;

        Assert.False(result.IsMeasured);
        Assert.Equal(OutcomeDirection.Worse, result.Direction);
        Assert.Equal("+12%", result.Metrics[0].Change);
        Assert.Equal("Worse: estimated cost up 12%. Revert to go back.", result.Verdict);
    }

    [Fact]
    public void Estimated_cost_down_is_better_with_a_percentage()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Simple(10), Simple(1.3))!;

        Assert.Equal(OutcomeDirection.Better, result.Direction);
        Assert.Equal("−87%", result.Metrics[0].Change);
        Assert.Equal("Estimated: cost down 87%. Run it for real to measure.", result.Verdict);
    }

    [Fact]
    public void Tiny_differences_are_no_change()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Simple(10, 1000), Simple(10.05, 1010))!;

        Assert.True(result.IsMeasured);
        Assert.Equal(OutcomeDirection.Same, result.Direction);
        Assert.Equal("no change", result.Metrics[0].Change);
    }

    [Fact]
    public void Rows_read_counts_only_data_access_operators()
    {
        OutcomeComparison result = OutcomeComparison.Compare(Load(SampleLoader.NestedLoopLookupStorm), Load(SampleLoader.NestedLoopLookupStorm))!;

        // Index Seek 50,000 + Key Lookup 50,000; the join and sort above them read nothing new.
        Assert.Equal("100k", result.Metrics.Single(m => m.Label == "Rows read").Before);
    }
}
