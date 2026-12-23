using System.Globalization;
using System.Text.RegularExpressions;
using SqlPlanViz.Common;
using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>A technical term and its plain explanation, for the glossary tooltips.</summary>
public sealed record GlossaryTerm(string Term, string Plain);

/// <summary>
/// Plain-language versions of every finding and operator, written from the query's point of
/// view with the finding's real numbers ("Expected 5 rows, got 50,000"). Technical mode keeps
/// using <see cref="PlanFinding.Title"/> and <see cref="PlanFinding.Why"/>.
///
/// The rules stay the single source of truth for <em>what</em> is wrong; this class only
/// re-says it. Where a plain sentence needs a number the rule did not keep on the node (a
/// modification count, a parameter name), it is read back out of the technical title rather
/// than re-deriving it, so the two voices can never disagree about the facts.
/// </summary>
public static partial class PlainLanguage
{
    /// <summary>Plain headline for a finding.</summary>
    public static string Title(PlanFinding finding)
    {
        PlanNode? node = finding.Nodes.Count > 0 ? finding.Nodes[0] : null;

        return finding.RuleId switch
        {
            "spill-to-tempdb" when node is not null =>
                $"The {StepNoun(node)} ran out of memory and wrote to disk",

            "key-lookup-storm" when node is not null =>
                $"Went back to the {TableOf(node)} table {Count(node.ActualExecutions ?? node.EstimatedExecutions)} times, once per row",

            "estimate-blowup-origin" when node?.ActualRows is double actual =>
                $"Expected {RowsText(node.EstimatedRowsTotal)}, got {Count(actual)}",

            "non-sargable-predicate" => NonSargableTitle(node),

            "implicit-conversion" => ConversionInvolvesParameter(finding)
                ? "The parameter's type doesn't match the column, so every row is converted"
                : "A value's type doesn't match the column, so every row is converted",

            "stale-statistics" when finding.Title.StartsWith("No statistics", StringComparison.OrdinalIgnoreCase) =>
                $"SQL Server has no row counts for some {TableOf(node)} columns",

            "stale-statistics" => $"SQL Server's row counts for {StatsTable(finding, node)} are out of date",

            "wait-dominated" => "Most of the time was spent waiting, not working",

            "optimizer-gave-up" => "SQL Server stopped looking for a better plan early",

            "parameter-sniffing" => ParameterNames(finding.Title) is { Count: > 0 } names
                ? $"The plan was built for a different {JoinAnd(names)} value than this run used"
                : "The plan was built for different parameter values than this run used",

            "fat-inner-side-loop" when finding.Nodes.Count > 1 =>
                $"Ran the {StepNoun(finding.Nodes[1])} on {TableOf(finding.Nodes[1])} {Count(LoopExecutions(finding.Nodes[0]))} times, once per row",

            "cost-model-divergence" => CostDivergenceTitle(finding, node),

            "residual-predicate-scan" when node is not null =>
                RatioFromTitle(finding.Title, @"discards\s+([\d.,]+)x") is { } ratio
                    ? $"Read about {ratio}× more {TableOf(node)} rows than it kept"
                    : $"Read far more {TableOf(node)} rows than it kept",

            "scalar-udf" when finding.Title.StartsWith("Scalar UDF", StringComparison.OrdinalIgnoreCase) =>
                "A function runs once for every row",

            "scalar-udf" => "A function hides how many rows it returns",

            "parallelism-skew" when node is not null =>
                RatioFromTitle(finding.Title, @"did\s+([\d.,]+)x the average") is { } skew
                    ? $"One thread did {skew}× its share of the work while the others waited"
                    : "One thread did most of the work while the others waited",

            "spool-trap" when node is not null =>
                $"Rebuilt a temporary copy of the rows {Count(Math.Max(0, (node.ActualExecutions ?? 1) - 1))} times",

            "wide-update" => $"Every row changed also updates {finding.Nodes.Count} indexes",

            "missing-index-merge" => MissingIndexMergeTitle(finding.Title),

            _ => finding.Title,
        };
    }

    /// <summary>Plain explanation for a finding.</summary>
    public static string Why(PlanFinding finding, PlanStatement statement)
    {
        PlanNode? node = finding.Nodes.Count > 0 ? finding.Nodes[0] : null;

        return finding.RuleId switch
        {
            "spill-to-tempdb" when node is not null => SpillWhy(node, statement),
            "key-lookup-storm" when node is not null => LookupWhy(node, statement),
            "estimate-blowup-origin" when node?.ActualRows is double actual => EstimateWhy(node, actual),
            "non-sargable-predicate" when node is not null => NonSargableWhy(node),
            "implicit-conversion" => ConversionWhy(finding),
            "stale-statistics" when node is not null => StaleWhy(finding, node, statement),
            "wait-dominated" => WaitWhy(statement),
            "optimizer-gave-up" => GaveUpWhy(statement),
            "parameter-sniffing" => SniffingWhy(statement),
            "fat-inner-side-loop" when finding.Nodes.Count > 1 => FatLoopWhy(finding.Nodes[0], finding.Nodes[1]),
            "cost-model-divergence" when node is not null => CostDivergenceWhy(node, statement),
            "residual-predicate-scan" when node is not null => ResidualWhy(node, statement),
            "scalar-udf" when finding.Title.StartsWith("Scalar UDF", StringComparison.OrdinalIgnoreCase) =>
                "The query calls a user-defined function, and SQL Server runs it separately for every row "
                + "instead of as part of the whole query. It also can't tell how expensive the function is, "
                + "so it plans around a guess.",
            "scalar-udf" =>
                "This function returns rows, but SQL Server can't see inside it, so it guesses a fixed "
                + $"{RowsText(node?.EstimatedRows ?? 1)}. Every later step is planned around that guess.",
            "parallelism-skew" when node is not null && node.PerThread.Count > 0 =>
                $"The work was split across {node.PerThread.Count} threads, but one handled "
                + $"{Count(node.PerThread.Max(t => t.ActualRows))} rows against an average of {Count(node.PerThread.Average(t => t.ActualRows))}. "
                + "The query only finishes when its slowest thread does, so the others sat idle. "
                + "This usually means one value has far more rows than the rest.",
            "spool-trap" when node is not null =>
                $"SQL Server saved some rows to a temporary copy and rebuilt it {Count(Math.Max(0, (node.ActualExecutions ?? 1) - 1))} times. "
                + "That usually means a subquery is running again for every outer row instead of once, "
                + "or an update needs a safety copy of the rows it changes.",
            "wide-update" =>
                $"Changing a row here also means updating {finding.Nodes.Count} indexes "
                + $"({string.Join(", ", finding.Nodes.Select(TableOrIndex).Distinct())}), "
                + $"so every change costs {finding.Nodes.Count} writes instead of one.",
            "missing-index-merge" =>
                "SQL Server suggested several separate indexes on the same table that start with the same "
                + "columns. One index with all of their columns does the same job and costs less to keep up to date.",
            _ => finding.Why,
        };
    }

