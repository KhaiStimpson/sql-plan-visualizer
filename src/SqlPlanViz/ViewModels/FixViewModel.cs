using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SqlPlanViz.Common;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Editing;
using SqlPlanViz.Model;

namespace SqlPlanViz.ViewModels;

/// <summary>How findings are explained: plain sentences by default, the engine's words one click away.</summary>
public enum ExplanationVoice
{
    Plain,
    Technical,
}

/// <summary>
/// The Fix view, the Causes and Steps tabs and the result card (fix-first redesign): a plain
/// verdict, the root causes with shares that add up, the change set as real diffs against the
/// user's SQL, SQL Server's work as numbered steps, and — once a change has been applied and
/// re-planned — what actually changed.
///
/// Free of WinUI types. The page renders it and owns the editor; this decides what is true.
/// </summary>
public sealed partial class FixViewModel : ObservableObject
{
    private PlanStatement? _statement;
    private string _sql = string.Empty;
    private SqlParserVersion? _parserVersion;
    private PlanStatement? _baseline;
    private PlanStatement? _current;
    private string? _baselineSql;
    private PlanStatement? _lastRefreshedCurrent;
    private readonly ErrorLog _log;
    private readonly SortedDictionary<Builder, string> _failures = [];

    /// <summary>False once a failure couldn't be written to the log.</summary>
    private bool _logged = true;

    public FixViewModel(ErrorLog log) => _log = log;

    /// <summary>The parts of the analysis built here, in the order their failures are listed.</summary>
    private enum Builder
    {
        Fix,
        Steps,
        Comparison,
    }

    [ObservableProperty]
    private FixPlan _plan = FixPlan.Empty;

    [ObservableProperty]
    private OutcomeComparison? _outcome;

    /// <summary>The plan on screen when a fix was first applied: the result card's "before".</summary>
    private PlanStatement? _applyBaseline;

    private string? _applyBaselineSql;

    /// <summary>True once a fix has been applied and its "before" plan recorded.</summary>
    public bool HasApplyBaseline => _applyBaseline is not null;

    /// <summary>"Applied to the editor. Connect to re-plan and measure." and similar notes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string? _statusMessage;

    /// <summary>A script or re-plan failure, shown as a crit callout in the Fix view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string? _errorMessage;

    /// <summary>The checks and other analysis that failed on the plan on screen, in plain words.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnfinishedMessage))]
    private string? _unfinishedMessage;

    /// <summary>What "Did this help?" recorded, once answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGiveFeedback))]
    private string? _feedbackMessage;

    public ObservableCollection<FixChangeItem> Changes { get; } = [];

    public ObservableCollection<RootCauseItem> Causes { get; } = [];

    public ObservableCollection<StepItem> TodaySteps { get; } = [];

    public ObservableCollection<StepItem> AfterSteps { get; } = [];

    public ObservableCollection<OutcomeMetricItem> OutcomeMetrics { get; } = [];

    public ObservableCollection<EstimateBarItem> EstimateBars { get; } = [];

    public string Verdict => Plan.Verdict;

    public string Summary => Plan.Summary;

    public bool HasChanges => Changes.Count > 0;

    public bool HasNoChanges => Changes.Count == 0;

    /// <summary>The Fix rail item's count: how many changes are proposed.</summary>
    public string ChangeCountText => Changes.Count > 0 ? Changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;

    /// <summary>The Fix pane header's facts: "3 changes · built from your SQL".</summary>
    public string Facts => _statement is null
        ? string.Empty
        : Changes.Count switch
        {
            0 => "No changes proposed",
            1 => "1 change · built from your SQL",
            var n => $"{n} changes · built from your SQL",
        };

    public bool HasQueryRewrite => Plan.Changes.Any(IsApplicableRewrite);

    public bool HasDatabaseChanges => Plan.Changes.Any(IsDatabaseScript);

    /// <summary>"Apply and re-plan" has something to do: a rewrite, a script, or both.</summary>
    public bool CanApply => HasQueryRewrite || HasDatabaseChanges;

    public bool HasCauses => Causes.Count > 0;

    public bool HasNoCauses => Causes.Count == 0;

    public bool HasTodaySteps => TodaySteps.Count > 0;

