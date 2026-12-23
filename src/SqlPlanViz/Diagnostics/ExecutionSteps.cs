using System.Text.RegularExpressions;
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

/// <summary>
/// Reads a plan as numbered plain steps in execution order.
///
/// A plan is drawn root-first, but the work happens leaves-first: rows are found before they
/// are joined, joined before they are sorted. So the steps are a post-order walk — children
/// before their parent, the outer (first) child before the inner one — which is the order a
/// person would describe the work in, even though a pipelined plan really interleaves them.
/// </summary>
public static class ExecutionSteps
{
    /// <summary>
    /// Findings about the statement as a whole that name the root only as an anchor. Flagging
    /// the root operator for them would point at a step that did nothing wrong.
    /// </summary>
    private static readonly HashSet<string> StatementLevelRules = ["wait-dominated", "optimizer-gave-up"];

    public static IReadOnlyList<ExecutionStep> Build(PlanStatement statement, string? sql = null, SqlParserVersion? parserVersion = null)
    {
        sql ??= statement.Summary.StatementText;
        SqlAstIndex? index = string.IsNullOrWhiteSpace(sql) ? null : SqlAstIndex.Build(sql, parserVersion);

        bool measured = statement.HasRuntimeStats;
        double? elapsed = PlainLanguage.Elapsed(statement);
        double totalCost = statement.Summary.TotalSubtreeCost > 0
            ? statement.Summary.TotalSubtreeCost
            : statement.Root.EstimatedSubtreeCost;

        ILookup<PlanNode, PlanFinding> findingsByNode = statement.Findings
            .Where(f => !StatementLevelRules.Contains(f.RuleId))
            .SelectMany(f => f.Nodes.Select(n => (Node: n, Finding: f)))
            .ToLookup(p => p.Node, p => p.Finding);

        string? orderBy = statement.AllNodes.Count(n => n.PhysicalOp == "Sort") == 1 ? TrailingOrderBy(sql) : null;

        HashSet<PlanNode> rangeRoots = RangeSubtrees(statement.Root);
        HashSet<PlanNode> folded = rangeRoots.SelectMany(r => Flatten(r).Where(n => !ReferenceEquals(n, r))).ToHashSet();

        List<ExecutionStep> steps = new();
        foreach (PlanNode node in PostOrder(statement.Root))
        {
            if (folded.Contains(node))
            {
                continue;
            }

            if (rangeRoots.Contains(node))
            {
                steps.Add(RangeStep(node, steps.Count + 1, measured, elapsed, totalCost, sql, index));
                continue;
            }

            string sentence = PlainLanguage.NodeSentence(node, sql);
            if (orderBy is not null && node.PhysicalOp == "Sort" && sentence == "Sort the rows")
            {
                sentence += $" by {orderBy}";
            }

            double? timeMs = measured ? node.SelfTimeMs : null;
            double share = 0;
            if (measured && timeMs is double self && elapsed is double total && total > 0)
            {
                share = Math.Clamp(self / total, 0, 1);
            }
            else if (!measured && totalCost > 0)
            {
                share = Math.Clamp(node.EstimatedOperatorCost / totalCost, 0, 1);
            }

            List<PlanFinding> findings = findingsByNode[node].ToList();
            string? note = ProblemNote(node, findings, statement);

            steps.Add(new ExecutionStep
            {
                Number = steps.Count + 1,
                Node = node,
                Sentence = sentence,
                Technical = PlainLanguage.NodeTechnical(node),
                TimeMs = timeMs,
                Share = share,
                IsProblem = findings.Count > 0 || node.HasBadEstimate || node.Warnings.Count > 0,
                ProblemNote = note,
                Line = LineOf(sql, node, index),
            });
        }

        return steps;
    }

    /// <summary>The operators SQL Server uses to work out a seek range at run time.</summary>
    private static readonly HashSet<string> RangeOperators = new(StringComparer.Ordinal)
    {
        "Constant Scan", "Compute Scalar", "Concatenation", "Merge Interval", "Sort", "Top N Sort",
    };

    /// <summary>
    /// The outer side of a Nested Loops that is nothing but constants being combined into seek
    /// ranges (a "dynamic seek"). Read operator by operator it is four or five zero-cost steps
    /// that mean nothing to anyone; read as one step it says what it is for.
    /// </summary>
    private static HashSet<PlanNode> RangeSubtrees(PlanNode root)
    {
        HashSet<PlanNode> roots = new();
        Visit(root);
        return roots;

        void Visit(PlanNode node)
        {
            if (node.PhysicalOp == "Nested Loops" && node.Children.Count == 2
                && node.Children[0] is { Children.Count: > 0 } outer
                && IsRangeOnly(outer)
                && Flatten(outer).Any(n => n.PhysicalOp == "Constant Scan"))
            {
                roots.Add(outer);
            }

            foreach (PlanNode child in node.Children)
            {
                Visit(child);
            }
        }

        static bool IsRangeOnly(PlanNode node) => RangeOperators.Contains(node.PhysicalOp) && node.Children.All(IsRangeOnly);
    }