    /// <summary>Plain version of a fix summary.</summary>
    public static string FixSummary(Fix fix)
    {
        string s = fix.Summary;
        bool Has(string text) => s.Contains(text, StringComparison.OrdinalIgnoreCase);

        return fix.Kind switch
        {
            FixKind.Statistics when Has("Create statistics") => "Create statistics on the columns SQL Server is guessing about",
            FixKind.Statistics => "Refresh the table's statistics",

            FixKind.Index when Has("merged") => "Create one combined index instead of several",
            FixKind.Index => "Add an index that covers this query",

            FixKind.Rewrite when Has("column's type") => "Change the column's type to match how it's queried",
            FixKind.Rewrite when Has("type") => "Make the parameter's type match the column",
            FixKind.Rewrite when Has("predicate") => "Rewrite the filter so it can use an index",
            FixKind.Rewrite when Has("Inline") => "Move the function's logic into the query itself",
            FixKind.Rewrite when Has("local variable") => "Plan for typical values instead of the first one seen",
            FixKind.Rewrite when Has("correlated subquery") => "Rewrite the subquery as a join so it runs once",
            FixKind.Rewrite => "Rewrite the query",

            FixKind.Hint when Has("MIN_GRANT") || Has("memory grant") => "Last resort: give the query more memory with a hint",
            FixKind.Hint when Has("OPTIMIZE FOR") => "Tell SQL Server which parameter value to plan for",
            FixKind.Hint when Has("RECOMPILE") => "Build a fresh plan every time the query runs",
            FixKind.Hint when Has("join") => "Last resort: force a different way of joining",
            FixKind.Hint => "Last resort: add a query hint",

            FixKind.Configuration => "Change a server setting",

            FixKind.Investigate when Has("wait") => "Find out what the query was waiting on",
            FixKind.Investigate when Has("Simplify") => "Simplify the query so SQL Server can find a better plan",
            FixKind.Investigate when Has("skewed") => "Check whether one value has far more rows than the rest",
            FixKind.Investigate when Has("Halloween") => "Check whether this temporary copy is really needed",
            FixKind.Investigate when Has("indexes is still") => "Check that every index here is still used",
            FixKind.Investigate when Has("covering index") => "Add an index that covers this query (check its key columns first)",
            FixKind.Investigate when Has("inlining") => "Check why SQL Server couldn't fold the function into the query",
            FixKind.Investigate when Has("statistics freshness") => "Check the statistics and the filter at this step",
            FixKind.Investigate when Has("cost/clock") => "Check the row estimates at this step",
            FixKind.Investigate => "Look into this step more closely",

            _ => s,
        };
    }

    /// <summary>Terms used in technical text, with plain meanings.</summary>
    public static IReadOnlyList<GlossaryTerm> Terms { get; } =
    [
        new("tempdb", "A shared scratch database SQL Server writes to when something doesn't fit in memory. Writing there is much slower than memory."),
        new("spill", "When a step runs out of memory and writes the overflow to disk, then reads it back."),
        new("memory grant", "The memory SQL Server sets aside for a query before it starts, based on how many rows it expects."),
        new("Key Lookup", "Going back to the table for columns the index didn't have, one row at a time."),
        new("RID Lookup", "Going back to a table with no clustered index for columns the index didn't have, one row at a time."),
        new("Nested Loops", "A join that, for each row on one side, looks up the matching rows on the other side."),
        new("Hash Match", "A join or grouping that builds a lookup table in memory from one input and checks the other against it."),
        new("Index Seek", "Jumping straight to the matching rows in an index, like using a book's index."),
        new("Index Scan", "Reading an index from start to finish (or a large part of it) instead of jumping to the rows needed."),
        new("Clustered Index Scan", "Reading the whole table, row by row, because no better way to find the rows was chosen."),
        new("non-sargable", "A filter written so that an index can't be used to find the rows, for example wrapping the column in a function."),
        new("sargable", "A filter written so that SQL Server can use an index to jump to the matching rows."),
        new("cardinality", "The number of rows SQL Server expects a step to produce."),
        new("estimate", "SQL Server's guess, made before running, of how many rows a step will produce."),
        new("statistics", "SQL Server's summary of what values a column holds and how often, used to guess row counts."),
        new("CONVERT_IMPLICIT", "SQL Server quietly converting a value from one type to another so two sides can be compared."),
        new("implicit conversion", "SQL Server quietly converting a value from one type to another so two sides can be compared."),
        new("parameter sniffing", "Building the plan for the first parameter value seen and reusing it for every later value, even when it suits them badly."),
        new("parallelism", "Splitting the work across several CPU threads and combining the results."),
        new("residual predicate", "A filter checked on each row after it's been read, instead of being used to find the rows."),
        new("covering index", "An index that holds every column a query needs, so SQL Server never has to go back to the table."),
        new("subtree cost", "SQL Server's own unit-less estimate of how much work a step and everything beneath it will take."),
    ];