    public bool HasNoTodaySteps => TodaySteps.Count == 0;

    public bool HasAfterSteps => AfterSteps.Count > 0;

    public bool HasOutcome => Outcome is not null;

    /// <summary>The "What changes" estimate bars show until a real comparison replaces them.</summary>
    public bool ShowEstimate => Outcome is null && EstimateBars.Count > 0;

    public bool IsMeasuredOutcome => Outcome?.IsMeasured == true;

    public bool IsEstimatedOutcome => Outcome is { IsMeasured: false };

    public string OutcomeVerdict => Outcome?.Verdict ?? string.Empty;

    public OutcomeDirection OutcomeDirection => Outcome?.Direction ?? OutcomeDirection.Same;

    /// <summary>The direction as a word, never colour alone.</summary>
    public string OutcomeDirectionWord => OutcomeDirection switch
    {
        OutcomeDirection.Better => "Better",
        OutcomeDirection.Worse => "Worse",
        _ => "No change",
    };

    public string OutcomeLabel => Outcome is null
        ? string.Empty
        : Outcome.IsMeasured ? "Measured" : "Estimated · run for actual to measure";

    public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);

    public bool HasErrorMessage => !string.IsNullOrEmpty(ErrorMessage);

    public bool HasUnfinishedMessage => !string.IsNullOrEmpty(UnfinishedMessage);

    /// <summary>The Causes tab with no findings: only a full set of checks can call the plan clean.</summary>
    public string NoFindingsText => _statement?.UnfinishedChecks.Count > 0
        ? "The checks that finished found nothing in the available plan data."
        : "No diagnostic findings for the available plan data.";

    public string NoStepsText => _failures.ContainsKey(Builder.Steps)
        ? "Could not work out the steps for this plan."
        : "No steps to show for this plan.";

    /// <summary>The editor text before the last apply, for Revert.</summary>
    public string? TextBeforeApply { get; private set; }

    /// <summary>The editor text the last apply produced; Revert undoes only while it is still there.</summary>
    public string? TextAfterApply { get; private set; }

    /// <summary>The primary findings of the causes the last apply addressed, for "Did this help?".</summary>
    public IReadOnlyList<PlanFinding> AppliedFindings { get; private set; } = [];

    public bool CanRevert => TextBeforeApply is not null;

    public bool CanGiveFeedback => HasOutcome && AppliedFindings.Count > 0 && FeedbackMessage is null;

    /// <summary>
    /// Rebuilds everything from the statement on screen, the SQL its edits should apply to and
    /// the tuning session's before/after. Cheap enough to call on every re-plan and pin.
    /// </summary>
    public void Refresh(PlanStatement? statement, string? sql, SqlParserVersion? parserVersion, TuningSession session, string? baselineSql)
    {
        _statement = statement;
        _sql = sql ?? statement?.Summary.StatementText ?? string.Empty;
        _parserVersion = parserVersion;
        // The result card proves a fix, so its "before" is the plan that was on screen when the
        // fix was applied, never the session's pinned baseline: that may be a .sqlplan file
        // from another server, and comparing a live run against it claims a speed-up nobody
        // made.
        bool hasApplyComparison = _applyBaseline is not null
                                 && statement is not null
                                 && !ReferenceEquals(statement, _applyBaseline);
        _baseline = hasApplyComparison ? _applyBaseline : null;
        _current = hasApplyComparison ? statement : null;
        _baselineSql = hasApplyComparison ? _applyBaselineSql : baselineSql;

        // A new plan on screen means the last note ("Applied to the editor…") has been acted on.
        if (!ReferenceEquals(_lastRefreshedCurrent, session.Current))
        {
            _lastRefreshedCurrent = session.Current;
            StatusMessage = null;
            ErrorMessage = null;
        }

        _failures.Clear();
        _logged = true;
        FixPlan plan = statement is null ? FixPlan.Empty with { Verdict = string.Empty, Summary = string.Empty } : BuildPlan(statement, _sql, parserVersion);

        IReadOnlyList<ExecutionStep> today;
        IReadOnlyList<ExecutionStep> after = [];
        OutcomeComparison? outcome = null;
        if (_baseline is not null && _current is not null)
        {
            today = BuildSteps(_baseline, _baselineSql ?? _baseline.Summary.StatementText, parserVersion);
            after = BuildSteps(_current, _sql, parserVersion);
            outcome = Compare(_baseline, _current);
        }
        else
        {
            today = statement is null ? [] : BuildSteps(statement, _sql, parserVersion);
        }

        Show(plan, statement, today, after, outcome);
    }

    /// <summary>
    /// The plan rebuilt against <paramref name="currentSql"/> — what the editor holds right
    /// now — so every edit offset is valid at the moment it is applied.
    /// </summary>
    public FixPlan RebuildFor(string currentSql)
    {
        if (_statement is null)
        {
            return FixPlan.Empty;
        }

        _sql = currentSql;
        _failures.Remove(Builder.Fix);
        FixPlan plan = BuildPlan(_statement, currentSql, _parserVersion);
        Show(plan, _statement, [.. TodaySteps.Select(s => s.Step)], [.. AfterSteps.Select(s => s.Step)], Outcome);
        return plan;
    }

    /// <summary>Re-creates the items so theme-dependent brushes bound to them are re-evaluated.</summary>
    public void RefreshTheme() =>
        Show(Plan, _statement, [.. TodaySteps.Select(s => s.Step)], [.. AfterSteps.Select(s => s.Step)], Outcome);

    /// <summary>The query rewrites an apply would make, in plan order.</summary>
    public static IReadOnlyList<ProposedChange> Rewrites(FixPlan plan) => plan.Changes.Where(IsApplicableRewrite).ToList();

    /// <summary>The database scripts (indexes, statistics) an apply would run.</summary>
    public static IReadOnlyList<ProposedChange> DatabaseScripts(FixPlan plan) => plan.Changes.Where(IsDatabaseScript).ToList();

    /// <summary>Records an apply so Revert and "Did this help?" know what it did.</summary>
    public void RecordApplied(FixPlan plan, IReadOnlyCollection<ProposedChange> applied, string textBefore, string? textAfter)
    {
        // Only the first apply in a run of applies sets the "before": applying the remaining
        // changes later should still be measured against the original plan.
        if (_applyBaseline is null)
        {
            _applyBaseline = _statement;
            _applyBaselineSql = textBefore;
        }

        TextBeforeApply = textAfter is null ? null : textBefore;
        TextAfterApply = textAfter;

        List<RootCause> causes = plan.Causes.Where(cause => cause.Changes.Any(applied.Contains)).ToList();
        if (causes.Count == 0)
        {
            causes = [.. plan.Causes];
        }

        AppliedFindings = causes.Select(c => c.Primary).ToList();
        FeedbackMessage = null;
        OnPropertyChanged(nameof(CanRevert));
        OnPropertyChanged(nameof(CanGiveFeedback));
    }

    /// <summary>Forgets the last apply: after Revert, or when a different plan is opened.</summary>
    public void ClearApplied()
    {
        _applyBaseline = null;
        _applyBaselineSql = null;
        TextBeforeApply = null;
        TextAfterApply = null;
        AppliedFindings = [];
        FeedbackMessage = null;
        StatusMessage = null;
        ErrorMessage = null;
        OnPropertyChanged(nameof(CanRevert));
        OnPropertyChanged(nameof(CanGiveFeedback));
    }

    private static bool IsApplicableRewrite(ProposedChange change) =>
        change.Kind == ChangeKind.QueryRewrite && change.Edits.Count > 0;

    private static bool IsDatabaseScript(ProposedChange change) =>
        change.Kind is ChangeKind.Index or ChangeKind.Statistics && !string.IsNullOrWhiteSpace(change.Script);

    private void Show(FixPlan plan, PlanStatement? statement, IReadOnlyList<ExecutionStep> today, IReadOnlyList<ExecutionStep> after, OutcomeComparison? outcome)
    {
        Plan = plan;
        Outcome = outcome;
        UnfinishedMessage = DescribeUnfinished();

        Changes.Clear();
        int number = 1;
        foreach (ProposedChange change in plan.Changes)
        {
            Changes.Add(new FixChangeItem(change, number++, plan.SourceSql));
        }

        bool isTime = statement?.HasRuntimeStats == true;
        Causes.Clear();
        number = 1;
        foreach (RootCause cause in plan.Causes)
        {
            Causes.Add(new RootCauseItem(cause, number++, isTime));
        }

        TodaySteps.Clear();
        foreach (ExecutionStep step in today)
        {
            TodaySteps.Add(new StepItem(step, "TodayStep"));
        }

        AfterSteps.Clear();
        foreach (ExecutionStep step in after)
        {
            AfterSteps.Add(new StepItem(step, "AfterStep"));
        }

        OutcomeMetrics.Clear();
        foreach (OutcomeMetric metric in outcome?.Metrics ?? [])
        {
            OutcomeMetrics.Add(new OutcomeMetricItem(metric));
        }

        EstimateBars.Clear();
        if (plan.Estimate is { } estimate && plan.HasChanges)
        {
            Func<double, string> format = estimate.IsTime ? (Func<double, string>)Format.Milliseconds : Format.Cost;
            EstimateBars.Add(new EstimateBarItem(estimate.IsTime ? "Time" : "Cost", estimate.Before, estimate.After, format));
            if (estimate.RowsReadBefore is double rowsBefore && estimate.RowsReadAfter is double rowsAfter)
            {
                EstimateBars.Add(new EstimateBarItem("Rows read", rowsBefore, rowsAfter, Format.Rows));
            }
        }

        OnPropertyChanged(nameof(Verdict));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(HasNoChanges));
        OnPropertyChanged(nameof(ChangeCountText));
        OnPropertyChanged(nameof(Facts));
        OnPropertyChanged(nameof(HasQueryRewrite));
        OnPropertyChanged(nameof(HasDatabaseChanges));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(HasCauses));
        OnPropertyChanged(nameof(HasNoCauses));
        OnPropertyChanged(nameof(HasTodaySteps));
        OnPropertyChanged(nameof(HasNoTodaySteps));
        OnPropertyChanged(nameof(NoStepsText));
        OnPropertyChanged(nameof(NoFindingsText));
        OnPropertyChanged(nameof(HasAfterSteps));
        OnPropertyChanged(nameof(HasOutcome));
        OnPropertyChanged(nameof(ShowEstimate));
        OnPropertyChanged(nameof(IsMeasuredOutcome));
        OnPropertyChanged(nameof(IsEstimatedOutcome));
        OnPropertyChanged(nameof(OutcomeVerdict));
        OnPropertyChanged(nameof(OutcomeDirection));
        OnPropertyChanged(nameof(OutcomeDirectionWord));
        OnPropertyChanged(nameof(OutcomeLabel));
        OnPropertyChanged(nameof(CanGiveFeedback));
    }

    // The domain builders are separate work; a failure in one must cost its surface, not the app.
    private FixPlan BuildPlan(PlanStatement statement, string sql, SqlParserVersion? parserVersion)
    {
        try
        {
            return FixPlanner.Build(statement, sql, parserVersion);
        }
#pragma warning disable CA1031 // It can fail in any way on an odd plan. The page says so, and the detail goes to errors.log.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ReportFailure(Builder.Fix, "The proposed fix could not be worked out.", ex);
            return FixPlan.Failed with { SourceSql = sql };
        }
    }

    private IReadOnlyList<ExecutionStep> BuildSteps(PlanStatement statement, string? sql, SqlParserVersion? parserVersion)
    {
        try
        {
            return ExecutionSteps.Build(statement, sql, parserVersion);
        }
#pragma warning disable CA1031 // It can fail in any way on an odd plan. The page says so, and the detail goes to errors.log.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ReportFailure(Builder.Steps, "The steps SQL Server takes could not be worked out.", ex);
            return [];
        }
    }

    private OutcomeComparison? Compare(PlanStatement before, PlanStatement after)
    {
        try
        {
            return OutcomeComparison.Compare(before, after);
        }
#pragma warning disable CA1031 // It can fail in any way on an odd plan. The page says so, and the detail goes to errors.log.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ReportFailure(Builder.Comparison, "The plans before and after the change could not be compared.", ex);
            return null;
        }
    }

    private void ReportFailure(Builder builder, string problem, Exception exception)
    {
        _failures[builder] = problem;
        _logged &= _log.Write(problem, exception);
    }

    /// <summary>Names what couldn't finish for the plans on screen, or null when everything did.</summary>
    private string? DescribeUnfinished()
    {
        List<UnfinishedCheck> checks = new[] { _statement, _baseline }
            .SelectMany(s => s?.UnfinishedChecks ?? [])
            .DistinctBy(c => c.RuleId)
            .ToList();
        foreach (UnfinishedCheck check in checks)
        {
            _logged &= _log.Write($"The check \"{check.RuleId}\" could not finish.", check.Error);
        }

        List<string> problems = new();
        if (checks.Count == 1)
        {
            problems.Add($"PlanLens couldn't check for {checks[0].LooksFor}: that check stopped with an error.");
        }
        else if (checks.Count > 1)
        {
            string all = string.Join(", ", checks.SkipLast(1).Select(c => c.LooksFor));
            problems.Add($"PlanLens couldn't check for {all} or {checks[^1].LooksFor}: those checks stopped with an error.");
        }

        problems.AddRange(_failures.Values);
        if (problems.Count == 0)
        {
            return null;
        }

        if (_logged)
        {
            problems.Add($"The details are in {ErrorLog.FileName}, in the data folder shown in Settings.");
        }

        return string.Join(" ", problems);
    }
}

