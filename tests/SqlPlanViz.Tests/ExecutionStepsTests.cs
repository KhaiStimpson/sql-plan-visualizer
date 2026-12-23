using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

public class ExecutionStepsTests
{
    private static PlanStatement Load(string sample) =>
        ShowplanParser.Parse(SampleLoader.Load(sample)).Statements[0];

    [Fact]
    public void Lookup_storm_reads_leaves_first_in_four_numbered_steps()
    {
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(Load(SampleLoader.NestedLoopLookupStorm));

        Assert.Equal([1, 2, 3, 4], steps.Select(s => s.Number));
        Assert.Equal(["Index Seek", "Key Lookup", "Nested Loops", "Sort"], steps.Select(s => s.Node.PhysicalOp));
    }

    [Fact]
    public void Lookup_storm_sentences_are_plain_and_specific()
    {
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(Load(SampleLoader.NestedLoopLookupStorm));

        Assert.Equal("Find the Orders rows where CustomerId = @CustomerId, keeping only YEAR(o.OrderDate) = 2024", steps[0].Sentence);
        Assert.Equal("Go back to Orders for OrderDate and Total, once per row", steps[1].Sentence);
        Assert.Equal("Pair each order with its looked-up columns", steps[2].Sentence);
        Assert.Equal("Sort the rows by o.OrderDate DESC", steps[3].Sentence);

        Assert.Equal("Index Seek on IX_Orders_CustomerId", steps[0].Technical);
        Assert.Equal("Key Lookup on PK_Orders", steps[1].Technical);
    }

    [Fact]
    public void Lookup_storm_flags_every_step_with_a_plain_note()
    {
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(Load(SampleLoader.NestedLoopLookupStorm));

        Assert.All(steps, s => Assert.True(s.IsProblem));
        Assert.Equal("Expected 5 rows, got 50,000", steps[0].ProblemNote);
        Assert.Equal("50,000 separate lookups", steps[1].ProblemNote);
        Assert.Equal("Needed 9 MB of memory, was given 2 MB, wrote the rest to disk", steps[3].ProblemNote);
    }

    [Fact]
    public void Lookup_storm_times_and_shares_come_from_self_time()
    {
        PlanStatement statement = Load(SampleLoader.NestedLoopLookupStorm);
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(statement);

        Assert.Equal(640, steps[0].TimeMs);
        Assert.Equal(3460, steps[1].TimeMs);
        Assert.All(steps, s => Assert.InRange(s.Share, 0, 1));
        Assert.Equal(3460 / statement.Summary.QueryElapsedMs!.Value, steps[1].Share, 3);
        Assert.Equal("Key Lookup", steps.MaxBy(s => s.Share)!.Node.PhysicalOp);
    }

    [Fact]
    public void Lookup_storm_table_reads_map_to_the_from_line()
    {
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(Load(SampleLoader.NestedLoopLookupStorm));

        // FROM dbo.Orders AS o is line 2; the mapper isn't confident about the join or the sort.
        Assert.Equal(2, steps[0].Line);
        Assert.Equal(2, steps[1].Line);
        Assert.All(steps.Where(s => s.Line is not null), s => Assert.InRange(s.Line!.Value, 1, 5));
    }

    [Fact]
    public void No_sql_text_means_no_lines()
    {
        PlanStatement statement = Load(SampleLoader.NestedLoopLookupStorm);
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(statement, sql: string.Empty);

        Assert.All(steps, s => Assert.Null(s.Line));
    }

    [Fact]
    public void Estimated_plan_shares_come_from_cost_and_have_no_time()
    {
        PlanStatement statement = Load(SampleLoader.OrdersEstimated);
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(statement);

        Assert.Equal(statement.AllNodes.Count, steps.Count);
        Assert.All(steps, s => Assert.Null(s.TimeMs));
        Assert.Equal("Clustered Index Scan", steps.MaxBy(s => s.Share)!.Node.PhysicalOp);
        Assert.InRange(steps.Sum(s => s.Share), 0.95, 1.05);
    }

    [Fact]
    public void Orders_actual_steps_cover_scan_hash_sort_and_gather()
    {
        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(Load(SampleLoader.OrdersActual));

        Assert.Equal("Parallelism", steps[^1].Node.PhysicalOp);
        Assert.Equal("Gather the rows from all parallel workers into one stream", steps[^1].Sentence);
        Assert.Contains(steps, s => s.Sentence == "Read every row of Orders, keeping only o.OrderDate >= '2024-01-01'");
        Assert.Contains(steps, s => s.Sentence.StartsWith("Match the Customers rows with the Orders rows", StringComparison.Ordinal));
        Assert.Contains(steps, s => s.Sentence == "Sort the rows by o.Total DESC");
    }

    [Fact]
    public void Post_order_puts_outer_child_before_inner()
    {
        static PlanNode Leaf(string table) => new() { PhysicalOp = "Clustered Index Scan", ObjectTable = table, ObjectName = $"dbo.{table}.PK" };
        PlanNode join = new()
        {
            PhysicalOp = "Hash Match",
            LogicalOp = "Inner Join",
            Children = [Leaf("Customers"), Leaf("Orders")],
        };
        PlanStatement statement = new()
        {
            Summary = new PlanSummary { TotalSubtreeCost = 1 },
            Root = new PlanNode { PhysicalOp = "Stream Aggregate", LogicalOp = "Aggregate", Children = [join] },
        };

        IReadOnlyList<ExecutionStep> steps = ExecutionSteps.Build(statement, sql: string.Empty);

        Assert.Equal(["Customers", "Orders", null, null], steps.Select(s => s.Node.ObjectTable));
        Assert.Equal("Read every row of Customers", steps[0].Sentence);
        Assert.Equal("Match the Customers rows with the Orders rows using a lookup table in memory", steps[2].Sentence);
        Assert.Equal("Add up the rows for each group", steps[3].Sentence);
        Assert.All(steps, s => Assert.False(s.IsProblem));
    }
}
