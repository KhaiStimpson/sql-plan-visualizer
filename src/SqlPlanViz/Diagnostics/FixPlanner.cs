using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SqlPlanViz.Editing;
using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>
/// Turns a statement's findings into a <see cref="FixPlan"/>: findings grouped under root
/// causes with shares that add up, and one combined change set with exact SQL edits.
///
/// The rules report what they see, one finding each, so a single bad filter shows up as a bad
/// estimate, a lookup storm, an expensive loop and a spill — four cards that each claim most of
/// the query. The planner puts them back together: findings that explain each other are grouped
/// under the most fixable one, shares are counted once per operator so they add up, and the
/// changes that clear the group are worked out from the plan and the SQL text the user has.
/// </summary>
public static class FixPlanner
{
    /// <summary>
    /// Findings that describe consequences rather than causes. They attach to whichever cause
    /// explains them and only stand alone when nothing does.
    /// </summary>
    private static readonly HashSet<string> SymptomRules =
    [
        "key-lookup-storm",
        "fat-inner-side-loop",
        "spill-to-tempdb",
        "missing-index-merge",
        "cost-model-divergence",
    ];

    /// <summary>
    /// Context about the run rather than the plan's shape. Pinning them under a plan cause would
    /// mislead (waiting on locks is not caused by a bad filter), so they stand alone at Info.
    /// </summary>
    private static readonly HashSet<string> InformationalRules =
    [
        "wait-dominated",
        "optimizer-gave-up",
    ];

    /// <summary>Causes that are about one table's data, so they link with each other on that table.</summary>
    private static readonly HashSet<string> TableLinkedRules =
    [
        "estimate-blowup-origin",
        "stale-statistics",
        "non-sargable-predicate",
        "implicit-conversion",
    ];

    /// <param name="sql">The SQL the edits should apply to (the editor's text); the statement text when null.</param>
    public static FixPlan Build(PlanStatement statement, string? sql = null, SqlParserVersion? parserVersion = null)
    {
        sql ??= statement.Summary.StatementText;
        IReadOnlyList<PlanFinding> findings = statement.Findings;
        if (findings.Count == 0)
        {
            return (statement.UnfinishedChecks.Count == 0 ? FixPlan.Empty : FixPlan.NotFullyChecked) with { SourceSql = sql };
        }

        PlanFacts facts = new(statement, sql, parserVersion);
        List<FindingGroup> groups = Group(findings, facts);
        List<PlannedChange> changes = BuildChanges(groups, facts);

        List<RootCause> causes = groups.Select(g => ToRootCause(g, changes, facts)).ToList();
        List<ProposedChange> ordered = changes.Select(c => c.Change).ToList();

        FixPlan plan = new()
        {
            Verdict = string.Empty,
            Summary = string.Empty,
            SourceSql = sql,
            Causes = causes,
            Changes = ordered,
            Estimate = Estimate(groups, changes, facts),
        };

        (string verdict, string summary) = Narrative.Write(plan, groups, changes, facts, findings.Count);
        return plan with { Verdict = verdict, Summary = summary };
    }

    // ---------------------------------------------------------------- grouping

    /// <summary>A root cause under construction.</summary>
    internal sealed class FindingGroup
    {
        public List<PlanFinding> Findings { get; } = [];

        public HashSet<PlanNode> Nodes { get; } = [];

        public bool Informational { get; init; }

        public PlanFinding Primary { get; set; } = null!;

        /// <summary>Share counted once per operator across the whole plan (see <see cref="ClaimShares"/>).</summary>
        public double Share { get; set; }

        public double RawShare(PlanFacts facts) => Nodes.Sum(facts.NodeShare);

        public void Add(PlanFinding finding, PlanFacts facts)
        {
            Findings.Add(finding);
            foreach (PlanNode node in finding.Nodes)
            {
                Nodes.Add(node);
            }

            // A lookup's cost lives partly in the loop that drives it; count the loop too.
            if (finding.RuleId == "key-lookup-storm" && finding.Nodes.Count > 0
                && facts.Parent(finding.Nodes[0]) is { PhysicalOp: "Nested Loops" } loop)
            {
                Nodes.Add(loop);
            }
        }
    }