/// <summary>One proposed change as a card: title, safety in words, its line, and the diff.</summary>
public sealed class FixChangeItem
{
    public FixChangeItem(ProposedChange change, int number, string sourceSql)
    {
        Change = change;
        Number = number;
        DiffLines = change.Kind == ChangeKind.QueryRewrite
            ? FixDiff.ForEdits(sourceSql, change.Edits)
            : FixDiff.ForScript(change.Script);
    }

    public ProposedChange Change { get; }

    public int Number { get; }

    public string Title => Change.Title;

    public ChangeSafety Safety => Change.Safety;

    /// <summary>The safety as words; the colour only reinforces them.</summary>
    public string SafetyWord => Change.Safety switch
    {
        ChangeSafety.QueryOnly => "Safe · query only",
        ChangeSafety.ChangesDatabase => "Changes the database",
        _ => "Hint · last resort",
    };

    public string LineText => Change.Line is int line ? $"line {line}" : string.Empty;

    public bool HasLine => Change.Line is not null;

    public IReadOnlyList<DiffLine> DiffLines { get; }

    public bool HasDiff => DiffLines.Count > 0;

    public string Explanation => Change.Explanation;

    public string Caveat => Change.Caveat ?? string.Empty;

    public bool HasCaveat => !string.IsNullOrWhiteSpace(Change.Caveat);

