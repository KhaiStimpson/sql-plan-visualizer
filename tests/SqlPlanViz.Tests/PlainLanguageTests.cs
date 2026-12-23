using SqlPlanViz.Diagnostics;
using SqlPlanViz.Diagnostics.Rules;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// The Plain voice must cover every rule: a finding that falls through to its technical title
/// is exactly the "Sort spilled to tempdb" complaint this class exists to fix.
/// </summary>
public class PlainLanguageTests
{
    private static PlanStatement Load(string sample) =>
        ShowplanParser.Parse(SampleLoader.Load(sample)).Statements[0];

    private static readonly string[] BuiltInRuleIds =
    [
        "estimate-blowup-origin", "key-lookup-storm", "residual-predicate-scan", "implicit-conversion",
        "spill-to-tempdb", "non-sargable-predicate", "parameter-sniffing", "parallelism-skew",
        "stale-statistics", "optimizer-gave-up", "fat-inner-side-loop", "spool-trap", "scalar-udf",
        "wait-dominated", "wide-update", "missing-index-merge", "cost-model-divergence",
    ];

    /// <summary>Findings from the samples plus synthetic plans for the rules the samples don't trip.</summary>
    private static IEnumerable<(PlanFinding Finding, PlanStatement Statement)> AllFindings()
    {
        PlanStatement[] statements = new[]
        {
            Load(SampleLoader.NestedLoopLookupStorm),
            Load(SampleLoader.OrdersActual),
            Load(SampleLoader.OrdersEstimated),
            SyntheticNonSargable(),
            SyntheticResidual(),
            SyntheticSkew(),
            SyntheticSpool(),
            SyntheticUdf(),
            SyntheticWideUpdate(),
        };

        return statements.SelectMany(s => s.Findings.Select(f => (f, s)));
    }

    [Fact]
    public void Every_built_in_rule_is_covered_by_the_test_plans()
    {
        HashSet<string> covered = AllFindings().Select(p => p.Finding.RuleId).ToHashSet();
        Assert.All(BuiltInRuleIds, id => Assert.Contains(id, covered));
    }