    private static List<FindingGroup> Group(IReadOnlyList<PlanFinding> findings, PlanFacts facts)
    {
        List<PlanFinding> causes = findings.Where(f => !SymptomRules.Contains(f.RuleId) && !InformationalRules.Contains(f.RuleId)).ToList();
        List<PlanFinding> symptoms = findings.Where(f => SymptomRules.Contains(f.RuleId)).ToList();
        List<PlanFinding> informational = findings.Where(f => InformationalRules.Contains(f.RuleId)).ToList();

        // 1. Causes that explain each other cluster together (union-find over a small list).
        int[] parent = Enumerable.Range(0, causes.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        for (int i = 0; i < causes.Count; i++)
        {
            for (int j = i + 1; j < causes.Count; j++)
            {
                if (CausesRelated(causes[i], causes[j], facts))
                {
                    parent[Find(i)] = Find(j);
                }
            }
        }

        List<FindingGroup> groups = new();
        foreach (IGrouping<int, (PlanFinding f, int i)> cluster in causes.Select((f, i) => (f, i)).GroupBy(p => Find(p.i)))
        {
            FindingGroup group = new();
            foreach ((PlanFinding finding, int _) in cluster)
            {
                group.Add(finding, facts);
            }

            groups.Add(group);
        }

        // 2. Symptoms join the biggest cause that explains them. Loops and lookups go first:
        //    once they have joined, their loop is part of the group, which is what lets a
        //    spill above that loop find it.
        foreach (PlanFinding symptom in symptoms.OrderBy(SymptomOrder))
        {
            FindingGroup? home = groups
                .OrderByDescending(g => g.RawShare(facts))
                .FirstOrDefault(g => SymptomRelated(symptom, g, facts));

            if (home is null)
            {
                home = new FindingGroup();
                groups.Add(home);
            }

            home.Add(symptom, facts);
        }

        // 3. Run context stands alone.
        foreach (PlanFinding finding in informational)
        {
            FindingGroup group = new() { Informational = true };
            group.Add(finding, facts);
            groups.Add(group);
        }

        foreach (FindingGroup group in groups)
        {
            group.Primary = group.Findings
                .OrderBy(f => FixabilityRank(f.RuleId))
                .ThenByDescending(f => f.Severity)
                .ThenByDescending(f => f.ImpactFraction)
                .First();
        }

        ClaimShares(groups, facts);

        return groups
            .OrderBy(g => g.Informational)
            .ThenByDescending(g => g.Share)
            .ThenByDescending(g => g.Findings.Max(f => f.Severity))
            .ToList();
    }

    private static int SymptomOrder(PlanFinding finding) => finding.RuleId switch
    {
        "key-lookup-storm" => 0,
        "fat-inner-side-loop" => 1,
        "missing-index-merge" => 3,
        _ => 2,
    };

    /// <summary>
    /// The most fixable finding names the cause: a rewrite only touches the query text, an index
    /// is one script, statistics drift back, and an estimate origin is only a location.
    /// </summary>
    private static int FixabilityRank(string ruleId) => ruleId switch
    {
        "non-sargable-predicate" => 0,
        "key-lookup-storm" => 1,
        "residual-predicate-scan" => 2,
        "fat-inner-side-loop" => 3,
        "missing-index-merge" => 4,
        "implicit-conversion" => 5,
        "stale-statistics" => 6,
        "estimate-blowup-origin" => 7,
        "parameter-sniffing" => 8,
        "spill-to-tempdb" => 9,
        _ => 10,
    };

    private static bool CausesRelated(PlanFinding a, PlanFinding b, PlanFacts facts)
    {
        if (a.Nodes.Intersect(b.Nodes).Any())
        {
            return true;
        }

        if (TableLinkedRules.Contains(a.RuleId) && TableLinkedRules.Contains(b.RuleId)
            && a.Nodes.Select(facts.TableKey).OfType<string>()
                .Intersect(b.Nodes.Select(facts.TableKey).OfType<string>(), StringComparer.OrdinalIgnoreCase).Any())
        {
            return true;
        }

        // Sniffing reports the worst bad estimate, which is usually an ancestor that merely
        // inherited the origin's error — the same estimate either way.
        return (a.RuleId, b.RuleId) switch
        {
            ("parameter-sniffing", "estimate-blowup-origin") => OnSamePath(a, b, facts),
            ("estimate-blowup-origin", "parameter-sniffing") => OnSamePath(a, b, facts),
            _ => false,
        };
    }

    private static bool OnSamePath(PlanFinding a, PlanFinding b, PlanFacts facts) =>
        a.Nodes.Any(x => b.Nodes.Any(y => facts.IsAncestor(x, y) || facts.IsAncestor(y, x)));

    private static bool SymptomRelated(PlanFinding symptom, FindingGroup group, PlanFacts facts)
    {
        if (group.Findings.Count == 0)
        {
            return false;
        }

        if (symptom.Nodes.Any(group.Nodes.Contains))
        {
            return true;
        }

        switch (symptom.RuleId)
        {
            case "key-lookup-storm" or "fat-inner-side-loop":
                // A Nested Loops runs its inner side once per outer row: whatever made the outer
                // side return too many rows is why the inner side ran too many times.
                PlanNode? loop = symptom.RuleId == "fat-inner-side-loop"
                    ? symptom.Nodes.FirstOrDefault()
                    : symptom.Nodes.Select(facts.Parent).FirstOrDefault();
                return loop is { PhysicalOp: "Nested Loops", Children.Count: >= 2 }
                       && loop.Children[0].DescendantsAndSelf().Any(group.Nodes.Contains);

            case "missing-index-merge":
                return facts.MissingIndexTable(symptom) is { } table
                       && group.Nodes.Any(n => string.Equals(facts.TableKey(n), table, StringComparison.OrdinalIgnoreCase));

            default:
                // A spill or a cost surprise above the operator where the estimate went wrong is
                // working from that wrong number.
                List<PlanNode> origins = group.Nodes.Where(n => n.HasBadEstimate && !n.Children.Any(c => c.HasBadEstimate)).ToList();
                return symptom.Nodes.Any(s => origins.Any(o => facts.IsAncestor(s, o)));
        }
    }

    /// <summary>
    /// Each operator's share is counted once, by the biggest group that involves it, so the
    /// causes' shares add up to at most 1 however many findings point at the same operator.
    /// </summary>
    private static void ClaimShares(List<FindingGroup> groups, PlanFacts facts)
    {
        HashSet<PlanNode> claimed = new();
        foreach (FindingGroup group in groups.OrderBy(g => g.Informational).ThenByDescending(g => g.RawShare(facts)))
        {
            group.Share = Math.Min(1, group.Nodes.Where(claimed.Add).Sum(facts.NodeShare));
        }
    }

    private static RootCause ToRootCause(FindingGroup group, List<PlannedChange> changes, PlanFacts facts) => new()
    {
        PlainTitle = Narrative.CauseTitle(group, facts),
        TechnicalTitle = group.Primary.Title,
        Severity = group.Informational ? FindingSeverity.Info : group.Findings.Max(f => f.Severity),
        Share = group.Share,
        Primary = group.Primary,
        Symptoms = ShownSymptoms(group, facts),
        Changes = changes.Where(c => c.Groups.Contains(group)).Select(c => c.Change).ToList(),
        Nodes = group.Nodes.OrderBy(n => n.NodeId).ToList(),
    };

    /// <summary>
    /// Rules whose finding restates another finding on the same operator: the cost model
    /// disagreeing with the clock, the fat inner side of the loop that the lookup storm
    /// already names, and the index merge the proposed index already is. They still count as
    /// explained by the cause, but listing them makes one operator read as three problems.
    /// </summary>
    private static readonly HashSet<string> RestatingRules =
        new(StringComparer.Ordinal) { "cost-model-divergence", "fat-inner-side-loop", "missing-index-merge" };

    /// <summary>The order symptoms read in: the bad number, why it is bad, then what it caused.</summary>
    private static readonly string[] ShownSymptomOrder =
    [
        "estimate-blowup-origin", "stale-statistics", "parameter-sniffing", "implicit-conversion",
        "key-lookup-storm", "residual-predicate-scan", "spill-to-tempdb",
    ];

    private static List<Symptom> ShownSymptoms(FindingGroup group, PlanFacts facts)
    {
        List<PlanFinding> others = group.Findings.Where(f => !ReferenceEquals(f, group.Primary)).ToList();
        List<PlanFinding> shown = others.Where(f => !RestatingRules.Contains(f.RuleId)).ToList();

        // A cause made only of restatements still shows them rather than nothing.
        if (shown.Count == 0)
        {
            shown = others;
        }

        return shown
            .OrderBy(f => Array.IndexOf(ShownSymptomOrder, f.RuleId) is var i and >= 0 ? i : ShownSymptomOrder.Length)
            .Select(f => new Symptom(f, PlainLanguage.Title(f), Math.Min(1, f.Nodes.Distinct().Sum(facts.NodeShare))))
            .ToList();
    }

    // ---------------------------------------------------------------- changes

    /// <summary>A change plus the findings and groups it addresses, before it is flattened onto the causes.</summary>
    internal sealed record PlannedChange(ProposedChange Change, IReadOnlyList<PlanFinding> Addresses, IReadOnlySet<FindingGroup> Groups)
    {
        /// <summary>For the verdict: an index built from a lookup covers the query.</summary>
        public bool Covering { get; init; }

        /// <summary>How many index statements the script holds.</summary>
        public int Count { get; init; } = 1;
    }

    private static List<PlannedChange> BuildChanges(List<FindingGroup> groups, PlanFacts facts)
    {
        List<PlannedChange> changes = new();
        if (RewriteChange(groups, facts) is { } rewrite)
        {
            changes.Add(rewrite);
        }

        if (IndexChange(groups, facts) is { } index)
        {
            changes.Add(index);
        }

        if (StatisticsChange(groups, facts) is { } statistics)
        {
            changes.Add(statistics);
        }

        changes.AddRange(HintChanges(groups, changes, facts));

        return changes
            .OrderBy(c => c.Change.Safety)
            .ThenBy(c => c.Change.Kind switch
            {
                ChangeKind.QueryRewrite => 0,
                ChangeKind.Index => 1,
                ChangeKind.Statistics => 2,
                ChangeKind.Parameter => 3,
                _ => 4,
            })
            .ToList();
    }

    private static PlannedChange? RewriteChange(List<FindingGroup> groups, PlanFacts facts)
    {
        IReadOnlyList<SqlRewrite> rewrites = facts.Rewrites;
        if (rewrites.Count == 0)
        {
            return null;
        }

        // The rule's finding is about a node whose predicate names the rewritten column.
        List<PlanFinding> addressed = groups.SelectMany(g => g.Findings)
            .Where(f => f.RuleId == "non-sargable-predicate"
                        && rewrites.Any(r => f.Nodes.Any(n => PredicateMentions(n, ColumnRef.Parse(r.Column).Name))))
            .ToList();

        HashSet<FindingGroup> touched = groups.Where(g => g.Findings.Intersect(addressed).Any()).ToHashSet();
        if (touched.Count == 0)
        {
            touched = groups.Where(g => !g.Informational
                                        && rewrites.Any(r => g.Nodes.Any(n => facts.MatchesQualifier(n, ColumnRef.Parse(r.Column).Qualifier))))
                .ToHashSet();
        }

        if (touched.Count == 0 && groups.FirstOrDefault(g => !g.Informational) is { } first)
        {
            touched.Add(first);
        }

        bool allDates = rewrites.All(r => r.IsRange);
        string title = (allDates, rewrites.Count) switch
        {
            (true, 1) => "Rewrite the date filter",
            (true, _) => "Rewrite the date filters",
            (false, 1) => $"Rewrite the filter on {rewrites[0].Column}",
            _ => $"Rewrite {rewrites.Count} filters",
        };

        SqlRewrite earliest = rewrites.MinBy(r => r.Edit.Start)!;
        ProposedChange change = new()
        {
            Title = title,
            Kind = ChangeKind.QueryRewrite,
            Safety = ChangeSafety.QueryOnly,
            Edits = rewrites.Select(r => r.Edit).ToList(),
            Explanation = string.Join(" ", rewrites.Select(r => r.PlainReason).Distinct()),
            Line = facts.LineOf(earliest.Edit.Start),
            Resolves = addressed.Select(f => f.RuleId).Distinct().ToList(),
        };

        return new PlannedChange(change, addressed, touched);
    }

    private static bool PredicateMentions(PlanNode node, string column) =>
        (node.Predicate?.Contains(column, StringComparison.OrdinalIgnoreCase) ?? false)
        || (node.SeekPredicate?.Contains(column, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// A covering index for each lookup storm: keyed on what the outer seek filters by, then on
    /// the columns the rewrites turn into ranges, and including what the lookup went back for.
    /// With no lookup, the plan's own missing-index suggestions are merged per table instead.
    /// </summary>
    private static PlannedChange? IndexChange(List<FindingGroup> groups, PlanFacts facts)
    {
        List<PlanFinding> all = groups.SelectMany(g => g.Findings).ToList();
        List<CoveringIndex> designs = all
            .Where(f => f.RuleId == "key-lookup-storm" && f.Nodes.Count > 0)
            .Select(f => CoveringIndex.Design(f.Nodes[0], all, facts))
            .OfType<CoveringIndex>()
            .GroupBy(d => d.Script)
            .Select(g => g.First())
            .ToList();

        if (designs.Count > 0)
        {
            List<PlanFinding> addressed = designs.SelectMany(d => d.Addresses).Distinct().ToList();
            ProposedChange change = new()
            {
                Title = designs.Count == 1 ? "Add one index" : $"Add {designs.Count} indexes",
                Kind = ChangeKind.Index,
                Safety = ChangeSafety.ChangesDatabase,
                Script = string.Join(Environment.NewLine + Environment.NewLine, designs.Select(d => d.Script)),
                Explanation = string.Join(" ", designs.Select(d => d.Explanation)),
                Caveat = string.Join(" ", designs.Select(d => d.Caveat).Distinct()),
                Resolves = addressed.Select(f => f.RuleId).Distinct().ToList(),
            };

            return new PlannedChange(change, addressed, GroupsOf(addressed, groups)) { Covering = true, Count = designs.Count };
        }

        return MissingIndexChange(groups, all, facts);
    }

    private static PlannedChange? MissingIndexChange(List<FindingGroup> groups, List<PlanFinding> all, PlanFacts facts)
    {
        List<IGrouping<(string Schema, string Table), MissingIndexSuggestion>> suggestions = facts.Statement.MissingIndexes
            .GroupBy(m => (Schema: PlanFacts.Unbracket(m.Schema), Table: PlanFacts.Unbracket(m.Table)))
            .ToList();
        if (suggestions.Count == 0)
        {
            return null;
        }

        List<string> scripts = new();
        List<string> explanations = new();
        List<PlanFinding> addressed = new();
        HashSet<FindingGroup> touched = new();

        foreach (IGrouping<(string Schema, string Table), MissingIndexSuggestion> table in suggestions)
        {
            List<string> keys = table.SelectMany(m => m.EqualityColumns).Concat(table.SelectMany(m => m.InequalityColumns))
                .Select(PlanFacts.Unbracket)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            List<string> include = table.SelectMany(m => m.IncludedColumns)
                .Select(PlanFacts.Unbracket)
                .Where(c => !keys.Contains(c, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            string schema = string.IsNullOrEmpty(table.Key.Schema) ? "dbo" : table.Key.Schema;
            scripts.Add(CoveringIndex.BuildScript(schema, table.Key.Table, keys.Select(k => (k, false)).ToList(), include));
            double impact = table.Max(m => m.ImpactPercent);
            explanations.Add($"The engine itself reported that an index on {schema}.{table.Key.Table} "
                             + $"({string.Join(", ", keys)}) would cut about {impact.ToString("0", CultureInfo.InvariantCulture)}% of this query's estimated cost.");

            string tableKey = $"{schema}.{table.Key.Table}";
            List<PlanFinding> hits = all.Where(f =>
                    (f.RuleId == "missing-index-merge" && string.Equals(facts.MissingIndexTable(f), tableKey, StringComparison.OrdinalIgnoreCase))
                    || (f.RuleId == "residual-predicate-scan" && f.Nodes.Any(n => string.Equals(facts.TableKey(n), tableKey, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            addressed.AddRange(hits);
            touched.UnionWith(GroupsOf(hits, groups));
            touched.UnionWith(groups.Where(g => !g.Informational
                                                && g.Nodes.Any(n => string.Equals(facts.TableKey(n), tableKey, StringComparison.OrdinalIgnoreCase))));
        }

        if (scripts.Count == 0)
        {
            return null;
        }

        if (touched.Count == 0 && groups.FirstOrDefault(g => !g.Informational) is { } first)
        {
            touched.Add(first);
        }

        ProposedChange change = new()
        {
            Title = scripts.Count == 1 ? "Add one index" : $"Add {scripts.Count} indexes",
            Kind = ChangeKind.Index,
            Safety = ChangeSafety.ChangesDatabase,
            Script = string.Join(Environment.NewLine + Environment.NewLine, scripts),
            Explanation = string.Join(" ", explanations),
            Caveat = "Every insert, and every update to these columns, also has to write the new index — check how busy the table is first. "
                     + "This comes from the engine's own suggestion, so check it against the other queries on this table.",
            Resolves = addressed.Select(f => f.RuleId).Distinct().ToList(),
        };

        return new PlannedChange(change, addressed.Distinct().ToList(), touched) { Count = scripts.Count };
    }

    private static PlannedChange? StatisticsChange(List<FindingGroup> groups, PlanFacts facts)
    {
        List<PlanFinding> stale = groups.SelectMany(g => g.Findings).Where(f => f.RuleId == "stale-statistics").ToList();
        if (stale.Count == 0)
        {
            return null;
        }

        List<string> lines = new();
        List<string> explanations = new();
        List<PlanFinding> addressed = new();

        foreach (StatisticsUsage stats in facts.Statement.Summary.StatisticsUsed)
        {
            string schema = PlanFacts.Unbracket(stats.Schema);
            string table = PlanFacts.Unbracket(stats.Table);
            string name = PlanFacts.Unbracket(stats.StatisticsName);
            string label = $"{schema}.{table}.{name}".Trim('.');
            PlanFinding? finding = stale.FirstOrDefault(f => f.Title.Contains(label, StringComparison.OrdinalIgnoreCase));
            if (finding is null)
            {
                continue;
            }

            lines.Add($"UPDATE STATISTICS [{(schema.Length > 0 ? schema : "dbo")}].[{table}] [{name}];");
            addressed.Add(finding);

            // The estimate it fixes: origins in the same cause on the same table.
            FindingGroup group = groups.First(g => g.Findings.Contains(finding));
            string tableKey = $"{schema}.{table}".Trim('.');
            addressed.AddRange(group.Findings.Where(f => f.RuleId == "estimate-blowup-origin"
                                                         && f.Nodes.Any(n => string.Equals(facts.TableKey(n), tableKey, StringComparison.OrdinalIgnoreCase))));

            PlanNode? node = finding.Nodes.FirstOrDefault();
            string since = stats.LastUpdate is DateTime d ? $" was last refreshed on {d.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)} and" : string.Empty;
            string mods = stats.ModificationCount is long m ? $" {m.ToString("N0", CultureInfo.InvariantCulture)} rows have changed since" : " the data has changed since";
            string guess = node is { ActualRows: double actual }
                ? $", which is why the engine expected {PlanFacts.Count(node.EstimatedRowsTotal)} rows and got {PlanFacts.Count(actual)}"
                : string.Empty;
            explanations.Add($"{name}{since}{mods}{guess}.");
        }

        if (lines.Count == 0)
        {
            return null;
        }

        ProposedChange change = new()
        {
            Title = "Refresh statistics",
            Kind = ChangeKind.Statistics,
            Safety = ChangeSafety.ChangesDatabase,
            Script = string.Join(Environment.NewLine, lines),
            Explanation = string.Join(" ", explanations),
            Caveat = "This reads the table to rebuild the statistics; on a large table, run it at a quiet time or with a sample.",
            Resolves = addressed.Select(f => f.RuleId).Distinct().ToList(),
        };

        return new PlannedChange(change, addressed.Distinct().ToList(), GroupsOf(addressed, groups));
    }

    /// <summary>
    /// A memory-grant hint for a spill, but only when nothing else in the plan touches the
    /// cause it belongs to: a rewrite, an index or fresh statistics fix the estimate that sized
    /// the grant, which is better than overriding it.
    /// </summary>
    private static IEnumerable<PlannedChange> HintChanges(List<FindingGroup> groups, List<PlannedChange> changes, PlanFacts facts)
    {
        HashSet<PlanFinding> addressed = changes.SelectMany(c => c.Addresses).ToHashSet();
        HashSet<FindingGroup> covered = changes.SelectMany(c => c.Groups).ToHashSet();

        foreach (PlanFinding spill in groups.SelectMany(g => g.Findings).Where(f => f.RuleId == "spill-to-tempdb"))
        {
            FindingGroup group = groups.First(g => g.Findings.Contains(spill));
            if (addressed.Contains(spill) || covered.Contains(group))
            {
                continue;
            }

            string op = spill.Nodes.FirstOrDefault()?.PhysicalOp.ToLowerInvariant() ?? "operator";
            MemoryGrantInfo? grant = facts.Statement.Root.MemoryGrant;
            string detail = grant is { GrantedMemoryKb: double granted, MaxUsedMemoryKb: double used } && used > granted
                ? $"The {op} needed about {PlanFacts.Kb(used)} but was given {PlanFacts.Kb(granted)}, so it had to work on disk. "
                : $"The {op} ran out of the memory it was given and had to work on disk. ";

            ProposedChange change = new()
            {
                Title = $"Give the {op} more memory",
                Kind = ChangeKind.Hint,
                Safety = ChangeSafety.LastResort,
                Script = "OPTION (MIN_GRANT_PERCENT = 10)",
                Explanation = detail + "A minimum memory grant keeps it in memory; tune the percentage to the size you see here.",
                Caveat = "Every run of this query then reserves that memory, which can make other queries wait for theirs.",
                Resolves = [spill.RuleId],
            };

            yield return new PlannedChange(change, [spill], new HashSet<FindingGroup> { group });
        }
    }

    private static HashSet<FindingGroup> GroupsOf(IEnumerable<PlanFinding> findings, List<FindingGroup> groups) =>
        groups.Where(g => g.Findings.Intersect(findings).Any()).ToHashSet();

    // ---------------------------------------------------------------- estimate

    /// <summary>
    /// How much of an addressed group's work is expected to remain, by the best (lowest) rule it
    /// clears. These are <see cref="WhatIfEstimator"/>'s factors: a coarse direction-and-size
    /// guess, not a re-costing. A group with changes that clear none of its findings directly
    /// (they only fix the estimate it inherits) keeps the default 65%.
    /// </summary>
    private static double RetainedFraction(string ruleId) => ruleId switch
    {
        "key-lookup-storm" => 0.06,
        "residual-predicate-scan" => 0.15,
        "non-sargable-predicate" => 0.20,
        "fat-inner-side-loop" => 0.25,
        "implicit-conversion" => 0.35,
        "spill-to-tempdb" => 0.55,
        "stale-statistics" => 0.60,
        _ => 0.65,
    };

    /// <summary>
    /// Before is the statement's elapsed time (or estimated cost). After removes, for every group
    /// a change addresses, its share × (1 − retained fraction). Kept conservative in one more
    /// way: time spent waiting on other sessions' locks is not the plan's to give back, so it is
    /// held out of the reducible part and kept in After as-is.
    /// </summary>
    private static EstimatedOutcome Estimate(List<FindingGroup> groups, List<PlannedChange> changes, PlanFacts facts)
    {
        double before = facts.TotalTime ?? facts.Statement.Summary.TotalSubtreeCost;
        bool isTime = facts.TotalTime is not null;

        double reduction = 0.0;
        foreach (FindingGroup group in groups.Where(g => !g.Informational))
        {
            List<PlannedChange> groupChanges = changes.Where(c => c.Groups.Contains(group)).ToList();
            if (groupChanges.Count == 0)
            {
                continue;
            }

            List<string> resolved = groupChanges.SelectMany(c => c.Addresses).Where(group.Findings.Contains).Select(f => f.RuleId).ToList();
            double retained = resolved.Count == 0 ? RetainedFraction(string.Empty) : resolved.Min(RetainedFraction);
            reduction += group.Share * (1 - retained);
        }

        reduction = Math.Clamp(reduction, 0, 1);
        double held = isTime
            ? Math.Min(before, facts.Statement.Summary.Waits.Where(w => w.WaitType.StartsWith("LCK_", StringComparison.OrdinalIgnoreCase)).Sum(w => w.WaitTimeMs))
            : 0;
        double after = held + (before - held) * (1 - reduction);

        double rowsBefore = facts.DataAccessNodes.Sum(n => n.ActualRows ?? n.EstimatedRowsTotal);
        double? rowsAfter = null;

        // An index built from a lookup removes that lookup's reads outright; whatever the rewrites
        // narrow on top of that can't be known without running it, so this is an upper bound.
        double removed = changes.Where(c => c.Covering)
            .SelectMany(c => c.Addresses)
            .Where(f => f.RuleId == "key-lookup-storm")
            .SelectMany(f => f.Nodes.Take(1))
            .Distinct()
            .Sum(n => n.ActualRows ?? n.EstimatedRowsTotal);
        if (removed > 0)
        {
            rowsAfter = Math.Max(0, rowsBefore - removed);
        }

        return new EstimatedOutcome
        {
            Before = before,
            After = Math.Min(before, after),
            IsTime = isTime,
            RowsReadBefore = facts.DataAccessNodes.Count > 0 ? rowsBefore : null,
            RowsReadAfter = rowsAfter,
        };
    }

    // ---------------------------------------------------------------- covering index design

    /// <summary>One covering index for one lookup, with what it clears.</summary>
    private sealed record CoveringIndex(string Script, string Explanation, string Caveat, IReadOnlyList<PlanFinding> Addresses)
    {
        public static CoveringIndex? Design(PlanNode lookup, List<PlanFinding> findings, PlanFacts facts)
        {
            if (facts.Parent(lookup) is not { PhysicalOp: "Nested Loops", Children.Count: >= 2 } loop
                || lookup.ObjectTable is not string table)
            {
                return null;
            }

            (string Schema, string Table, string? Index) lookupObject = facts.Object(lookup);
            string? alias = lookup.ObjectAlias;
            PlanNode? seek = loop.Children[0].DescendantsAndSelf()
                .Where(n => PlanFacts.IsDataAccess(n) && string.Equals(n.ObjectTable, table, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(n => n.ActualRows ?? n.EstimatedRowsTotal)
                .FirstOrDefault();
            string tableKey = $"{lookupObject.Schema}.{table}";

            // The clustering key comes along in every nonclustered index for free.
            // A lookup seeks on the clustering key and nothing else, so every column its seek
            // predicate names is that key. Real captures print only the value side
            // ("[o].[OrderId]"), which has no comparison for ComparedColumns to find.
            List<string> clusterKey = PlanFacts.ComparedColumns(lookup.SeekPredicate, equalityOnly: true)
                .Concat(PlanFacts.PredicateColumns(lookup.SeekPredicate, alias, table))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Keys: what the outer side seeks on today. Showplan often prints only the value side
            // of a seek ("CONVERT_IMPLICIT(int,[@CustomerId],0)"), so fall back to the engine's
            // own equality suggestion for the table, then to the SQL's equality filters.
            List<string> equality = seek is null ? [] : PlanFacts.ComparedColumns(seek.SeekPredicate, equalityOnly: true);
            if (equality.Count == 0)
            {
                equality = facts.Statement.MissingIndexes
                    .Where(m => string.Equals(PlanFacts.Unbracket(m.Table), table, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(m => m.EqualityColumns)
                    .Select(PlanFacts.Unbracket)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (equality.Count == 0)
            {
                equality = facts.Sql.Equalities.Where(c => facts.MatchesQualifier(lookup, c.Qualifier)).Select(c => c.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            equality = equality.Where(c => !clusterKey.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            if (equality.Count == 0)
            {
                return null;
            }

            // Then the range columns the rewrites expose, or failing that the ORDER BY columns,
            // which is what lets the index hand rows back already sorted.
            List<OrderItem> orderBy = facts.Sql.OrderBy.Where(o => facts.MatchesQualifier(lookup, o.Column.Qualifier)).ToList();
            List<string> range = facts.Rewrites.Where(r => r.IsRange)
                .Select(r => ColumnRef.Parse(r.Column))
                .Where(c => facts.MatchesQualifier(lookup, c.Qualifier))
                .Select(c => c.Name)
                .ToList();
            if (range.Count == 0)
            {
                range = facts.Statement.MissingIndexes
                    .Where(m => string.Equals(PlanFacts.Unbracket(m.Table), table, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(m => m.InequalityColumns)
                    .Select(PlanFacts.Unbracket)
                    .ToList();
            }

            if (range.Count == 0 && orderBy.Count > 0 && orderBy.Count == facts.Sql.OrderBy.Count)
            {
                range = orderBy.Select(o => o.Column.Name).ToList();
            }

            List<string> keyNames = equality.Concat(range).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            List<(string Name, bool Descending)> keys = keyNames
                .Select(k => (Name: k, Descending: orderBy.Any(o => o.Descending && string.Equals(o.Column.Name, k, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            // INCLUDE: what the lookup fetched, what the residual predicates read, and what the
            // seek's own index already carried — minus the keys and the clustering key.
            List<string> include = lookup.OutputList.Select(c => ColumnRef.Parse(c).Name)
                .Concat(PlanFacts.PredicateColumns(lookup.Predicate, alias, table))
                .Concat(seek is null ? [] : PlanFacts.PredicateColumns(seek.Predicate, alias, table))
                .Concat(seek is null ? [] : seek.OutputList.Select(c => ColumnRef.Parse(c).Name))
                .Where(c => !keyNames.Contains(c, StringComparer.OrdinalIgnoreCase) && !clusterKey.Contains(c, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string script = BuildScript(lookupObject.Schema, table, keys, include);

            // The sort goes away when every ORDER BY column follows the equality keys in order.
            PlanNode? sort = facts.Ancestors(loop).FirstOrDefault(n => n.PhysicalOp == "Sort");
            List<string> afterEquality = keyNames.Skip(equality.Count).ToList();
            bool removesSort = sort is not null && orderBy.Count > 0 && orderBy.Count == facts.Sql.OrderBy.Count
                              && orderBy.Count <= afterEquality.Count
                              && orderBy.Select((o, i) => string.Equals(o.Column.Name, afterEquality[i], StringComparison.OrdinalIgnoreCase)).All(x => x);

            List<PlanFinding> addresses = findings.Where(f =>
                    (f.RuleId == "key-lookup-storm" && f.Nodes.Contains(lookup))
                    || (f.RuleId == "fat-inner-side-loop" && (f.Nodes.Contains(loop) || f.Nodes.Contains(lookup)))
                    || (f.RuleId == "missing-index-merge" && string.Equals(facts.MissingIndexTable(f), tableKey, StringComparison.OrdinalIgnoreCase))
                    || (removesSort && f.RuleId == "spill-to-tempdb" && f.Nodes.Contains(sort!)))
                .ToList();

            int executions = lookup.ActualExecutions ?? (int)Math.Round(lookup.EstimatedExecutions);
            StringBuilder explanation = new();
            explanation.Append("It holds every column this query reads")
                .Append(removesSort ? ", already in the order it returns them, so the " : ", so the ")
                .Append(PlanFacts.Count(executions)).Append(" lookups")
                .Append(removesSort ? " and the sort both go away." : " go away.");

            (string Schema, string Table, string? Index) seekObject = seek is null ? default : facts.Object(seek);
            if (seek is not null && seekObject.Index is { Length: > 0 } existing
                && !string.Equals(existing, lookupObject.Index, StringComparison.OrdinalIgnoreCase)
                && IndexNameKeys(existing, table) is { Count: > 0 } existingKeys
                && existingKeys.Count <= keyNames.Count
                && existingKeys.Select((k, i) => string.Equals(k, keyNames[i], StringComparison.OrdinalIgnoreCase)).All(x => x))
            {
                explanation.Append(CultureInfo.InvariantCulture, $" It also covers everything {existing} does, so that index can be dropped once nothing else uses it.");
            }

            List<string> columns = keyNames.Concat(include).ToList();
            string caveat = $"Every insert into {lookupObject.Schema}.{table}, and every update to {PlanFacts.JoinOr(columns)}, "
                         + "also has to write this index — check how busy the table is first.";

            return new CoveringIndex(script, explanation.ToString(), caveat, addresses);
        }

        public static string BuildScript(string schema, string table, IReadOnlyList<(string Name, bool Descending)> keys, IReadOnlyList<string> include)
        {
            string name = $"IX_{table}_{string.Join("_", keys.Select(k => k.Name))}";
            if (name.Length > 128)
            {
                name = name[..128];
            }

            StringBuilder sb = new();
            sb.Append("CREATE NONCLUSTERED INDEX [").Append(name).Append(']').Append(Environment.NewLine);
            sb.Append("ON [").Append(schema).Append("].[").Append(table).Append("] (");
            sb.Append(string.Join(", ", keys.Select(k => $"[{k.Name}]" + (k.Descending ? " DESC" : string.Empty))));
            sb.Append(')');
            if (include.Count > 0)
            {
                sb.Append(Environment.NewLine).Append("INCLUDE (").Append(string.Join(", ", include.Select(c => $"[{c}]"))).Append(')');
            }

            sb.Append(';');
            return sb.ToString();
        }

        /// <summary>
        /// An index named by convention (IX_Table_ColA_ColB) says what its keys are; that is the
        /// only way to know an existing index's full key from a plan, so anything else is not
        /// claimed as covered.
        /// </summary>
        private static List<string> IndexNameKeys(string index, string table)
        {
            string prefix = $"IX_{table}_";
            return index.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? index[prefix.Length..].Split('_', StringSplitOptions.RemoveEmptyEntries).ToList()
                : [];
        }
    }

    // ---------------------------------------------------------------- facts

    /// <summary>A column reference split into qualifier and name, brackets removed.</summary>
    internal readonly record struct ColumnRef(string Qualifier, string Name)
    {
        private static readonly Regex Part = new(@"\[(?<p>[^\]]+)\]|(?<p>[^.\s\[\]]+)", RegexOptions.CultureInvariant);

        public static ColumnRef Parse(string text)
        {
            List<string> parts = Part.Matches(text).Select(m => m.Groups["p"].Value).ToList();
            return parts.Count switch
            {
                0 => new ColumnRef(string.Empty, text),
                1 => new ColumnRef(string.Empty, parts[0]),
                _ => new ColumnRef(parts[^2], parts[^1]),
            };
        }
    }

    /// <summary>Everything the planner reads from the plan and the SQL, computed once.</summary>
    internal sealed class PlanFacts
    {
        private static readonly Regex Compared = new(@"\[(?<c>\w+)\]\s*(?<op>>=|<=|<>|!=|=|>|<)", RegexOptions.CultureInvariant);

        private readonly Dictionary<PlanNode, PlanNode> _parents = [];
        private readonly Dictionary<PlanNode, double> _shares = [];

        public PlanFacts(PlanStatement statement, string sql, SqlParserVersion? parserVersion)
        {
            Statement = statement;
            SourceSql = sql;
            Rewrites = SqlRewriter.FindSargableRewrites(sql, parserVersion);
            Sql = SqlFacts.Read(sql, parserVersion);

            foreach (PlanNode node in statement.AllNodes)
            {
                foreach (PlanNode child in node.Children)
                {
                    _parents[child] = node;
                }
            }

            DataAccessNodes = statement.AllNodes.Where(IsDataAccess).ToList();
            TotalTime = statement.Summary.QueryElapsedMs ?? statement.Root.ActualElapsedMs;
            ComputeShares();
        }

        public PlanStatement Statement { get; }

        public string SourceSql { get; }

        public IReadOnlyList<SqlRewrite> Rewrites { get; }

        public SqlFacts Sql { get; }

        public IReadOnlyList<PlanNode> DataAccessNodes { get; }

        /// <summary>Elapsed ms on an actual plan; null on an estimated one.</summary>
        public double? TotalTime { get; }

        public bool IsEstimated => TotalTime is null;

        public PlanNode? Parent(PlanNode node) => _parents.GetValueOrDefault(node);

        public IEnumerable<PlanNode> Ancestors(PlanNode node)
        {
            for (PlanNode? p = Parent(node); p is not null; p = Parent(p))
            {
                yield return p;
            }
        }

        public bool IsAncestor(PlanNode ancestor, PlanNode node) => Ancestors(node).Contains(ancestor);

        public double NodeShare(PlanNode node) => _shares.GetValueOrDefault(node);

        /// <summary>
        /// Each operator's own share of the statement, chosen so the shares partition it: own
        /// elapsed time is the operator's elapsed minus the sum of its children's (Showplan's
        /// elapsed is cumulative), with CPU used instead under parallelism where wall-clock
        /// doesn't add up, and own estimated cost on an estimated plan. Dividing by the larger of
        /// the statement total and the sum of the parts keeps the total at most 1 even when the
        /// counters are noisy.
        /// </summary>
        private void ComputeShares()
        {
            Func<PlanNode, double?> measure;
            if (!Statement.HasRuntimeStats)
            {
                measure = n => n.EstimatedSubtreeCost;
            }
            else if (Statement.AllNodes.Any(n => n.Parallel) && Statement.AllNodes.Any(n => n.ActualCpuMs is not null))
            {
                measure = n => n.ActualCpuMs;
            }
            else
            {
                measure = n => n.ActualElapsedMs;
            }

            Dictionary<PlanNode, double> own = Statement.AllNodes.ToDictionary(n => n, n =>
                Math.Max(0, (measure(n) ?? 0) - n.Children.Sum(c => measure(c) ?? 0)));
            double total = Math.Max(measure(Statement.Root) ?? 0, own.Values.Sum());
            if (total <= 0)
            {
                return;
            }

            foreach ((PlanNode node, double value) in own)
            {
                _shares[node] = value / total;
            }
        }

        public static bool IsDataAccess(PlanNode node) =>
            node.PhysicalOp != "Constant Scan"
            && (node.PhysicalOp.Contains("Scan", StringComparison.Ordinal)
                || node.PhysicalOp.Contains("Seek", StringComparison.Ordinal)
                || node.PhysicalOp.Contains("Lookup", StringComparison.Ordinal));

        /// <summary>The parts of <see cref="PlanNode.ObjectName"/> ("schema.table[ AS alias][.index]").</summary>
        public (string Schema, string Table, string? Index) Object(PlanNode node)
        {
            string name = node.ObjectName ?? string.Empty;
            string table = node.ObjectTable ?? string.Empty;
            int at = table.Length == 0 ? -1 : FindTable(name, table);
            if (at < 0)
            {
                return ("dbo", table, null);
            }

            string schema = at > 0 ? name[..(at - 1)] : "dbo";
            string rest = name[(at + table.Length)..];
            if (node.ObjectAlias is { Length: > 0 } alias && rest.StartsWith(" AS " + alias, StringComparison.Ordinal))
            {
                rest = rest[(4 + alias.Length)..];
            }

            string? index = rest.StartsWith('.') ? rest[1..] : null;
            return (schema, table, index);

            static int FindTable(string name, string table)
            {
                for (int i = name.IndexOf(table, StringComparison.Ordinal); i >= 0; i = name.IndexOf(table, i + 1, StringComparison.Ordinal))
                {
                    if (i == 0 || name[i - 1] == '.')
                    {
                        return i;
                    }
                }

                return -1;
            }
        }

        /// <summary>"schema.table" for an operator that touches a table, else null.</summary>
        public string? TableKey(PlanNode node) =>
            node.ObjectTable is null ? null : $"{Object(node).Schema}.{node.ObjectTable}";

        /// <summary>The table a missing-index-merge finding is about, read back from its title.</summary>
        public string? MissingIndexTable(PlanFinding finding) =>
            Statement.MissingIndexes.Select(m => m.DisplayTarget)
                .FirstOrDefault(t => finding.Title.Contains(t, StringComparison.OrdinalIgnoreCase));

        /// <summary>True when a column qualifier in the SQL refers to this operator's table.</summary>
        public bool MatchesQualifier(PlanNode node, string qualifier) =>
            qualifier.Length == 0
            || string.Equals(qualifier, node.ObjectAlias, StringComparison.OrdinalIgnoreCase)
            || string.Equals(qualifier, node.ObjectTable, StringComparison.OrdinalIgnoreCase);

        public int LineOf(int offset)
        {
            int line = 1;
            for (int i = 0; i < offset && i < SourceSql.Length; i++)
            {
                if (SourceSql[i] == '\n')
                {
                    line++;
                }
            }

            return line;
        }

        /// <summary>Column names immediately left of a comparison in a Showplan predicate string.</summary>
        public static List<string> ComparedColumns(string? predicate, bool equalityOnly)
        {
            if (string.IsNullOrEmpty(predicate))
            {
                return [];
            }

            return Compared.Matches(predicate)
                .Where(m => !equalityOnly || m.Groups["op"].Value == "=")
                .Select(m => m.Groups["c"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>Columns of one table named in a Showplan predicate ("… as [o].[OrderDate]").</summary>
        public static IEnumerable<string> PredicateColumns(string? predicate, string? alias, string table)
        {
            if (string.IsNullOrEmpty(predicate))
            {
                return [];
            }

            string owner = Regex.Escape(alias ?? table);
            return Regex.Matches(predicate, $@"\[{owner}\]\.\[(?<c>[^\]]+)\]", RegexOptions.IgnoreCase)
                .Select(m => m.Groups["c"].Value);
        }

        public static string Unbracket(string text) => text.Trim('[', ']');

        public static string Count(double value) => value.ToString("N0", CultureInfo.InvariantCulture);

        public static string Kb(double kb) => kb >= 1024
            ? (kb / 1024).ToString("0.#", CultureInfo.InvariantCulture) + " MB"
            : kb.ToString("N0", CultureInfo.InvariantCulture) + " KB";

        public static string JoinOr(IReadOnlyList<string> items) => items.Count switch
        {
            0 => string.Empty,
            1 => items[0],
            _ => string.Join(", ", items.Take(items.Count - 1)) + " or " + items[^1],
        };
    }
}