    /// <summary>Stable, unique accessible name for this card's Copy button.</summary>
    public string CopyName => $"Copy change {Number}: {Title}";

    public string CopyAutomationId => $"CopyChange{Number}";

    public string DiffName => $"Change {Number} diff";
}

/// <summary>One root cause in the Causes tab: what is wrong, its share, and what it explains.</summary>
public sealed class RootCauseItem
{
    public RootCauseItem(RootCause cause, int number, bool isTime)
    {
        Cause = cause;
        Number = number;
        ShareText = cause.Share > 0 ? $"{Format.Percent(cause.Share)} of {(isTime ? "time" : "cost")}" : string.Empty;
        Symptoms = cause.Symptoms
            .Select((s, i) => new SymptomItem($"{i + 1}.", s.PlainTitle, s.Share > 0 ? Format.Percent(s.Share) : string.Empty))
            .ToList();

        string technical = string.Join(
            " ",
            new[] { cause.TechnicalTitle, cause.Primary.Title }.Concat(cause.Symptoms.Select(s => s.Finding.Title)));
        IReadOnlyList<GlossaryTerm> terms;
        try
        {
            terms = PlainLanguage.TermsIn(technical);
        }
#pragma warning disable CA1031 // The glossary is an extra, so no failure in it may hide the cause it belongs to.
        catch (Exception)
#pragma warning restore CA1031
        {
            terms = [];
        }

        Terms = terms
            .DistinctBy(t => t.Term, StringComparer.OrdinalIgnoreCase)
            .Select(t => new TermItem(t.Term, t.Plain, $"Cause{number}Term-{t.Term.Replace(' ', '-')}"))
            .ToList();
    }

