using SqlPlanViz.Editing;
using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>One operator read as a plain sentence, in the order SQL Server does the work.</summary>
public sealed record ExecutionStep
{
    public required int Number { get; init; }

    public required PlanNode Node { get; init; }

    /// <summary>Plain sentence, e.g. "Find the orders for @CustomerId".</summary>
    public required string Sentence { get; init; }

    /// <summary>Technical line, e.g. "Index Seek on IX_Orders_CustomerId".</summary>
    public required string Technical { get; init; }

    /// <summary>Self time in ms on an actual plan.</summary>
    public double? TimeMs { get; init; }

    /// <summary>0..1 share of the statement's time (or cost).</summary>
    public double Share { get; init; }

    /// <summary>True when a finding is on this operator.</summary>
    public bool IsProblem { get; init; }

    /// <summary>Plain note on what went wrong, e.g. "Expected 5 rows, got 50,000".</summary>
    public string? ProblemNote { get; init; }

    /// <summary>1-based line in the SQL the step most likely came from.</summary>
    public int? Line { get; init; }
}

/// <summary>Reads a plan as numbered plain steps in execution order.</summary>
public static class ExecutionSteps
{
    public static IReadOnlyList<ExecutionStep> Build(PlanStatement statement, string? sql = null, SqlParserVersion? parserVersion = null) => [];
}
