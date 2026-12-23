using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlPlanViz.Editing;
using SqlPlanViz.Model;
using static SqlPlanViz.Diagnostics.FixPlanner;

namespace SqlPlanViz.Diagnostics;

/// <summary>An ORDER BY item that sorts by a plain column.</summary>
internal sealed record OrderItem(ColumnRef Column, bool Descending);

/// <summary>
/// What the planner needs from the SQL text beyond the rewrites: the ORDER BY columns (an index
/// keyed the same way removes the sort) and the columns compared for equality with a value
/// (the leading keys of an index when the plan doesn't name them). Empty when it doesn't parse.
/// </summary>
internal sealed class SqlFacts
{
    public IReadOnlyList<OrderItem> OrderBy { get; private init; } = [];

    public IReadOnlyList<ColumnRef> Equalities { get; private init; } = [];

    public static SqlFacts Read(string sql, SqlParserVersion? parserVersion)
    {
        TSqlFragment? fragment = TSqlParserFactory.TryParse(sql, out _, parserVersion);
        if (fragment is null)
        {
            return new SqlFacts();
        }

        Visitor visitor = new();
        fragment.Accept(visitor);
        return new SqlFacts { OrderBy = visitor.OrderBy, Equalities = visitor.Equalities };
    }

    private static ColumnRef Ref(ColumnReferenceExpression column)
    {
        IList<Identifier> parts = column.MultiPartIdentifier?.Identifiers ?? [];
        return parts.Count switch
        {
            0 => new ColumnRef(string.Empty, string.Empty),
            1 => new ColumnRef(string.Empty, parts[0].Value),
            _ => new ColumnRef(parts[^2].Value, parts[^1].Value),
        };
    }

    private sealed class Visitor : TSqlFragmentVisitor
    {
        public List<OrderItem> OrderBy { get; } = [];

        public List<ColumnRef> Equalities { get; } = [];

        public override void Visit(OrderByClause node)
        {
            foreach (ExpressionWithSortOrder? item in node.OrderByElements)
            {
                if (item.Expression is ColumnReferenceExpression column)
                {
                    OrderBy.Add(new OrderItem(Ref(column), item.SortOrder == SortOrder.Descending));
                }
            }
        }

        public override void Visit(BooleanComparisonExpression node)
        {
            if (node.ComparisonType != BooleanComparisonType.Equals)
            {
                return;
            }

            if (node.FirstExpression is ColumnReferenceExpression left && IsValue(node.SecondExpression))
            {
                Equalities.Add(Ref(left));
            }
            else if (node.SecondExpression is ColumnReferenceExpression right && IsValue(node.FirstExpression))
            {
                Equalities.Add(Ref(right));
            }
        }

        private static bool IsValue(ScalarExpression expression) => expression is Literal or VariableReference;
    }
}