    private static IEnumerable<PlanNode> Flatten(PlanNode node) => PostOrder(node);

    private static ExecutionStep RangeStep(PlanNode root, int number, bool measured, double? elapsed, double totalCost, string? sql, SqlAstIndex? index)
    {
        List<PlanNode> nodes = Flatten(root).ToList();
        double? time = measured ? nodes.Sum(n => n.SelfTimeMs ?? 0) : (double?)null;
        double share = measured && elapsed is > 0
            ? Math.Clamp((time ?? 0) / elapsed.Value, 0, 1)
            : totalCost > 0 ? Math.Clamp(nodes.Sum(n => n.EstimatedOperatorCost) / totalCost, 0, 1) : 0;

        return new ExecutionStep
        {
            Number = number,
            Node = root,
            Sentence = "Work out the range of values to search for",
            Technical = string.Join(", ", nodes.Select(n => n.PhysicalOp).Distinct()) + " (seek range)",
            TimeMs = time,
            Share = share,
            Line = LineOf(sql, root, index),
        };
    }

    private static IEnumerable<PlanNode> PostOrder(PlanNode node)
    {
        foreach (PlanNode child in node.Children)
        {
            foreach (PlanNode n in PostOrder(child))
            {
                yield return n;
            }
        }

        yield return node;
    }

    /// <summary>
    /// The single most useful thing to say about what went wrong here, most concrete first:
    /// a spill's memory numbers, a lookup's trip count, then a row-count miss.
    /// </summary>
    private static string? ProblemNote(PlanNode node, IReadOnlyList<PlanFinding> findings, PlanStatement statement)
    {
        if (PlainLanguage.SpillNote(node, statement) is { } spill)
        {
            return spill;
        }

        if (findings.Any(f => f.RuleId == "key-lookup-storm"))
        {
            return $"{PlainLanguage.Count(node.ActualExecutions ?? node.EstimatedExecutions)} separate lookups";
        }

        if (PlainLanguage.EstimateNote(node) is { } estimate)
        {
            return estimate;
        }

        PlanFinding? preferred = findings.FirstOrDefault(f => f.RuleId != "cost-model-divergence") ?? findings.FirstOrDefault();
        if (preferred is not null)
        {
            return PlainLanguage.Title(preferred);
        }

        PlanWarning? warning = node.Warnings.OrderByDescending(w => w.Severity).FirstOrDefault();
        return warning?.Type switch
        {
            null => null,
            "PlanAffectingConvert" => "Converts a value to a different type before comparing",
            "NoJoinPredicate" => "Pairs every row with every other row",
            "ColumnsWithNoStatistics" => "SQL Server has no row counts for some columns here",
            "MemoryGrantWarning" => "Was given the wrong amount of memory",
            _ => warning.DisplayName,
        };
    }

    private static int? LineOf(string? sql, PlanNode node, SqlAstIndex? index)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return null;
        }

        SqlTextSpan? span = SqlNodeMapper.Map(sql, node, index);
        if (span is null || span.Confidence < SqlNodeMapper.MinimumUsefulConfidence || span.Start < 0 || span.Start > sql.Length)
        {
            return null;
        }

        int line = 1;
        for (int i = 0; i < span.Start; i++)
        {
            if (sql[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    /// <summary>
    /// The statement's final ORDER BY list, when there is exactly one sort to pin it to. Showplan
    /// does carry OrderBy columns, but the model doesn't, and the user's own words read better.
    /// </summary>
    private static string? TrailingOrderBy(string? sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return null;
        }

        MatchCollection matches = Regex.Matches(sql, @"\bORDER\s+BY\s+", RegexOptions.IgnoreCase);
        if (matches.Count == 0)
        {
            return null;
        }

        Match last = matches[^1];
        string rest = sql[(last.Index + last.Length)..];
        Match end = Regex.Match(rest, @";|\bOPTION\b|\bOFFSET\b|\bFOR\s+(?:XML|JSON)\b", RegexOptions.IgnoreCase);
        string list = end.Success ? rest[..end.Index] : rest;

        // Inside a subquery or OVER(): not the statement's own order.
        if (list.Contains(')'))
        {
            return null;
        }

        list = Regex.Replace(list, @"\s+", " ").Trim();
        return list.Length is > 0 and <= 80 ? list : null;
    }
}