    public RootCause Cause { get; }

    public int Number { get; }

    public FindingSeverity Severity => Cause.Severity;

    public string SeverityWord => Cause.Severity switch
    {
        FindingSeverity.Critical => "Critical",
        FindingSeverity.Warning => "Warning",
        _ => "Info",
    };

    public string PlainTitle => Cause.PlainTitle;

    public string TechnicalTitle => Cause.TechnicalTitle;

    /// <summary>"98% of time", or "of cost" on an estimated plan.</summary>
    public string ShareText { get; }

    public IReadOnlyList<SymptomItem> Symptoms { get; }

    public bool HasSymptoms => Symptoms.Count > 0;

    public string SymptomsHeading => Symptoms.Count == 1 ? "Causes 1 symptom:" : $"Causes {Symptoms.Count} symptoms:";

    public IReadOnlyList<TermItem> Terms { get; }

    public bool HasTerms => Terms.Count > 0;

    /// <summary>The operator "Show in plan" selects: the cause's own, else its primary finding's.</summary>
    public PlanNode? PrimaryNode => Cause.Nodes.FirstOrDefault() ?? Cause.Primary.Nodes.FirstOrDefault();

    public bool HasNode => PrimaryNode is not null;

    public string ShowInPlanName => $"Show cause {Number} in plan";

