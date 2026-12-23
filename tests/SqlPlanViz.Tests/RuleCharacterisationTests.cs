using SqlPlanViz.Diagnostics;
using SqlPlanViz.Diagnostics.Rules;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// Locks in today's finding set for every rule against both samples, so a change in rule
/// behaviour fails loudly here rather than silently drifting (hot-path-plan.md Phase 0).
/// One method per <see cref="IPlanRule"/> in <see cref="RuleEngine"/>'s built-in list.
/// </summary>
public class RuleCharacterisationTests
{
    private static PlanStatement OrdersActual() =>
        ShowplanParser.Parse(SampleLoader.Load(SampleLoader.OrdersActual)).Statements[0];

    private static PlanStatement LookupStorm() =>
        ShowplanParser.Parse(SampleLoader.Load(SampleLoader.NestedLoopLookupStorm)).Statements[0];

    private static void AssertTitles(IPlanRule rule, PlanStatement statement, params string[] expectedTitles)
    {
        List<string> titles = rule.Analyse(statement).Select(f => f.Title).ToList();
        Assert.Equal(expectedTitles, titles);
    }

    [Fact]
    public void EstimateBlowupOrigin()
    {
        EstimateBlowupOriginRule rule = new();
        AssertTitles(rule, OrdersActual(),
            "Row estimate first goes wrong here — 206.4x under at the dbo.Orders AS o.PK_Orders");
        AssertTitles(rule, LookupStorm(),
            "Row estimate first goes wrong here — 10000x under at the dbo.Orders AS o.IX_Orders_CustomerId");
    }

    [Fact]
    public void KeyLookupStorm()
    {
        KeyLookupStormRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "Key Lookup storm on dbo.Orders AS o.PK_Orders — 50,000 executions");
    }

    [Fact]
    public void ResidualPredicateScan()
    {
        ResidualPredicateScanRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm());
    }

    [Fact]
    public void ImplicitConversion()
    {
        ImplicitConversionRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "Implicit conversion on CONVERT_IMPLICIT(int,[@CustomerId],0)");
    }

    [Fact]
    public void Spill()
    {
        SpillRule rule = new();
        AssertTitles(rule, OrdersActual(), "Sort spilled to tempdb");
        AssertTitles(rule, LookupStorm(), "Sort spilled to tempdb");
    }

    [Fact]
    public void NonSargablePredicate()
    {
        NonSargablePredicateRule rule = new();
        AssertTitles(rule, OrdersActual());

        // Showplan writes YEAR(o.OrderDate) as datepart(YEAR,…); the rule reads that form too.
        AssertTitles(rule, LookupStorm(),
            "Non-sargable predicate on dbo.Orders AS o.IX_Orders_CustomerId — YEAR() wrapping a column");
    }

    [Fact]
    public void ParameterSniffing()
    {
        ParameterSniffingRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "Parameter sniffing likely — @CustomerId compiled for a different value than it ran with");
    }

    [Fact]
    public void ParallelismSkew()
    {
        ParallelismSkewRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm());
    }

    [Fact]
    public void StaleStatistics()
    {
        StaleStatisticsRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "Stale statistics on dbo.Orders.IX_Orders_CustomerId — 812,400 modifications since last update");
    }

    [Fact]
    public void OptimizerGaveUp()
    {
        OptimizerGaveUpRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "Optimizer gave up early (TimeOut)");
    }

    [Fact]
    public void FatInnerSideLoop()
    {
        FatInnerSideLoopRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "Expensive inner side of Nested Loop — dbo.Orders AS o.PK_Orders runs 50,000 times");
    }

    [Fact]
    public void SpoolTrap()
    {
        SpoolTrapRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm());
    }

    [Fact]
    public void ScalarUdf()
    {
        ScalarUdfRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm());
    }

    [Fact]
    public void WaitDominated()
    {
        WaitDominatedRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "This is not a plan problem — most of the time was spent waiting");
    }

    [Fact]
    public void WideUpdate()
    {
        WideUpdateRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm());
    }

    [Fact]
    public void MissingIndexMerge()
    {
        MissingIndexMergeRule rule = new();
        AssertTitles(rule, OrdersActual());
        AssertTitles(rule, LookupStorm(),
            "2 overlapping index suggestions on dbo.Orders can merge into one");
    }
}
