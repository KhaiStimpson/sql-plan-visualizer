using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>
/// How risky a proposed change is, said as a label the user can act on without reading the
/// caveat: a query rewrite touches nothing but the text in the editor; an index or statistics
/// change writes to the database; a hint is a last resort that can hurt other workloads.
/// </summary>
public enum ChangeSafety
{
    /// <summary>"Safe · query only" — the edit changes only the SQL text.</summary>
    QueryOnly,

    /// <summary>"Changes the database" — DDL or a statistics update.</summary>
    ChangesDatabase,

    /// <summary>"Hint · last resort" — shown only when nothing better exists.</summary>
    LastResort,
}

public enum ChangeKind
{
    /// <summary>Text edits against the SQL the plan was built for.</summary>
    QueryRewrite,

    /// <summary>A CREATE INDEX statement.</summary>
    Index,

    /// <summary>An UPDATE STATISTICS statement.</summary>
    Statistics,

    /// <summary>A query hint appended to the statement.</summary>
    Hint,

    /// <summary>Change a parameter's declared type.</summary>
    Parameter,
}

/// <summary>
/// One exact replacement in the SQL text a <see cref="FixPlan"/> was built from:
/// <paramref name="Start"/> and <paramref name="Length"/> are character offsets into that
/// text. Edits from one plan never overlap.
/// </summary>
public sealed record SqlEdit(int Start, int Length, string Replacement);

/// <summary>A concrete change the user can apply: a diff to their SQL, or a script to run.</summary>
public sealed record ProposedChange
{
    /// <summary>Plain imperative, e.g. "Rewrite the date filter", "Add one index".</summary>
    public required string Title { get; init; }

    public required ChangeKind Kind { get; init; }

    public required ChangeSafety Safety { get; init; }

    /// <summary>For <see cref="ChangeKind.QueryRewrite"/>: the edits to the planner's input SQL.</summary>
    public IReadOnlyList<SqlEdit> Edits { get; init; } = [];

    /// <summary>For index, statistics and hint changes: the script to run or append.</summary>
    public string? Script { get; init; }

    /// <summary>One or two plain sentences: why this works, in the query's terms.</summary>
    public required string Explanation { get; init; }

    /// <summary>The cost of doing it (write overhead, memory pressure), when there is one.</summary>
    public string? Caveat { get; init; }

    /// <summary>1-based first line of the input SQL this change edits, for "line 4".</summary>
    public int? Line { get; init; }

    /// <summary>The <see cref="PlanFinding.RuleId"/>s this change is expected to clear.</summary>
    public IReadOnlyList<string> Resolves { get; init; } = [];
}

/// <summary>A finding shown as a consequence of a <see cref="RootCause"/>, not on its own.</summary>
public sealed record Symptom(PlanFinding Finding, string PlainTitle, double Share);

/// <summary>
/// One underlying problem and everything it explains. Shares across all causes of a plan add
/// up to at most 1, unlike <see cref="PlanFinding.ImpactFraction"/>, where three findings on
/// one hot path can each claim 100%.
/// </summary>
public sealed record RootCause
{
    /// <summary>Plain headline, e.g. "The date filter can't use an index".</summary>
    public required string PlainTitle { get; init; }

    /// <summary>The engine's own words, for Technical mode.</summary>
    public required string TechnicalTitle { get; init; }

    public required FindingSeverity Severity { get; init; }

    /// <summary>0..1 share of the statement's time (or cost on an estimated plan).</summary>
    public required double Share { get; init; }

    /// <summary>The finding that names the cause.</summary>
    public required PlanFinding Primary { get; init; }

    /// <summary>The other findings this cause explains, with their own shares.</summary>
    public IReadOnlyList<Symptom> Symptoms { get; init; } = [];

    public IReadOnlyList<ProposedChange> Changes { get; init; } = [];

    /// <summary>Every operator involved, for "Show in plan".</summary>
    public IReadOnlyList<PlanNode> Nodes { get; init; } = [];
}

/// <summary>A before/after estimate for the Fix view's "What changes" bars.</summary>
public sealed record EstimatedOutcome
{
    /// <summary>Elapsed ms when the plan has runtime stats, otherwise estimated cost.</summary>
    public required double Before { get; init; }

    public required double After { get; init; }

    /// <summary>True when <see cref="Before"/> is elapsed milliseconds; false for cost units.</summary>
    public required bool IsTime { get; init; }

    /// <summary>Rows read by the plan's data-access operators today, when known.</summary>
    public double? RowsReadBefore { get; init; }

    /// <summary>Estimated rows read after the changes, when it can be reasoned about.</summary>
    public double? RowsReadAfter { get; init; }
}

/// <summary>
/// The Fix view's model: a plain verdict, the root causes, and the combined change set that
/// addresses them — built by <see cref="FixPlanner"/> from a statement and the SQL text it
/// should edit.
/// </summary>
public sealed record FixPlan
{
    public static FixPlan Empty { get; } = new()
    {
        Verdict = "Nothing in this plan needs changing.",
        Summary = "No rule found a problem worth fixing.",
        SourceSql = string.Empty,
    };

    /// <summary>No findings, but a check failed, so the plan can't be called clean.</summary>
    public static FixPlan NotFullyChecked { get; } = Empty with
    {
        Verdict = "This plan could not be fully checked.",
        Summary = "The checks that finished found no problem worth fixing.",
    };

    /// <summary>The planner itself failed.</summary>
    public static FixPlan Failed { get; } = Empty with
    {
        Verdict = "Could not work out a fix for this plan.",
        Summary = "Switch to Technical to see what the checks found.",
    };

    /// <summary>One plain sentence: what is wrong and what fixes it.</summary>
    public required string Verdict { get; init; }

    /// <summary>One or two plain sentences of supporting detail.</summary>
    public required string Summary { get; init; }

    /// <summary>The SQL text every <see cref="SqlEdit"/> offset refers to.</summary>
    public required string SourceSql { get; init; }

    /// <summary>Most important first.</summary>
    public IReadOnlyList<RootCause> Causes { get; init; } = [];

    /// <summary>The combined change set, deduplicated, safest first.</summary>
    public IReadOnlyList<ProposedChange> Changes { get; init; } = [];

    public EstimatedOutcome? Estimate { get; init; }

    public bool HasChanges => Changes.Count > 0;

    /// <summary>Applies the given query rewrites (all of them by default) to <see cref="SourceSql"/>.</summary>
    public string ApplyEdits(IEnumerable<ProposedChange>? changes = null)
    {
        List<SqlEdit> edits = (changes ?? Changes)
            .Where(c => c.Kind == ChangeKind.QueryRewrite)
            .SelectMany(c => c.Edits)
            .OrderByDescending(e => e.Start)
            .ToList();

        string text = SourceSql;
        foreach (SqlEdit edit in edits)
        {
            if (edit.Start < 0 || edit.Start + edit.Length > text.Length)
            {
                continue;
            }

            text = text[..edit.Start] + edit.Replacement + text[(edit.Start + edit.Length)..];
        }

        return text;
    }
}