    /// <summary>
    /// The glossary entries whose term appears in <paramref name="text"/>, in order of first
    /// appearance. Longer terms win: "Clustered Index Scan" claims its span, so "Index Scan"
    /// is only reported if it also appears on its own somewhere else.
    /// </summary>
    public static IReadOnlyList<GlossaryTerm> TermsIn(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        bool[] claimed = new bool[text.Length];
        List<(int Position, GlossaryTerm Term)> found = new();

        foreach (GlossaryTerm term in Terms.OrderByDescending(t => t.Term.Length))
        {
            int? first = null;
            foreach (Match m in Regex.Matches(text, @"(?<![A-Za-z])" + Regex.Escape(term.Term), RegexOptions.IgnoreCase))
            {
                if (Enumerable.Range(m.Index, m.Length).Any(i => claimed[i]))
                {
                    continue;
                }

                for (int i = m.Index; i < m.Index + m.Length; i++)
                {
                    claimed[i] = true;
                }

                first ??= m.Index;
            }

            if (first is int position)
            {
                found.Add((position, term));
            }
        }

        // CONVERT_IMPLICIT and "implicit conversion" share a meaning; one tooltip is enough.
        return found
            .OrderBy(f => f.Position)
            .Select(f => f.Term)
            .DistinctBy(t => t.Plain)
            .ToList();
    }

    /// <summary>
    /// Turns a Showplan predicate string into the SQL a person would write:
    /// <c>datepart(YEAR,[SalesDb].[dbo].[Orders].[OrderDate] as [o].[OrderDate])=(2024)</c>
    /// becomes <c>YEAR(o.OrderDate) = 2024</c>, and <c>CONVERT_IMPLICIT(int,[@p],0)</c>
    /// becomes <c>@p</c>. Several predicates (one per line) are joined with " AND ".
    /// </summary>
    public static string Prettify(string? predicate)
    {
        if (string.IsNullOrWhiteSpace(predicate))
        {
            return string.Empty;
        }

        IEnumerable<string> lines = predicate
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(PrettifyOne)
            .Where(l => l.Length > 0)
            .Distinct();
        return string.Join(" AND ", lines);
    }

    /// <summary>
    /// One plain sentence for what an operator does, e.g. "Find the Orders rows where
    /// CustomerId = @CustomerId". <paramref name="sql"/>, when given, lets a seek name the
    /// column it matched on — Showplan keeps the seek column out of the predicate string.
    /// </summary>
    public static string NodeSentence(PlanNode node, string? sql = null)
    {
        string table = TableOf(node);
        string op = node.PhysicalOp;
        string logical = node.LogicalOp;
        string filter = string.IsNullOrEmpty(node.Predicate) ? string.Empty : $", keeping only {Prettify(node.Predicate)}";

        if (op.Contains("Lookup", StringComparison.OrdinalIgnoreCase))
        {
            List<string> columns = node.OutputList.Select(StripQualifier).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string what = columns.Count == 0 ? "the remaining columns" : JoinAnd(columns);
            return $"Go back to {table} for {what}, once per row{filter}";
        }

        if (op.Contains("Seek", StringComparison.OrdinalIgnoreCase))
        {
            return $"Find the {table} rows {SeekClause(node, sql)}{filter}";
        }

        if (op is "Table Scan" or "Clustered Index Scan" or "Index Scan" or "Columnstore Index Scan"
            || (op.EndsWith("Scan", StringComparison.OrdinalIgnoreCase) && node.ObjectTable is not null && op != "Constant Scan"))
        {
            return $"Read every row of {table}{filter}";
        }

        if (op.Contains("Spool", StringComparison.OrdinalIgnoreCase))
        {
            return "Save a temporary copy of the rows so they can be reused";
        }

        if (logical is "Insert" or "Update" or "Delete")
        {
            return logical switch
            {
                "Insert" => $"Write the new rows into {TableOrIndex(node)}",
                "Update" => $"Change the matching rows in {TableOrIndex(node)}",
                _ => $"Remove the matching rows from {TableOrIndex(node)}",
            };
        }

        return op switch
        {
            "Nested Loops" => NestedLoopsSentence(node),
            "Hash Match" => HashMatchSentence(node),
            "Merge Join" => $"Match {Describe(node, 0)} with {Describe(node, 1)}, both already in order",
            "Adaptive Join" => $"Match {Describe(node, 0)} with {Describe(node, 1)}, choosing how at run time",
            "Sort" => logical switch
            {
                "Distinct Sort" => "Sort the rows and remove duplicates",
                "TopN Sort" => "Sort the rows and keep only the first few",
                _ => "Sort the rows",
            },
            "Stream Aggregate" => "Add up the rows for each group",
            "Window Aggregate" => "Calculate running totals across the rows",
            "Compute Scalar" => "Calculate the values the query asks for",
            "Filter" => string.IsNullOrEmpty(node.Predicate)
                ? "Throw away rows that don't match the filter"
                : $"Keep only the rows where {Prettify(node.Predicate)}",
            "Top" => "Stop after the first rows the query asked for",
            "Parallelism" => logical switch
            {
                "Gather Streams" => "Gather the rows from all parallel workers into one stream",
                "Distribute Streams" => "Split the rows across parallel workers",
                _ => "Reshuffle the rows between parallel workers",
            },
            "Concatenation" => "Stack the rows from each input together",
            "Constant Scan" => "Create a few rows from fixed values",
            "Segment" => "Mark where each group of rows starts",
            "Sequence Project" => "Number or rank the rows",
            "Sequence" => "Run each part in turn",
            "Assert" => "Check the rows against a rule, such as a constraint",
            "Bitmap" => "Build a quick filter to skip non-matching rows early",
            "Merge Interval" => "Combine overlapping ranges",
            "Split" or "Collapse" => "Prepare the rows for the update",
            _ when op.Contains("UDF", StringComparison.OrdinalIgnoreCase) => "Run a function for every row",
            _ when op.Contains("Table Valued Function", StringComparison.OrdinalIgnoreCase)
                   || op.Contains("Table-valued function", StringComparison.OrdinalIgnoreCase) => "Get rows from a function",
            _ => $"Run the {op} step",
        };
    }

