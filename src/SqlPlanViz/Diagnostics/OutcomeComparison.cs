using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

public enum OutcomeDirection
{
    Better,
    Worse,
    Same,
}

/// <summary>One before/after figure on the result card: "Time 4.21 s → 0.03 s, 140× faster".</summary>
public sealed record OutcomeMetric(string Label, string Before, string After, string Change, OutcomeDirection Direction);

/// <summary>
/// The result card shown after a change is applied and re-planned: time (or cost), rows read,
/// spills and findings, measured only when both plans carry runtime stats.
/// </summary>
public sealed record OutcomeComparison
{
    /// <summary>True only when both plans are actual plans.</summary>
    public required bool IsMeasured { get; init; }

    /// <summary>Plain verdict, e.g. "140× faster, measured." or "Estimated cost went up 12%."</summary>
    public required string Verdict { get; init; }

    public required OutcomeDirection Direction { get; init; }

    public IReadOnlyList<OutcomeMetric> Metrics { get; init; } = [];

    public static OutcomeComparison? Compare(PlanStatement? before, PlanStatement? after) => null;
}
