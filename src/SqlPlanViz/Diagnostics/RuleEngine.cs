using SqlPlanViz.Diagnostics.Rules;
using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>
/// Runs every <see cref="IPlanRule"/> over a statement and ranks the combined findings.
/// A rule that throws never breaks plan viewing or stops the others (tuning-roadmap.md ground
/// rules), but it is reported, so a plan it couldn't check isn't mistaken for a clean one.
/// </summary>
public sealed class RuleEngine
{
    /// <summary>
    /// Built-in rules, added here as each is implemented (tuning-roadmap.md Phase 2/3).
    /// </summary>
    private static readonly IReadOnlyList<IPlanRule> BuiltInRules =
    [
        new EstimateBlowupOriginRule(),
        new KeyLookupStormRule(),
        new ResidualPredicateScanRule(),
        new ImplicitConversionRule(),
        new SpillRule(),
        new NonSargablePredicateRule(),
        new ParameterSniffingRule(),
        new ParallelismSkewRule(),
        new StaleStatisticsRule(),
        new OptimizerGaveUpRule(),
        new FatInnerSideLoopRule(),
        new SpoolTrapRule(),
        new ScalarUdfRule(),
        new WaitDominatedRule(),
        new WideUpdateRule(),
        new MissingIndexMergeRule(),
        new CostModelDivergenceRule(),
    ];

    /// <summary>The engine with the built-in rules.</summary>
    public static RuleEngine BuiltIn { get; } = new();

    private readonly IReadOnlyList<IPlanRule> _rules;

    public RuleEngine(IEnumerable<IPlanRule>? rules = null)
    {
        _rules = rules?.ToList() ?? BuiltInRules;
    }

    /// <summary>
    /// The findings, ranked by <see cref="FindingSeverity"/>, then
    /// <see cref="PlanFinding.ImpactFraction"/>, then <see cref="FindingConfidence"/>, and the
    /// checks that couldn't finish.
    /// </summary>
    public RuleAnalysis Analyse(PlanStatement statement)
    {
        List<PlanFinding> findings = new();
        List<UnfinishedCheck> unfinished = new();
        foreach (IPlanRule rule in _rules)
        {
            try
            {
                findings.AddRange(rule.Analyse(statement));
            }
#pragma warning disable CA1031 // A rule can fail in any way on an odd plan. The others still run, and the page names the one that failed.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                unfinished.Add(new UnfinishedCheck(rule.RuleId, ex));
            }
        }

        List<PlanFinding> ranked = findings
            .OrderByDescending(f => f.Severity)
            .ThenByDescending(f => f.ImpactFraction)
            .ThenByDescending(f => f.Confidence)
            .ToList();
        return new RuleAnalysis(ranked, unfinished);
    }
}

/// <summary>What <see cref="RuleEngine.Analyse"/> found, and what it couldn't check.</summary>
public sealed record RuleAnalysis(IReadOnlyList<PlanFinding> Findings, IReadOnlyList<UnfinishedCheck> Unfinished);

/// <summary>A rule that threw, so the problem it looks for may be in the plan unreported.</summary>
public sealed record UnfinishedCheck(string RuleId, Exception Error)
{
    /// <summary>
    /// What the check looks for, in plain words that follow "couldn't check for". The anti-pattern
    /// names ("Function Fog") only make sense beside a finding.
    /// </summary>
    public string LooksFor => RuleId switch
    {
        "estimate-blowup-origin" => "wrong row estimates",
        "key-lookup-storm" => "repeated key lookups",
        "residual-predicate-scan" => "rows read and thrown away",
        "implicit-conversion" => "type conversions",
        "spill-to-tempdb" => "spills to tempdb",
        "non-sargable-predicate" => "filters that can't use an index",
        "parameter-sniffing" => "parameter sniffing",
        "parallelism-skew" => "uneven parallel work",
        "stale-statistics" => "out-of-date statistics",
        "optimizer-gave-up" => "planning that stopped early",
        "fat-inner-side-loop" => "expensive work repeated in a loop",
        "spool-trap" => "spools rebuilt many times",
        "scalar-udf" => "slow functions",
        "wait-dominated" => "time spent waiting",
        "wide-update" => "changes that update many indexes",
        "missing-index-merge" => "overlapping index suggestions",
        "cost-model-divergence" => "costs that don't match the measured time",
        _ => RuleId,
    };
}