    /// <summary>
    /// "Index Seek on IX_Orders_CustomerId" — the engine's words for the same step, for
    /// Technical mode and for people who want to cross-check against SSMS.
    /// </summary>
    public static string NodeTechnical(PlanNode node)
    {
        string name = node.PhysicalOp;
        if (!string.IsNullOrEmpty(node.LogicalOp) && node.LogicalOp != node.PhysicalOp
            && node.PhysicalOp is "Nested Loops" or "Hash Match" or "Merge Join" or "Parallelism" or "Sort" or "Adaptive Join")
        {
            name += $" ({node.LogicalOp})";
        }

        return node.ObjectName is null ? name : $"{name} on {TableOrIndex(node)}";
    }

    /// <summary>"Expected 5 rows, got 50,000", or null when the estimate was close enough.</summary>
    public static string? EstimateNote(PlanNode node) =>
        node.HasBadEstimate && node.ActualRows is double actual
            ? $"Expected {RowsText(node.EstimatedRowsTotal)}, got {Count(actual)}"
            : null;

    /// <summary>"Needed 9 MB of memory, was given 2 MB, wrote the rest to disk", for a spilling operator.</summary>
    public static string? SpillNote(PlanNode node, PlanStatement statement)
    {
        if (!node.Warnings.Any(IsSpill))
        {
            return null;
        }

        (double? granted, double? used) = SpillMemory(node, statement);
        return granted is double g && used is double u && u > g
            ? $"Needed {Memory(u)} of memory, was given {Memory(g)}, wrote the rest to disk"
            : "Ran out of memory and wrote the rest to disk";
    }

    /// <summary>"2 MB", "512 KB", "1.5 GB" from a kilobyte figure.</summary>
    public static string Memory(double kb) => kb switch
    {
        >= 1024 * 1024 => (kb / 1024 / 1024).ToString("0.#", CultureInfo.CurrentCulture) + " GB",
        >= 1024 => (kb / 1024).ToString("0.#", CultureInfo.CurrentCulture) + " MB",
        _ => kb.ToString("#,##0", CultureInfo.CurrentCulture) + " KB",
    };

    internal static bool IsSpill(PlanWarning w) =>
        w.Type is "SortSpillDetails" or "HashSpillDetails" or "ExchangeSpillDetails" or "SpillToTempDb";

    /// <summary>Exact counts up to a million ("50,000"), compact beyond ("2.4M").</summary>
    internal static string Count(double value) =>
        Math.Abs(value) < 1_000_000
            ? Math.Round(value).ToString("#,##0", CultureInfo.CurrentCulture)
            : Format.Rows(value);

    internal static string RowsText(double value) =>
        Math.Round(value) == 1 ? "1 row" : $"{Count(value)} rows";

    /// <summary>The table a node touches, as the query would name it ("Orders").</summary>
    internal static string TableOf(PlanNode? node)
    {
        if (node is null)
        {
            return "the table";
        }

        if (!string.IsNullOrEmpty(node.ObjectTable))
        {
            return node.ObjectTable;
        }

        return node.ObjectName is { } name ? SplitObjectName(name, node).Table : "the table";
    }

    /// <summary>The index name when the object carries one, otherwise the table.</summary>
    internal static string TableOrIndex(PlanNode node)
    {
        if (node.ObjectName is not { } name)
        {
            return TableOf(node);
        }

        (string table, string? index) = SplitObjectName(name, node);
        return index ?? table;
    }