/// <summary>
/// The plain sentences of a <see cref="FixPlan"/>: the verdict, the summary and each cause's
/// headline. Written from the query's point of view with the plan's own numbers, one template
/// per kind of primary finding, and deliberately without engine vocabulary — no "tempdb",
/// "key lookup", "sargable" or "cardinality" — since Technical mode keeps the engine's words.
/// </summary>
internal static class Narrative
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static (string Verdict, string Summary) Write(
        FixPlan plan, List<FindingGroup> groups, List<PlannedChange> changes, PlanFacts facts, int findingCount)
    {
        FindingGroup? top = groups.FirstOrDefault(g => !g.Informational);
        if (top is null)
        {
            return InformationalOnly(groups[0], facts);
        }

        Details details = Details.Of(top, facts);
        List<PlannedChange> topChanges = changes.Where(c => c.Groups.Contains(top)).ToList();
        string verdict = VerdictLead(top, details, facts) + " " + Actions(topChanges.Count > 0 ? topChanges : changes);

        int causeCount = groups.Count(g => !g.Informational);
        int explained = top.Findings.Count;
        string lead = causeCount == 1
            ? explained == findingCount
                ? $"One cause explains all {findingCount} findings: "
                : $"One cause explains {explained} of the {findingCount} findings: "
            : $"{causeCount} causes explain the {findingCount} findings; the biggest: ";
        string summary = lead + Clause(top, details, facts) + ".";

        if (top.Share > 0)
        {
            string percent = Math.Round(top.Share * 100).ToString("0", Invariant) + "%";
            summary += facts.TotalTime is double total
                ? $" That is {percent} of the {Time(total)}."
                : $" That is {percent} of the plan's estimated cost.";
        }

        return (verdict, summary);
    }

    public static string CauseTitle(FindingGroup group, PlanFacts facts)
    {
        Details details = Details.Of(group, facts);
        return group.Primary.RuleId switch
        {
            "non-sargable-predicate" => Capitalise(details.Subject) + " can't use an index",
            "key-lookup-storm" => "Every matching row is fetched a second time",
            "fat-inner-side-loop" => "A loop repeats work for every row",
            "residual-predicate-scan" => "Rows are read and then thrown away",
            "implicit-conversion" => "A type mismatch hides the index",
            "stale-statistics" => "The statistics are out of date",
            "estimate-blowup-origin" => "The row estimate is wrong",
            "parameter-sniffing" => "The plan was built for a different value",
            "spill-to-tempdb" => $"The {details.SpillOperator} ran out of memory",
            "missing-index-merge" => "An index is missing",
            "wait-dominated" => "Most of the time was spent waiting",
            "optimizer-gave-up" => "The engine stopped planning early",
            "parallelism-skew" => "One thread did most of the work",
            "scalar-udf" => "A function runs once for every row",
            _ => PlainLanguage.Title(group.Primary),
        };
    }

    private static string VerdictLead(FindingGroup group, Details d, PlanFacts facts)
    {
        string reads = facts.IsEstimated ? "is expected to read" : "reads";
        return group.Primary.RuleId switch
        {
            "non-sargable-predicate" when d.Rows > 0 => $"This query {reads} {Count(d.Rows)} {d.Noun} to return {d.Target}.",
            "non-sargable-predicate" => $"In this query, {d.Subject} can't use an index.",
            "key-lookup-storm" => $"This query goes back to the table {Count(d.Executions)} times for columns its index doesn't have.",
            "fat-inner-side-loop" => $"This query repeats the same work {Count(d.Executions)} times, once for every row.",
            "residual-predicate-scan" when d.Rows > 0 => $"This query {reads} {Count(d.Rows)} {d.Noun} and throws most of them away.",
            "implicit-conversion" when d.Rows > 0 => $"A type mismatch makes this query read {Count(d.Rows)} {d.Noun} the slow way.",
            "implicit-conversion" => "A type mismatch stops this query using its index directly.",
            "stale-statistics" or "estimate-blowup-origin" when d.Estimated is double est && d.Actual is double actual =>
                $"This query was planned for {Count(est)} rows but got {Count(actual)}.",
            "parameter-sniffing" => "This plan was built for a different parameter value than the one it ran with.",
            "spill-to-tempdb" => $"The {d.SpillOperator} ran out of memory and had to work on disk.",
            "missing-index-merge" => "An index would let this query find its rows directly.",
            _ => PlainLanguage.Title(group.Primary).TrimEnd('.') + ".",
        };
    }

    private static string Clause(FindingGroup group, Details d, PlanFacts facts) => group.Primary.RuleId switch
    {
        "non-sargable-predicate" => $"{d.Subject} can't use an index, so "
                                    + (d.Rows > 0 ? $"all {Count(d.Rows)} {d.Noun}{d.OtherFilters} are " : "every row is ")
                                    + JoinAnd(d.Verbs),
        "key-lookup-storm" => $"the index it uses doesn't hold every column it needs, so each of {Count(d.Executions)} rows is fetched a second time",
        "fat-inner-side-loop" => $"a loop repeats its work once for each of {Count(d.Executions)} rows",
        "residual-predicate-scan" => "rows are read and then thrown away instead of being found directly",
        "implicit-conversion" => "the value's type doesn't match the column's, so the index can't be used directly",
        "stale-statistics" when d.Estimated is double est && d.Actual is double actual =>
            $"the statistics are out of date, so the plan was built for {Count(est)} rows and got {Count(actual)}",
        "estimate-blowup-origin" when d.Estimated is double est && d.Actual is double actual =>
            $"the plan was built for {Count(est)} rows and got {Count(actual)}",
        "parameter-sniffing" => "the plan was built for a different parameter value than the one it ran with",
        "spill-to-tempdb" => $"the {d.SpillOperator} ran out of memory and worked on disk",
        "missing-index-merge" => "the table is missing an index this query wants",
        _ => PlainLanguage.Title(group.Primary).TrimEnd('.'),
    };

    /// <summary>The first two changes for this cause, as one imperative sentence.</summary>
    private static string Actions(List<PlannedChange> changes)
    {
        List<string> phrases = changes
            .OrderBy(c => c.Change.Kind == ChangeKind.Hint)
            .Take(2)
            .Select(c => c.Change.Kind switch
            {
                ChangeKind.QueryRewrite => c.Change.Title.Contains("date", StringComparison.Ordinal)
                    ? "filter the date in a way the index can use"
                    : "rewrite the filter so an index can use it",
                ChangeKind.Index when c.Covering => c.Count == 1 ? "add one covering index" : $"add {c.Count} covering indexes",
                ChangeKind.Index => c.Count == 1 ? "add one index" : $"add {c.Count} indexes",
                ChangeKind.Statistics => "refresh the statistics",
                ChangeKind.Hint => "as a last resort, " + char.ToLowerInvariant(c.Change.Title[0]) + c.Change.Title[1..],
                _ => char.ToLowerInvariant(c.Change.Title[0]) + c.Change.Title[1..],
            })
            .ToList();

        return phrases.Count == 0
            ? "There is no safe change to suggest from the plan alone; start with the first cause below."
            : Capitalise(string.Join(" and ", phrases)) + ".";
    }

    private static (string Verdict, string Summary) InformationalOnly(FindingGroup group, PlanFacts facts)
    {
        if (group.Primary.RuleId == "wait-dominated" && facts.TotalTime is double total)
        {
            double waited = facts.Statement.Summary.Waits.Sum(w => w.WaitTimeMs);
            return ("Most of this query's time was spent waiting on other work, not running. Changing the query won't fix that.",
                $"{Time(waited)} of the {Time(total)} was spent waiting.");
        }

        return (CauseTitle(group, facts) + ".", "Nothing in the plan's shape needs changing.");
    }

    private static string Time(double ms) => ms >= 1000
        ? (ms / 1000).ToString("0.00", Invariant) + " s"
        : ms.ToString("N0", Invariant) + " ms";

    private static string Count(double value) => value.ToString("N0", Invariant);

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string JoinAnd(IReadOnlyList<string> items) => items.Count switch
    {
        0 => string.Empty,
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

    /// <summary>The numbers and nouns a cause's sentences are built from.</summary>
    private sealed record Details(
        double Rows,
        string Noun,
        string Subject,
        string Target,
        string OtherFilters,
        IReadOnlyList<string> Verbs,
        double Executions,
        double? Estimated,
        double? Actual,
        string SpillOperator)
    {
        public static Details Of(FindingGroup group, PlanFacts facts)
        {
            List<PlanNode> access = group.Nodes.Where(PlanFacts.IsDataAccess).ToList();
            PlanNode? driver = access.Where(n => !n.PhysicalOp.Contains("Lookup", StringComparison.Ordinal))
                             .MaxBy(n => n.ActualRows ?? n.EstimatedRowsTotal)
                         ?? access.MaxBy(n => n.ActualRows ?? n.EstimatedRowsTotal);
            double rows = driver is null ? 0 : driver.ActualRows ?? driver.EstimatedRowsTotal;

            SqlRewrite? rewrite = facts.Rewrites
                .Where(r => driver is null || facts.MatchesQualifier(driver, ColumnRef.Parse(r.Column).Qualifier))
                .OrderByDescending(r => r.IsRange)
                .FirstOrDefault();
            string subject = rewrite switch
            {
                { IsRange: true } => "the date filter",
                not null => $"the filter on {rewrite.Column}",
                _ => "a filter",
            };
            string target = rewrite?.Kind switch
            {
                SqlRewriter.YearKind or SqlRewriter.DatePartKind => "one year of them",
                SqlRewriter.CastDateKind or SqlRewriter.ConvertDateKind => "one day of them",
                _ => "only some of them",
            };

            int others = driver is null ? 0 : facts.Sql.Equalities.Count(c => facts.MatchesQualifier(driver, c.Qualifier));
            string otherFilters = others switch
            {
                0 => string.Empty,
                1 => " the other filter matches",
                _ => " the other filters match",
            };

            PlanNode? lookup = group.Findings.FirstOrDefault(f => f.RuleId == "key-lookup-storm")?.Nodes.FirstOrDefault();
            List<string> verbs = new() { lookup is not null ? "fetched one by one" : "read", "checked" };
            if (group.Nodes.Any(n => n.PhysicalOp == "Sort"))
            {
                verbs.Add("sorted");
            }

            PlanFinding? loopFinding = group.Findings.FirstOrDefault(f => f.RuleId is "key-lookup-storm" or "fat-inner-side-loop");
            double executions = lookup?.ActualExecutions
                             ?? (loopFinding?.Nodes.LastOrDefault() is { } inner ? inner.ActualExecutions ?? inner.EstimatedExecutions : 0);

            PlanNode? origin = group.Findings.FirstOrDefault(f => f.RuleId is "estimate-blowup-origin" or "stale-statistics")?.Nodes.FirstOrDefault();
            PlanNode? spill = group.Findings.FirstOrDefault(f => f.RuleId == "spill-to-tempdb")?.Nodes.FirstOrDefault();

            return new Details(
                rows,
                driver is null ? "rows" : NounFor(driver.ObjectTable),
                subject,
                target,
                otherFilters,
                verbs,
                executions,
                origin?.EstimatedRowsTotal,
                origin?.ActualRows,
                spill?.PhysicalOp.ToLowerInvariant() ?? "sort");
        }

        /// <summary>"Orders" → "orders", "OrderLines" → "order lines"; a singular name becomes "rows from X".</summary>
        private static string NounFor(string? table)
        {
            if (string.IsNullOrEmpty(table))
            {
                return "rows";
            }

            string words = Regex.Replace(table, "(?<=[a-z])(?=[A-Z])", " ").Replace('_', ' ').ToLowerInvariant();
            return words.EndsWith('s') ? words : $"rows from {table}";
        }
    }
}
