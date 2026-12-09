using CommunityToolkit.Mvvm.ComponentModel;
using SqlPlanViz.Capture;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;

namespace SqlPlanViz.ViewModels;

/// <summary>
/// The fix-first surfaces' wiring on the main view model: the Fix view model, the
/// Plain/Technical voice, and the "calm" visibility rules for the command bar. Kept apart so
/// the main file does not keep growing.
/// </summary>
public sealed partial class MainViewModel
{
    private string? _fixBaselineSql;

    public MainViewModel()
    {
        // Plain is the default voice, and Plain reads the short explanations.
        ExplanationVerbosity = ExplanationVerbosity.Terse;

        // Every change of plan on screen, re-plan and pin goes through the tuning session, and
        // it is raised after the editor has been marked captured — so the Fix plan is built
        // against the text that actually produced the plan.
        TuningSession.Changed += (_, _) => RefreshFix();
        SessionPlans.CollectionChanged += (_, _) => NotifyCalmChanged();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CanRerun) or nameof(CanCompare) or nameof(CanUseRegressionBaseline))
            {
                NotifyCalmChanged();
            }
        };
    }

    /// <summary>The Fix view, Causes and Steps tabs and the result card.</summary>
    public FixViewModel Fix { get; } = new();

    [ObservableProperty]
    private ExplanationVoice _voice = ExplanationVoice.Plain;

    public bool IsPlainVoice => Voice == ExplanationVoice.Plain;

    public bool IsTechnicalVoice => Voice == ExplanationVoice.Technical;

    partial void OnVoiceChanged(ExplanationVoice value)
    {
        ExplanationVerbosity = value == ExplanationVoice.Technical
            ? ExplanationVerbosity.Expansive
            : ExplanationVerbosity.Terse;
        OnPropertyChanged(nameof(IsPlainVoice));
        OnPropertyChanged(nameof(IsTechnicalVoice));
        OnPropertyChanged(nameof(PlainCauseCountText));
    }

    /// <summary>Raised when a plan is opened or captured (not re-planned), so the page can open the Fix view.</summary>
    public event EventHandler? PlanLoaded;

    private void RaisePlanLoaded() => PlanLoaded?.Invoke(this, EventArgs.Empty);

    /// <summary>"Compare" earns its place in the command bar only with two plans to compare.</summary>
    public bool ShowCompare => CanCompare;

    /// <summary>"Re-run" shows only when there is a captured query and a connection to re-run it on.</summary>
    public bool ShowRerun => CanRerun;

    /// <summary>
    /// The regression Baseline menu shows once there is something to compare against: two or
    /// more session plans, or a baseline already saved beside the plan file.
    /// </summary>
    public bool ShowBaselineMenu => CanUseRegressionBaseline
                                    && (SessionPlans.Count >= 2 || HasSavedRegressionBaseline);

    /// <summary>The separator before the plan-to-plan cluster shows only when the cluster does.</summary>
    public bool ShowPlanCompareCluster => ShowCompare || ShowRerun || ShowBaselineMenu;

    private bool HasSavedRegressionBaseline =>
        !string.IsNullOrWhiteSpace(_planSourcePath)
        && File.Exists(PlanRegressionBaselineStore.PathFor(_planSourcePath));

    /// <summary>Re-raises the command bar's show-when-usable flags.</summary>
    public void NotifyCalmChanged()
    {
        OnPropertyChanged(nameof(ShowCompare));
        OnPropertyChanged(nameof(ShowRerun));
        OnPropertyChanged(nameof(ShowBaselineMenu));
        OnPropertyChanged(nameof(ShowPlanCompareCluster));
    }

    /// <summary>
    /// The SQL the Fix plan's edits apply to: the editor's text while the editor is showing
    /// this statement, which is what an apply will edit; the statement's own text otherwise.
    /// </summary>
    private string FixSourceSql(PlanStatement statement) =>
        ReferenceEquals(Editor.SourceStatement, statement) && !string.IsNullOrWhiteSpace(Editor.Text)
            ? Editor.Text
            : statement.Summary.StatementText;

    /// <summary>Rebuilds the Fix plan, steps and outcome for the plan on screen.</summary>
    public void RefreshFix()
    {
        var statement = SelectedStatement;
        var sql = statement is null ? string.Empty : FixSourceSql(statement);

        // The "today" steps of a comparison need the SQL the baseline was planned from, which
        // is whatever the editor held while the baseline was the plan on screen.
        if (!TuningSession.HasComparison)
        {
            _fixBaselineSql = sql;
        }

        Fix.Refresh(statement, sql, Editor.ParserVersion, TuningSession, _fixBaselineSql);
        OnPropertyChanged(nameof(PlainCauseCountText));
    }

    /// <summary>
    /// The Diagnosis header in Plain voice: how many things there are to fix, not how many
    /// rules fired. "1 cause to fix" says more to a non-expert than "5 critical · 7 warnings".
    /// </summary>
    public string PlainCauseCountText => Fix.Causes.Count(c => c.Cause.Severity != FindingSeverity.Info) switch
    {
        0 => Fix.Causes.Count > 0 ? "nothing to fix" : string.Empty,
        1 => "1 cause to fix",
        var n => $"{n} causes to fix",
    };

    /// <summary>The Fix plan rebuilt against the editor's current text, right before applying it.</summary>
    public FixPlan RebuildFixForApply(string editorText) => Fix.RebuildFor(editorText);

    /// <summary>
    /// Runs a database change (an index or statistics script) on the connected server, batch
    /// by batch. The caller must have shown the confirmation naming the server first.
    /// </summary>
    public async Task ExecuteFixScriptsAsync(IReadOnlyList<ProposedChange> changes, CancellationToken cancellationToken = default)
    {
        foreach (var change in changes)
        {
            foreach (var batch in FixDiff.SplitBatches(change.Script))
            {
                await _capture.ExecuteScriptAsync(Connection, batch, cancellationToken).ConfigureAwait(true);
            }
        }

        // Indexes and statistics are schema: the completion catalog's snapshot is now old.
        _ = LoadCatalogAsync(forceRefresh: true, cancellationToken);
    }

    /// <summary>
    /// "Did this help?" — recorded as triage on the primary finding of each cause the last
    /// apply addressed: Fixed for yes, No help for no.
    /// </summary>
    public void RecordFixFeedback(bool helped)
    {
        var state = helped ? FixTriageState.Fixed : FixTriageState.DidNotHelp;
        var statement = TuningSession.Baseline ?? SelectedStatement;
        foreach (var finding in Fix.AppliedFindings)
        {
            var key = FindingItem.CreatePersistenceKey(finding);
            var item = Findings.FirstOrDefault(f => f.PersistenceKey == key)
                       ?? (statement is null ? null : CreateFindingItem(finding, statement, ExplanationVerbosity));
            if (item is not null)
            {
                SetFindingTriage(item, state);
            }
        }

        Fix.FeedbackMessage = helped
            ? "Recorded: fixed. Pin the current plan as the baseline to keep tuning from here."
            : "Recorded: did not help. Revert to go back to the SQL you started with.";
    }
}