    internal static string JoinAnd(IReadOnlyList<string> items) => items.Count switch
    {
        0 => string.Empty,
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

    // ---- titles ---------------------------------------------------------------------------

    private static string NonSargableTitle(PlanNode? node)
    {
        string? column = node is null ? null : FirstWrappedColumn(node.Predicate ?? node.SeekPredicate);
        return column is null
            ? "This filter can't use an index"
            : $"The filter on {column} can't use an index";
    }

    private static string CostDivergenceTitle(PlanFinding finding, PlanNode? node)
    {
        Match m = Regex.Match(finding.Title, @"est\s+([\d.]+%)\s+vs\s+actual\s+([\d.]+%)");
        string step = node is null
            ? "This step"
            : node.ObjectTable is { } table ? $"The {StepNoun(node)} on {table}" : $"The {StepNoun(node)}";
        return m.Success
            ? $"{step} took {m.Groups[2].Value} of the time; SQL Server expected {m.Groups[1].Value}"
            : $"{step} took a very different share of the time than SQL Server expected";
    }

    private static string MissingIndexMergeTitle(string technical)
    {
        Match m = Regex.Match(technical, @"^(\d+) overlapping index suggestions on (.+?) can merge");
        if (!m.Success)
        {
            return "Several suggested indexes can be combined into one";
        }

        string table = m.Groups[2].Value;
        int dot = table.LastIndexOf('.');
        return $"{m.Groups[1].Value} suggested indexes on {(dot >= 0 ? table[(dot + 1)..] : table)} can be one";
    }

    // ---- explanations ---------------------------------------------------------------------

    private static string SpillWhy(PlanNode node, PlanStatement statement)
    {
        (double? granted, double? used) = SpillMemory(node, statement);
        string memory = granted is double g && used is double u && u > g
            ? $"It was given {Memory(g)} but needed about {Memory(u)}"
            : "It wasn't given enough memory for the rows it received";

        bool underestimated = node.DescendantsAndSelf().Any(n => n.HasBadEstimate && n.ActualRows > n.EstimatedRowsTotal);
        string cause = underestimated
            ? ", because SQL Server expected far fewer rows than arrived."
            : ". That usually happens when SQL Server expects fewer rows than actually arrive.";

        return memory + cause + " Writing the overflow to disk and reading it back is much slower than working in memory.";
    }

    private static string LookupWhy(PlanNode node, PlanStatement statement)
    {
        string table = TableOf(node);
        double executions = node.ActualExecutions ?? node.EstimatedExecutions;
        List<string> columns = node.OutputList.Select(StripQualifier).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string what = columns.Count == 0 ? "every column the query needs" : JoinAnd(columns);

        string text = $"The index SQL Server used to find the rows doesn't hold {what}, so for each of the "
                   + $"{Count(executions)} rows it went back to the {table} table to fetch them, one at a time.";

        if (node.SelfTimeMs is double self && Elapsed(statement) is double elapsed && elapsed > 0)
        {
            text += $" Those trips took {Format.Milliseconds(self)} of the {Format.Milliseconds(elapsed)} total.";
        }

        return text + " An index that also holds those columns removes the trips entirely.";
    }

    private static string EstimateWhy(PlanNode node, double actual)
    {
        string table = node.ObjectTable is null ? $"the {StepNoun(node)}" : node.ObjectTable;
        if (actual > node.EstimatedRowsTotal)
        {
            return $"SQL Server planned for {RowsText(node.EstimatedRowsTotal)} from {table}, but {Count(actual)} arrived — "
                   + $"{Format.Factor(node.EstimateErrorFactor ?? 1)} more. Every later step was sized for the smaller number, "
                   + "so memory and the way rows are joined were chosen for a much smaller job.";
        }

        return $"SQL Server planned for {RowsText(node.EstimatedRowsTotal)} from {table}, but only {Count(actual)} arrived. "
               + "Later steps reserved far more memory and work than they needed.";
    }

    private static string NonSargableWhy(PlanNode node)
    {
        string predicate = Prettify(node.Predicate ?? node.SeekPredicate);
        return $"The filter {predicate} changes the column before comparing it, so SQL Server has to work it out "
               + "for every row instead of jumping straight to the matching ones in an index. "
               + "Comparing the bare column against a range of values gives the same result and can use an index.";
    }

    private static string ConversionWhy(PlanFinding finding)
    {
        string? expression = finding.Nodes.Count > 0
            ? finding.Nodes[0].Warnings.FirstOrDefault(w => w.Type == "PlanAffectingConvert")?.Detail
            : null;
        int colon = expression?.IndexOf(':') ?? -1;
        string value = colon >= 0 ? Prettify(expression![(colon + 1)..]) : Prettify(expression);

        string subject = string.IsNullOrEmpty(value) ? "A value" : value;
        return $"{subject} has a different type from the column it's compared with, so SQL Server converts it first. "
               + "A mismatch like this can stop an index being used and makes row counts harder to predict. "
               + "Declaring it with the column's own type removes the conversion.";
    }

    private static string StaleWhy(PlanFinding finding, PlanNode node, PlanStatement statement)
    {
        string estimate = node.ActualRows is double actual
            ? $" Here it expected {RowsText(node.EstimatedRowsTotal)} and got {Count(actual)}."
            : string.Empty;

        if (finding.Title.StartsWith("No statistics", StringComparison.OrdinalIgnoreCase))
        {
            return $"SQL Server has no summary of the values in some {TableOf(node)} columns, so it had to guess how many rows would match.{estimate}";
        }

        Match mods = Regex.Match(finding.Title, @"([\d,.]+) modifications");
        string changed = mods.Success ? $"About {mods.Groups[1].Value} rows have changed" : "Many rows have changed";
        string when = statement.Summary.StatisticsUsed
            .Where(s => s.ModificationCount is not null && finding.Title.Contains(s.StatisticsName, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.LastUpdate)
            .FirstOrDefault() is DateTime d
            ? $" since {d:d MMM yyyy}"
            : " since SQL Server last summarised them";

        return $"{changed} in {StatsTable(finding, node)}{when}, so its guesses about how many rows match are out of date.{estimate}";
    }

    private static string WaitWhy(PlanStatement statement)
    {
        IReadOnlyList<WaitStat> waits = statement.Summary.Waits;
        if (waits.Count == 0 || Elapsed(statement) is not double elapsed)
        {
            return "Most of the time went on waiting rather than running the query, so changing the query won't help much.";
        }

        double total = waits.Sum(w => w.WaitTimeMs);
        WaitStat worst = waits.OrderByDescending(w => w.WaitTimeMs).First();
        return $"{Format.Milliseconds(total)} of the {Format.Milliseconds(elapsed)} was spent waiting, mostly for "
               + $"{WaitMeaning(worst.WaitType)}. Changing the query won't remove that wait; the delay is somewhere else.";
    }

    private static string GaveUpWhy(PlanStatement statement)
    {
        string reason = statement.Summary.Compile?.EarlyAbortReason == "MemoryLimitExceeded" ? "memory" : "time";
        return $"The query is complex enough that SQL Server ran out of {reason} searching for a plan and used the best one "
               + "it had found so far. A better plan may exist, so simplifying the query can help more than tuning this one.";
    }

    private static string SniffingWhy(PlanStatement statement)
    {
        List<ParameterInfo> sniffed = statement.Summary.Parameters.Where(p => p.Sniffed).ToList();
        if (sniffed.Count == 0)
        {
            return "The plan was built for different parameter values than this run used, so it suits those values, not these.";
        }

        IEnumerable<string> parts = sniffed.Select(p =>
            $"The plan was built when {p.Name} was {Unparen(p.CompiledValue) ?? "a different value"}, but this run used {Unparen(p.RuntimeValue) ?? "another"}.");
        return string.Join(" ", parts)
               + " Those values match very different numbers of rows, so a plan that suited the first is wrong for this one.";
    }

    private static string FatLoopWhy(PlanNode loop, PlanNode inner)
    {
        string n = Count(LoopExecutions(loop));
        return $"For each of the {n} rows from the first step, SQL Server repeats the {TableOf(inner)} step. "
               + $"Each repeat is cheap, but {n} of them add up to most of the query's work.";
    }

    private static string CostDivergenceWhy(PlanNode node, PlanStatement statement)
    {
        if (Rules.CostModelDivergenceRule.ComputeShares(node, statement) is not { } shares)
        {
            return "SQL Server's prediction of how much work this step would be was far from what really happened. "
                   + "That usually means its row counts were wrong.";
        }

        return $"SQL Server predicted this step would be {Format.Percent(shares.EstimatedShare)} of the work, but it took "
               + $"{Format.Percent(shares.ActualShare)} of the time. A gap this big usually means its row counts were wrong.";
    }

    private static string ResidualWhy(PlanNode node, PlanStatement statement)
    {
        PlanNode? parent = statement.AllNodes.FirstOrDefault(n => n.Children.Contains(node));
        double read = node.ActualRows ?? node.EstimatedRowsTotal;
        double? kept = parent?.ActualRows ?? parent?.EstimatedRowsTotal;
        string keptText = kept is double k ? $", but only {Count(k)} were kept" : string.Empty;
        return $"It read {Count(read)} rows from {TableOf(node)}{keptText}. The filter {Prettify(node.Predicate)} is checked "
               + "one row at a time after reading, instead of being used to find the rows directly.";
    }

    // ---- node sentences -------------------------------------------------------------------

    private static string SeekClause(PlanNode node, string? sql)
    {
        string seek = Prettify(node.SeekPredicate);
        if (string.IsNullOrEmpty(seek))
        {
            return "using an index";
        }

        // A dynamic seek compares against internal ExprNNNN range bounds that mean nothing to a
        // reader; describe the real parts and say where the range came from.
        if (Regex.IsMatch(seek, @"Expr\d+"))
        {
            List<string> real = Regex.Split(seek, @"\s+AND\s+", RegexOptions.IgnoreCase)
                .Where(part => !Regex.IsMatch(part, @"Expr\d+"))
                .ToList();
            string? head = real.Count == 1 ? SeekText(real[0], node, sql) : null;
            return head is null
                ? "within the range worked out in the step before"
                : $"{head}, within the range worked out in the step before";
        }

        return SeekText(seek, node, sql);
    }

    private static string SeekText(string seek, PlanNode node, string? sql)
    {
        if (ComparisonRegex().IsMatch(seek))
        {
            return $"where {StripAlias(seek, node.ObjectAlias)}";
        }

        // Showplan keeps the seek column in <RangeColumns>, outside the scalar string, so the
        // predicate is just the value ("@CustomerId"). The query text says which column it is.
        if (!string.IsNullOrEmpty(sql) && Regex.IsMatch(seek, @"^[@\w.'\-]+$"))
        {
            string escaped = Regex.Escape(seek);
            Match m = Regex.Match(sql, @"([\w.\[\]]+)\s*=\s*" + escaped + @"(?![\w])");
            if (!m.Success)
            {
                m = Regex.Match(sql, escaped + @"\s*=\s*([\w.\[\]]+)");
            }

            if (m.Success)
            {
                string column = StripQualifier(m.Groups[1].Value.Replace("[", string.Empty).Replace("]", string.Empty));
                return $"where {column} = {seek}";
            }
        }

        return seek.StartsWith('@') ? $"matching {seek}" : "that match";
    }

    private static string NestedLoopsSentence(PlanNode node)
    {
        if (node.Children.Count < 2)
        {
            return "Repeat the next step once per row";
        }

        PlanNode outer = node.Children[0];
        PlanNode inner = node.Children[1];
        string logical = node.LogicalOp;

        if (logical.Contains("Anti Semi", StringComparison.OrdinalIgnoreCase))
        {
            return $"Keep {Describe(node, 0)} that have no match in {Describe(node, 1)}";
        }

        if (logical.Contains("Semi", StringComparison.OrdinalIgnoreCase))
        {
            return $"Keep {Describe(node, 0)} that have a match in {Describe(node, 1)}";
        }

        if (inner.PhysicalOp.Contains("Lookup", StringComparison.OrdinalIgnoreCase)
            && string.Equals(outer.ObjectTable, inner.ObjectTable, StringComparison.OrdinalIgnoreCase)
            && inner.ObjectTable is not null)
        {
            return $"Pair each {Singular(inner.ObjectTable).ToLowerInvariant()} with its looked-up columns";
        }

        if (IsRangeOnly(outer))
        {
            return $"Search {Describe(node, 1)} once for each range";
        }

        return $"For each of {Describe(node, 0)}, look up {Describe(node, 1)} that match";
    }

    /// <summary>Constants combined into seek ranges: the outer side of a dynamic seek.</summary>
    private static bool IsRangeOnly(PlanNode node) =>
        node.PhysicalOp is "Constant Scan" or "Compute Scalar" or "Concatenation" or "Merge Interval" or "Sort" or "Top N Sort"
        && node.Children.All(IsRangeOnly);

    private static string HashMatchSentence(PlanNode node)
    {
        string logical = node.LogicalOp;
        if (logical.Contains("Aggregate", StringComparison.OrdinalIgnoreCase))
        {
            return "Group the rows and add them up";
        }

        if (logical.Contains("Distinct", StringComparison.OrdinalIgnoreCase))
        {
            return "Remove duplicate rows";
        }

        if (logical.Contains("Union", StringComparison.OrdinalIgnoreCase))
        {
            return "Combine the rows and remove duplicates";
        }

        if (logical.Contains("Anti Semi", StringComparison.OrdinalIgnoreCase))
        {
            return $"Keep {Describe(node, 1)} that have no match in {Describe(node, 0)}";
        }

        return $"Match {Describe(node, 0)} with {Describe(node, 1)} using a lookup table in memory";
    }

    /// <summary>"the Orders rows" for a child that reads a table, else "the rows so far".</summary>
    private static string Describe(PlanNode node, int childIndex)
    {
        if (childIndex >= node.Children.Count)
        {
            return "the rows";
        }

        string? table = node.Children[childIndex].DescendantsAndSelf().Select(n => n.ObjectTable).FirstOrDefault(t => t is not null);
        return table is null ? "the rows so far" : $"the {table} rows";
    }

    // ---- helpers --------------------------------------------------------------------------

    private static string PrettifyOne(string s)
    {
        // [Db].[schema].[Table].[Col] as [alias].[Col]  →  alias.Col
        s = Regex.Replace(s, @"(?:\[[^\]]+\]\.)*\[[^\]]+\]\s+as\s+\[([^\]]+)\]\.\[([^\]]+)\]", "$1.$2", RegexOptions.IgnoreCase);

        // [Db].[schema].[Table].[Col] or [schema].[Table].[Col]  →  Table.Col
        s = Regex.Replace(s, @"(?:\[[^\]]+\]\.){1,2}\[([^\]]+)\]\.\[([^\]]+)\]", "$1.$2");

        s = s.Replace("[", string.Empty).Replace("]", string.Empty);

        // CONVERT_IMPLICIT(int,@p,0)  →  @p — the conversion is the warning's job, not the filter's.
        string previous;
        do
        {
            previous = s;
            s = Regex.Replace(s, @"CONVERT_IMPLICIT\(\s*\w+(?:\([^()]*\))?\s*,\s*([^(),]+)\s*,\s*\d+\s*\)", "$1", RegexOptions.IgnoreCase);
        }
        while (s != previous);

        // datepart(YEAR,x)  →  YEAR(x)
        s = Regex.Replace(s, @"datepart\(\s*(year|month|day)\s*,\s*([^()]+?)\s*\)",
            m => $"{m.Groups[1].Value.ToUpperInvariant()}({m.Groups[2].Value})", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"datepart\(\s*(\w+)\s*,\s*([^()]+?)\s*\)",
            m => $"DATEPART({m.Groups[1].Value.ToLowerInvariant()}, {m.Groups[2].Value})", RegexOptions.IgnoreCase);

        // (2024)  →  2024, but never YEAR(x)  →  YEARx.
        do
        {
            previous = s;
            s = Regex.Replace(s, @"(?<![\w)])\(\s*(N?'[^']*'|-?\d+(?:\.\d+)?|@\w+|[\w]+\.[\w]+)\s*\)", "$1");
        }
        while (s != previous);

        s = ComparisonRegex().Replace(s, " $1 ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    [GeneratedRegex(@"\s*(<>|!=|>=|<=|=|<|>)\s*")]
    private static partial Regex ComparisonRegex();

    private static string StripAlias(string text, string? alias) =>
        string.IsNullOrEmpty(alias) ? text : Regex.Replace(text, $@"(?<![\w.]){Regex.Escape(alias)}\.", string.Empty);

    private static string StripQualifier(string column)
    {
        int idx = column.LastIndexOf('.');
        return idx >= 0 ? column[(idx + 1)..] : column;
    }

    private static (string Table, string? Index) SplitObjectName(string name, PlanNode node)
    {
        // ShowplanParser formats objects as "schema.table[ AS alias][.index]".
        int asAt = name.IndexOf(" AS ", StringComparison.Ordinal);
        string? index = null;
        string tablePart;
        if (asAt >= 0)
        {
            tablePart = name[..asAt];
            string afterAlias = name[(asAt + 4)..];
            int dot = afterAlias.IndexOf('.');
            index = dot >= 0 ? afterAlias[(dot + 1)..] : null;
        }
        else
        {
            string[] parts = name.Split('.');
            if (parts.Length >= 3)
            {
                tablePart = $"{parts[0]}.{parts[1]}";
                index = string.Join('.', parts.Skip(2));
            }
            else if (parts.Length == 2 && node.ObjectTable is { } t && parts[0] == t)
            {
                tablePart = parts[0];
                index = parts[1];
            }
            else
            {
                tablePart = name;
            }
        }

        string table = node.ObjectTable ?? StripQualifier(tablePart);
        return (table, string.IsNullOrEmpty(index) ? null : index);
    }

    /// <summary>"sort", "join", "key lookup" — what to call a step inside a sentence.</summary>
    private static string StepNoun(PlanNode node) => node.PhysicalOp switch
    {
        "Sort" => "sort",
        "Hash Match" when node.LogicalOp.Contains("Aggregate", StringComparison.OrdinalIgnoreCase) => "grouping step",
        "Hash Match" => "join",
        "Parallelism" => "hand-off between threads",
        "Nested Loops" or "Merge Join" or "Adaptive Join" => "join",
        "Key Lookup" or "RID Lookup" => "lookup",
        _ when node.PhysicalOp.Contains("Seek", StringComparison.OrdinalIgnoreCase) => "index search",
        _ when node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase) => "full read",
        _ => node.PhysicalOp.ToLowerInvariant(),
    };

    private static string StatsTable(PlanFinding finding, PlanNode? node)
    {
        Match m = Regex.Match(finding.Title, @"on\s+(?:\w+\.)?(\w+)\.");
        return m.Success ? m.Groups[1].Value : TableOf(node);
    }

    private static bool ConversionInvolvesParameter(PlanFinding finding) =>
        finding.Title.Contains('@')
        || (finding.Nodes.Count > 0
            && finding.Nodes[0].Warnings.Any(w => w.Type == "PlanAffectingConvert" && (w.Detail?.Contains('@') ?? false)));

    private static List<string> ParameterNames(string title) =>
        Regex.Matches(title, @"@\w+").Select(m => m.Value).Distinct().ToList();

    private static string? RatioFromTitle(string title, string pattern)
    {
        Match m = Regex.Match(title, pattern);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? FirstWrappedColumn(string? predicate)
    {
        if (string.IsNullOrEmpty(predicate))
        {
            return null;
        }

        Match m = Regex.Match(Prettify(predicate), @"\w+\((?:\w+,\s*)?(?:\w+\.)?(\w+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static double LoopExecutions(PlanNode loop) =>
        loop.Children.Count == 0 ? 0 : loop.Children[0].ActualRows ?? loop.Children[0].EstimatedRowsTotal;

    private static (double? Granted, double? Used) SpillMemory(PlanNode node, PlanStatement statement)
    {
        foreach (PlanWarning w in node.Warnings.Where(IsSpill))
        {
            Match g = Regex.Match(w.Detail ?? string.Empty, @"granted\s+([\d.]+)KB", RegexOptions.IgnoreCase);
            Match u = Regex.Match(w.Detail ?? string.Empty, @"used\s+([\d.]+)KB", RegexOptions.IgnoreCase);
            if (g.Success && u.Success)
            {
                return (double.Parse(g.Groups[1].Value, CultureInfo.InvariantCulture),
                    double.Parse(u.Groups[1].Value, CultureInfo.InvariantCulture));
            }
        }

        MemoryGrantInfo? grant = statement.Root.MemoryGrant ?? statement.Summary.MemoryGrant;
        return (grant?.GrantedMemoryKb, grant?.MaxUsedMemoryKb);
    }

    internal static double? Elapsed(PlanStatement statement) =>
        statement.Summary.QueryElapsedMs ?? statement.Root.ActualElapsedMs;

    private static string WaitMeaning(string waitType) => waitType.ToUpperInvariant() switch
    {
        var w when w.StartsWith("LCK_", StringComparison.Ordinal) => "locks held by another session",
        var w when w.StartsWith("PAGEIOLATCH", StringComparison.Ordinal) => "data to be read from disk",
        var w when w.StartsWith("PAGELATCH", StringComparison.Ordinal) => "other sessions using the same data pages",
        "ASYNC_NETWORK_IO" => "the application to read the results",
        "CXPACKET" or "CXCONSUMER" or "CXSYNC_PORT" => "parallel threads to catch up with each other",
        "SOS_SCHEDULER_YIELD" => "a free CPU",
        "RESOURCE_SEMAPHORE" => "memory to become available",
        "WRITELOG" => "the transaction log to be written",
        _ => $"{waitType} waits",
    };

    private static string? Unparen(string? value) => value?.Trim().TrimStart('(').TrimEnd(')');

    private static string Singular(string word) => word switch
    {
        _ when word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) => word[..^3] + "y",
        _ when word.EndsWith("sses", StringComparison.OrdinalIgnoreCase) || word.EndsWith("xes", StringComparison.OrdinalIgnoreCase) => word[..^2],
        _ when word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) => word,
        _ when word.EndsWith('s') => word[..^1],
        _ => word,
    };

}