    public string ShowInPlanAutomationId => $"ShowCause{Number}InPlan";
}

public sealed record SymptomItem(string Number, string PlainTitle, string ShareText);

/// <summary>A technical term from a cause's text, with its plain meaning for the tooltip.</summary>
public sealed record TermItem(string Term, string Plain, string AutomationId);

/// <summary>One numbered step of what SQL Server does.</summary>
public sealed class StepItem
{
    public StepItem(ExecutionStep step, string idPrefix)
    {
        Step = step;
        AutomationId = $"{idPrefix}{step.Number}";
    }

    public ExecutionStep Step { get; }

    public string Number => Step.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string Sentence => Step.Sentence;

    /// <summary>The small second line: "Index Seek on IX_Orders_CustomerId · line 4".</summary>
    public string Detail => Step.Line is int line ? $"{Step.Technical} · line {line}" : Step.Technical;

    public string TimeText => Step.TimeMs is double ms
        ? Format.Milliseconds(ms)
        : Step.Share > 0 ? Format.Percent(Step.Share) : string.Empty;

    public bool IsProblem => Step.IsProblem;

    /// <summary>A problem step always says what went wrong; the crit circle never stands alone.</summary>
    public string ProblemText => !Step.IsProblem
        ? string.Empty
        : string.IsNullOrWhiteSpace(Step.ProblemNote) ? "Problem: a finding is on this step" : $"Problem: {Step.ProblemNote}";

    public PlanNode Node => Step.Node;

    public int? Line => Step.Line;

    public string AutomationName => $"Step {Number}: {Sentence}";

    public string AutomationId { get; }
}

/// <summary>One figure on the result card: the after value large, the before struck through.</summary>
public sealed class OutcomeMetricItem
{
    public OutcomeMetricItem(OutcomeMetric metric) => Metric = metric;

    public OutcomeMetric Metric { get; }

    public string Label => Metric.Label;

    public string Before => Metric.Before;

    public string After => Metric.After;

    public string Change => Metric.Change;

    public OutcomeDirection Direction => Metric.Direction;
}

/// <summary>A before/after estimate bar: before at full width, after in proportion.</summary>
public sealed class EstimateBarItem
{
    public EstimateBarItem(string label, double before, double after, Func<double, string> format)
    {
        Label = label;
        BeforeText = format(before);
        AfterText = format(after);
        double max = Math.Max(before, after);
        BeforeFraction = max > 0 ? before / max : 0;
        AfterFraction = max > 0 ? after / max : 0;
    }

    public string Label { get; }

    public string BeforeText { get; }

    public string AfterText { get; }

    public double BeforeFraction { get; }

    public double AfterFraction { get; }

    public string BeforeName => $"{Label} before: {BeforeText}";

    public string AfterName => $"{Label} after: {AfterText}";
}
