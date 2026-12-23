using SqlPlanViz.Common;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>A check or builder that fails is named and logged, and a plan it couldn't check never reads as clean.</summary>
public sealed class UnfinishedAnalysisTests : IDisposable
{
    private readonly StorageTestFolder _folder = new();
    private readonly FixViewModel _fix;

    public UnfinishedAnalysisTests() => _fix = new FixViewModel(new ErrorLog(LogPath, TimeProvider.System));

    private string LogPath => _folder.PathOf(ErrorLog.FileName);

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void AFailingCheckIsReportedAndTheOthersStillRun()
    {
        PlanStatement statement = Statement(new StubRule("spill-to-tempdb", _ => throw new InvalidOperationException("boom")), new StubRule("wide-update", s => [Finding("wide-update", s.Root)]));

        Assert.Equal(["wide-update"], statement.Findings.Select(f => f.RuleId));
        UnfinishedCheck check = Assert.Single(statement.UnfinishedChecks);
        Assert.Equal("spills to tempdb", check.LooksFor);
        Assert.Equal("boom", check.Error.Message);
    }

    [Fact]
    public void EveryBuiltInCheckHasAPlainName() =>
        Assert.All(AntiPatternLibrary.All, info => Assert.NotEqual(info.RuleId, new UnfinishedCheck(info.RuleId, new InvalidOperationException()).LooksFor));

    [Fact]
    public void WhatACheckFoundBeforeItFailedIsKept()
    {
        PlanStatement statement = Statement(new StubRule("wide-update", FindOneThenFail));

        Assert.Single(statement.Findings);
        Assert.Single(statement.UnfinishedChecks);
    }

    [Fact]
    public void APlanWithAFailedCheckAndNoFindingsIsNotCalledClean()
    {
        PlanStatement statement = Statement(Failing("spill-to-tempdb"));

        Refresh(statement);

        Assert.Equal("This plan could not be fully checked.", _fix.Verdict);
        Assert.Equal("The checks that finished found no problem worth fixing.", _fix.Summary);
        Assert.Equal("The checks that finished found nothing in the available plan data.", _fix.NoFindingsText);
        Assert.Contains("The checks that finished found no", PlanNarrative.Generate(statement), StringComparison.Ordinal);
        Assert.Contains("- Could not check for: spills to tempdb", PlanNarrative.GenerateMarkdown(statement), StringComparison.Ordinal);
        Assert.Equal(
            "PlanLens couldn't check for spills to tempdb: that check stopped with an error. The details are in errors.log, in the data folder shown in Settings.",
            _fix.UnfinishedMessage);
    }

    [Fact]
    public void SeveralFailedChecksAreAllNamedAndLoggedOnce()
    {
        PlanStatement statement = Statement(Failing("spill-to-tempdb"), Failing("wide-update"));

        Refresh(statement);
        Refresh(statement);

        Assert.StartsWith("PlanLens couldn't check for spills to tempdb or changes that update many indexes: those checks stopped with an error.", _fix.UnfinishedMessage, StringComparison.Ordinal);
        string log = File.ReadAllText(LogPath);
        Assert.Equal(2, log.Split("The check \"spill-to-tempdb\" could not finish.").Length);
        Assert.Equal(2, log.Split("The check \"wide-update\" could not finish.").Length);
        Assert.Contains("boom", log, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMessageDoesNotPointAtALogThatCouldNotBeWritten()
    {
        File.WriteAllText(LogPath, string.Empty);
        StorageTestFolder.MakeReadOnly(LogPath);

        Refresh(Statement(Failing("spill-to-tempdb")));

        Assert.EndsWith("that check stopped with an error.", _fix.UnfinishedMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AFullyCheckedPlanSaysNothingExtra()
    {
        Refresh(Statement());

        Assert.False(_fix.HasUnfinishedMessage);
        Assert.Equal("Nothing in this plan needs changing.", _fix.Verdict);
        Assert.Equal("No diagnostic findings for the available plan data.", _fix.NoFindingsText);
        Assert.False(File.Exists(LogPath));
    }

    [Fact]
    public void AFixAndStepsThatCannotBeWorkedOutAreReported()
    {
        // A finding with no operator list breaks both the planner and the steps.
        Refresh(Statement(new StubRule("wide-update", _ => [Finding("wide-update", null)])));

        Assert.Equal("Could not work out a fix for this plan.", _fix.Verdict);
        Assert.Equal("Could not work out the steps for this plan.", _fix.NoStepsText);
        Assert.Equal(
            "The proposed fix could not be worked out. The steps SQL Server takes could not be worked out. The details are in errors.log, in the data folder shown in Settings.",
            _fix.UnfinishedMessage);
        Assert.Contains("NullReferenceException", File.ReadAllText(LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void AComparisonThatFailsIsReported()
    {
        Refresh(Statement());
        _fix.RecordApplied(_fix.Plan, [], "SELECT 1", "SELECT 1");

        // No summary: the re-planned statement's cost can't be read.
        Refresh(new PlanStatement { Root = Statement().Root, Summary = null!, RuleEngine = new RuleEngine([]) });

        Assert.False(_fix.HasOutcome);
        Assert.Contains("The plans before and after the change could not be compared.", _fix.UnfinishedMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void FindingsAreNotComparedWhenACheckFailed()
    {
        PlanStatement before = Statement(new StubRule("wide-update", s => [Finding("wide-update", s.Root)]));

        OutcomeComparison full = OutcomeComparison.Compare(before, Statement())!;
        OutcomeComparison partial = OutcomeComparison.Compare(before, Statement(Failing("wide-update")))!;

        Assert.Contains(full.Metrics, m => m.Label == "Findings");
        Assert.Contains("the finding cleared", full.Verdict, StringComparison.Ordinal);
        Assert.DoesNotContain(partial.Metrics, m => m.Label == "Findings");
        Assert.DoesNotContain("cleared", partial.Verdict, StringComparison.Ordinal);
    }

    private void Refresh(PlanStatement statement) =>
        _fix.Refresh(statement, "SELECT 1", null, new TuningSession(), null);

    private static PlanStatement Statement(params IPlanRule[] rules)
    {
        PlanStatement parsed = ShowplanParser.Parse(SampleLoader.Load(SampleLoader.OrdersActual)).Statements[0];
        return new PlanStatement
        {
            Summary = parsed.Summary,
            Root = parsed.Root,
            MissingIndexes = parsed.MissingIndexes,
            RuleEngine = new RuleEngine(rules),
        };
    }

    private static StubRule Failing(string ruleId) => new(ruleId, _ => throw new InvalidOperationException("boom"));

    private static IEnumerable<PlanFinding> FindOneThenFail(PlanStatement statement)
    {
        yield return Finding("wide-update", statement.Root);
        throw new InvalidOperationException("boom");
    }

    private static PlanFinding Finding(string ruleId, PlanNode? node) => new()
    {
        RuleId = ruleId,
        Title = "Made up",
        Severity = FindingSeverity.Warning,
        Confidence = FindingConfidence.High,
        Nodes = node is null ? null! : [node],
        Why = "Made up.",
    };

    private sealed class StubRule(string ruleId, Func<PlanStatement, IEnumerable<PlanFinding>> analyse) : IPlanRule
    {
        public string RuleId => ruleId;

        public IEnumerable<PlanFinding> Analyse(PlanStatement statement) => analyse(statement);
    }
}