    [Fact]
    public void Every_finding_gets_a_plain_title_and_why()
    {
        foreach ((PlanFinding? finding, PlanStatement? statement) in AllFindings())
        {
            string title = PlainLanguage.Title(finding);
            string why = PlainLanguage.Why(finding, statement);

            Assert.NotEqual(finding.Title, title);
            Assert.NotEqual(finding.Why, why);
            Assert.DoesNotContain("tempdb", title, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tempdb", why, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("—", title);
            Assert.True(char.IsUpper(title[0]) || char.IsDigit(title[0]), $"Sentence case: {title}");
            Assert.False(title.EndsWith('.'), $"Titles are headlines: {title}");
        }
    }

    [Fact]
    public void Lookup_storm_titles_use_the_real_numbers()
    {
        PlanStatement statement = Load(SampleLoader.NestedLoopLookupStorm);
        string TitleFor(string ruleId) => PlainLanguage.Title(statement.Findings.First(f => f.RuleId == ruleId));

        Assert.Equal("The sort ran out of memory and wrote to disk", TitleFor("spill-to-tempdb"));
        Assert.Equal("Went back to the Orders table 50,000 times, once per row", TitleFor("key-lookup-storm"));
        Assert.Equal("Expected 5 rows, got 50,000", TitleFor("estimate-blowup-origin"));
        Assert.Equal("The parameter's type doesn't match the column, so every row is converted", TitleFor("implicit-conversion"));
        Assert.Equal("SQL Server's row counts for Orders are out of date", TitleFor("stale-statistics"));
        Assert.Equal("Most of the time was spent waiting, not working", TitleFor("wait-dominated"));
    }

    [Fact]
    public void Spill_why_gives_memory_in_megabytes_and_the_cause()
    {
        PlanStatement statement = Load(SampleLoader.NestedLoopLookupStorm);
        PlanFinding spill = statement.Findings.First(f => f.RuleId == "spill-to-tempdb");

        Assert.StartsWith(
            "It was given 2 MB but needed about 9 MB, because SQL Server expected far fewer rows than arrived.",
            PlainLanguage.Why(spill, statement));
    }

    [Fact]
    public void Every_fix_gets_a_plain_summary()
    {
        foreach (Fix? fix in AllFindings().SelectMany(p => p.Finding.Fixes))
        {
            string plain = PlainLanguage.FixSummary(fix);
            Assert.NotEqual(fix.Summary, plain);
            Assert.DoesNotContain("tempdb", plain, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("Refresh the table's statistics",
            PlainLanguage.FixSummary(new Fix("Update statistics on dbo.Orders.IX.", "UPDATE STATISTICS ...", null, FixKind.Statistics)));
        Assert.Equal("Add an index that covers this query",
            PlainLanguage.FixSummary(new Fix("Create a covering index on dbo.Orders so this lookup is no longer needed.", null, "x", FixKind.Index)));
    }

    [Theory]
    [InlineData("datepart(YEAR,[SalesDb].[dbo].[Orders].[OrderDate] as [o].[OrderDate])=(2024)", "YEAR(o.OrderDate) = 2024")]
    [InlineData("CONVERT_IMPLICIT(int,[@CustomerId],0)", "@CustomerId")]
    [InlineData("[SalesDb].[dbo].[Orders].[OrderId] as [o].[OrderId]=[SalesDb].[dbo].[Orders].[OrderId] as [o].[OrderId]", "o.OrderId = o.OrderId")]
    [InlineData("[SalesDb].[dbo].[Orders].[OrderDate] as [o].[OrderDate]>='2024-01-01'", "o.OrderDate >= '2024-01-01'")]
    [InlineData("[SalesDb].[dbo].[Orders].[Status]=N'Open'", "Orders.Status = N'Open'")]
    [InlineData("(1)", "1")]
    [InlineData("CONVERT_IMPLICIT(nvarchar(4000),[dbo].[Orders].[OrderId],0)=[@p1]", "Orders.OrderId = @p1")]
    [InlineData("datepart(month,[o].[OrderDate])=(3)", "MONTH(o.OrderDate) = 3")]
    [InlineData("", "")]
    public void Prettify_turns_showplan_predicates_into_readable_sql(string predicate, string expected) =>
        Assert.Equal(expected, PlainLanguage.Prettify(predicate));

    [Fact]
    public void Prettify_joins_several_predicates_with_and() =>
        Assert.Equal("o.A = 1 AND o.B > 2",
            PlainLanguage.Prettify("[o].[A]=(1)" + Environment.NewLine + "[o].[B]>(2)"));

    [Fact]
    public void Glossary_has_the_core_terms()
    {
        Assert.InRange(PlainLanguage.Terms.Count, 18, 30);
        Assert.All(PlainLanguage.Terms, t => Assert.False(string.IsNullOrWhiteSpace(t.Plain)));
        Assert.Contains(PlainLanguage.Terms, t => t.Term == "tempdb");
        Assert.Contains(PlainLanguage.Terms, t => t.Term == "Key Lookup");
    }

    [Fact]
    public void TermsIn_matches_case_insensitively_and_prefers_the_longer_term()
    {
        List<string> terms = PlainLanguage.TermsIn("A clustered index scan, then a SPILL to TempDB.").Select(t => t.Term).ToList();

        Assert.Equal(["Clustered Index Scan", "spill", "tempdb"], terms);
        Assert.DoesNotContain("Index Scan", terms);
    }

    [Fact]
    public void TermsIn_reports_the_shorter_term_when_it_also_stands_alone()
    {
        List<string> terms = PlainLanguage.TermsIn("Non-sargable here; sargable there. Index Scan and Clustered Index Scan.")
            .Select(t => t.Term).ToList();

        Assert.Contains("non-sargable", terms);
        Assert.Contains("sargable", terms);
        Assert.Contains("Index Scan", terms);
        Assert.Contains("Clustered Index Scan", terms);
    }

    [Fact]
    public void TermsIn_finds_nothing_in_plain_text() =>
        Assert.Empty(PlainLanguage.TermsIn("Went back to the Orders table 50,000 times, once per row"));

    // ---- synthetic plans for rules the samples don't trip -----------------------------------

    private static PlanStatement Statement(PlanNode root, double cost = 10) => new()
    {
        Summary = new PlanSummary { TotalSubtreeCost = cost, StatementText = "SELECT 1" },
        Root = root,
    };

    private static PlanStatement SyntheticNonSargable() => Statement(new PlanNode
    {
        PhysicalOp = "Clustered Index Scan",
        LogicalOp = "Clustered Index Scan",
        ObjectName = "dbo.Orders AS o.PK_Orders",
        ObjectTable = "Orders",
        ObjectAlias = "o",
        Predicate = "YEAR([o].[OrderDate])=(2024)",
        EstimatedSubtreeCost = 10,
    });

    private static PlanStatement SyntheticResidual()
    {
        PlanNode scan = new()
        {
            PhysicalOp = "Clustered Index Scan",
            LogicalOp = "Clustered Index Scan",
            ObjectName = "dbo.Orders.PK_Orders",
            ObjectTable = "Orders",
            Predicate = "[dbo].[Orders].[Status]=N'Open'",
            ActualRows = 10_000,
            EstimatedRows = 10_000,
            EstimatedSubtreeCost = 9,
        };
        return Statement(new PlanNode
        {
            PhysicalOp = "Top",
            LogicalOp = "Top",
            ActualRows = 10,
            EstimatedRows = 10,
            EstimatedSubtreeCost = 10,
            Children = [scan],
        });
    }

    private static PlanStatement SyntheticSkew() => Statement(new PlanNode
    {
        PhysicalOp = "Clustered Index Scan",
        LogicalOp = "Clustered Index Scan",
        ObjectName = "dbo.Orders.PK_Orders",
        ObjectTable = "Orders",
        ActualRows = 1100,
        EstimatedRows = 1100,
        EstimatedSubtreeCost = 10,
        PerThread =
        [
            new ThreadRuntime(1, 1000, 100, 100),
            new ThreadRuntime(2, 50, 5, 5),
            new ThreadRuntime(3, 50, 5, 5),
        ],
    });

    private static PlanStatement SyntheticSpool() => Statement(new PlanNode
    {
        PhysicalOp = "Table Spool",
        LogicalOp = "Lazy Spool",
        ActualExecutions = 500,
        ActualRows = 500,
        EstimatedRows = 1,
        EstimatedExecutions = 500,
        EstimatedSubtreeCost = 10,
    });

    private static PlanStatement SyntheticUdf() => Statement(new PlanNode
    {
        PhysicalOp = "UDF",
        LogicalOp = "UDF",
        ObjectName = "dbo.fn_Total",
        EstimatedSubtreeCost = 10,
    });

    private static PlanStatement SyntheticWideUpdate()
    {
        static PlanNode Index(string name) => new()
        {
            PhysicalOp = "Index Update",
            LogicalOp = "Update",
            ObjectName = $"dbo.Orders.{name}",
            ObjectTable = "Orders",
            EstimatedOperatorCost = 1,
        };

        return Statement(new PlanNode
        {
            PhysicalOp = "Sequence",
            LogicalOp = "Sequence",
            EstimatedSubtreeCost = 10,
            Children = [Index("IX_A"), Index("IX_B"), Index("IX_C")],
        });
    }
}
