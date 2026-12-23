using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SqlPlanViz.Capture;
using SqlPlanViz.Common;
using SqlPlanViz.Controls;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Diagnostics.Rules;
using SqlPlanViz.Editing;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;

namespace SqlPlanViz.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly PlanCaptureService _capture = new();
    private readonly PlanAnnotationStore _annotationStore = new();
    private readonly FindingTriageStore _triageStore = new();
    private Dictionary<int, string> _annotations = [];
    private Dictionary<string, FixTriageState> _triage = new(StringComparer.OrdinalIgnoreCase);
    private string? _planSourcePath;
    private readonly DatabaseContextService _databaseContext = new();
    private readonly CatalogMetadataService _catalog = new();
    private CancellationTokenSource? _objectContextCancellation;
    private CancellationTokenSource? _indexCheckCancellation;
    private string? _lastCapturedQuery;
    private CaptureMode _lastCaptureMode;
    private CancellationTokenSource? _replanCancellation;

    /// <summary>
    /// False only while activating a plan the editor itself produced. Selecting a statement
    /// normally loads its text into the editor; a re-plan must not, or it would clobber the
    /// edit that caused it.
    /// </summary>
    private bool _syncEditorText = true;

    [ObservableProperty]
    private ExecutionPlan? _plan;

    [ObservableProperty]
    private PlanStatement? _selectedStatement;

    [ObservableProperty]
    private PlanNode? _selectedNode;

    [ObservableProperty]
    private string _filterText = string.Empty;

    [ObservableProperty]
    private SizeMetric _metric = SizeMetric.SubtreeCost;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private ExplanationVerbosity _explanationVerbosity = ExplanationVerbosity.Expansive;

    [ObservableProperty]
    private bool _rankOperatorsByDivergence;

    /// <summary>The centre pane's view; set only through MainPage.SetViewMode.</summary>
    [ObservableProperty]
    private ViewMode _viewMode = ViewMode.Tree;

    [ObservableProperty]
    private string? _busyMessage;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string _selectedAnnotation = string.Empty;

    [ObservableProperty]
    private PlanDiffResult? _currentDiff;

    [ObservableProperty]
    private DatabaseObjectContext? _selectedObjectContext;

    [ObservableProperty]
    private bool _isLoadingObjectContext;

    [ObservableProperty]
    private string? _objectContextMessage;

    public ObservableCollection<PlanStatement> Statements { get; } = [];

    public ObservableCollection<IndexSuggestionItem> MissingIndexes { get; } = [];

    public ObservableCollection<WarningItem> Warnings { get; } = [];

    public ObservableCollection<FindingItem> Findings { get; } = [];

    public ObservableCollection<OperatorRankItem> RankedOperators { get; } = [];

    public string RankedOperatorsTitle => RankOperatorsByDivergence
        ? "Operators ranked by cost-model divergence"
        : "Operators ranked by self time";

    /// <summary>The count beside the rail's "Ranked by self time" item; empty with no plan.</summary>
    public string RankedOperatorCountText => RankedOperators.Count > 0 ? RankedOperators.Count.ToString(CultureInfo.CurrentCulture) : string.Empty;

    public ObservableCollection<SessionPlanItem> SessionPlans { get; } = [];

    public ObservableCollection<PlanDeltaItem> DiffDeltas { get; } = [];

    public ObservableCollection<QueryStorePlanEntry> QueryStorePlans { get; } = [];

    /// <summary>The editor pane's state (live-plan-editor-plan.md Phase 4).</summary>
    public SqlEditorViewModel Editor { get; }

    /// <summary>Pinned baseline and the diff every Phase 5 surface reads from.</summary>
    public TuningSession TuningSession { get; } = new();

    [ObservableProperty]
    private CatalogSnapshot _catalogSnapshot = CatalogSnapshot.Empty;

    [ObservableProperty]
    private string? _catalogMessage;

    [ObservableProperty]
    private bool _isLoadingCatalog;

    public bool CanRefreshCatalog => Connection.HasTarget && !IsLoadingCatalog;

    /// <summary>
    /// Reads the connected database's schema for the completion providers
    /// (live-plan-editor-plan.md Phase 6). One round trip, cached per connection; the manual
    /// refresh exists because schemas change under a long-lived session.
    /// </summary>
    public async Task LoadCatalogAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (!Connection.HasTarget)
        {
            CatalogSnapshot = CatalogSnapshot.Empty;
            CatalogMessage = "Connect to a server to complete real tables and columns.";
            return;
        }

        IsLoadingCatalog = true;
        OnPropertyChanged(nameof(CanRefreshCatalog));
        try
        {
            CatalogSnapshot = await _catalog.GetAsync(Connection, forceRefresh, cancellationToken).ConfigureAwait(true);
            CatalogMessage = CatalogSnapshot.IsEmpty
                ? "The connected database reported no user tables."
                : $"{CatalogSnapshot.Tables.Count} tables and views, {CatalogSnapshot.TableTypes.Count} table types.";
        }
        catch (PlanCaptureException ex)
        {
            // The catalog is an enhancement: without it the keyword and plan providers still
            // work, so a failure is a message and not an error bar.
            CatalogMessage = ex.Message;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsLoadingCatalog = false;
            OnPropertyChanged(nameof(CanRefreshCatalog));
        }
    }

    /// <summary>The columns of a user table type, for a table-valued parameter's row grid (Phase 6).</summary>
    public IReadOnlyList<TvpColumn> TableTypeColumns(string tableTypeName) =>
        CatalogSnapshot.FindTableType(tableTypeName) is { } type
            ? [.. type.Columns.Select(c => new TvpColumn { Name = c.Name, DataType = c.DataType })]
            : [];

    public ConnectionSettings Connection { get; } = new();

    public bool HasPlan => Plan is not null;

    /// <summary>The chosen server in full, for the command bar's tooltip; raised by <see cref="NotifyConnectionChanged"/>.</summary>
    public string ConnectionDescription => HasServer
        ? $"{Connection.Describe()}\nPlanLens connects to it each time it needs it"
        : Connection.Describe();

    /// <summary>
    /// True once a server is chosen. PlanLens keeps no connection open, so this says nothing about
    /// whether the server can be reached: only an attempt can.
    /// </summary>
    public bool HasServer => Connection.HasTarget;

    public bool HasNoServer => !Connection.HasTarget;

    /// <summary>The word before the server in the command bar. Never "Connected": see <see cref="HasServer"/>.</summary>
    public string ConnectionLabel => HasServer ? "Server" : "Not connected";

    /// <summary>"server · database" for the command bar's connection cluster.</summary>
    public string ConnectionTarget => Connection.DescribeTarget();

    public string ConnectionAuthLabel => Connection.DescribeAuth();

    public bool HasSessionPlans => SessionPlans.Count > 0;

    public bool CanCompare => SessionPlans.Count >= 2;

    public bool CanRerun => !string.IsNullOrWhiteSpace(_lastCapturedQuery)
                            && Connection.HasTarget
                            && !IsBusy;

    public bool HasDiff => CurrentDiff is not null;

    public bool CanBrowseQueryStore => Connection.HasTarget;

    public bool HasQueryStorePlans => QueryStorePlans.Count > 0;

    [ObservableProperty]
    private bool _isLoadingQueryStore;

    [ObservableProperty]
    private string? _queryStoreMessage;

    public bool HasNoPlan => Plan is null;

    public bool HasMultipleStatements => Statements.Count > 1;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>What went wrong with a saved password. Separate from the error, which a capture clears.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPasswordProblem))]
    private string? _passwordProblem;

    public bool HasPasswordProblem => !string.IsNullOrEmpty(PasswordProblem);

    public NodeDetail? SelectedDetail =>
        SelectedNode is { } n && SelectedStatement is { } s ? new NodeDetail(n, s) : null;

    public bool HasSelection => SelectedNode is not null;

    public bool HasNoSelection => SelectedNode is null;

    public bool CanAnnotate => SelectedNode is not null && !string.IsNullOrWhiteSpace(_planSourcePath);

    public bool CanPersistTriage => !string.IsNullOrWhiteSpace(_planSourcePath);

    public bool CanUseRegressionBaseline => SelectedStatement is not null && !string.IsNullOrWhiteSpace(_planSourcePath);

    public bool HasObjectContext => SelectedObjectContext is not null;

    public bool HasNoObjectContext => SelectedObjectContext is null && !IsLoadingObjectContext;

    public string AnnotationHint => string.IsNullOrWhiteSpace(_planSourcePath)
        ? "Save the plan to a file before adding persistent annotations."
        : $"Saved beside the plan as {Path.GetFileName(PlanAnnotationStore.SidecarPath(_planSourcePath))}";

    public string SourceLabel => Plan?.SourceName ?? "No plan loaded";

    public int WarningCount => Warnings.Count;

    public int MissingIndexCount => MissingIndexes.Count;

    public bool HasWarnings => Warnings.Count > 0;

    public bool HasMissingIndexes => MissingIndexes.Count > 0;

    public int FindingCount => Findings.Count;

    /// <summary>The finding drawn as the selected record and expanded inline in the inspector.</summary>
    [ObservableProperty]
    private FindingItem? _selectedFinding;

    partial void OnSelectedFindingChanged(FindingItem? oldValue, FindingItem? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }
    }

    /// <summary>The Diagnosis header's facts, as severity words: "5 critical · 8 warnings".</summary>
    public string CriticalCountText => Findings.Count(f => f.Severity == FindingSeverity.Critical) is var n and > 0
        ? $"{n} critical"
        : string.Empty;

    public string WarningFindingCountText => Findings.Count(f => f.Severity == FindingSeverity.Warning) is var n and > 0
        ? $"{n} warning{(n == 1 ? string.Empty : "s")}"
        : string.Empty;

    public bool HasBothSeverityCounts => CriticalCountText.Length > 0 && WarningFindingCountText.Length > 0;

    public bool HasFindings => Findings.Count > 0;

    public string Narrative => PlanNarrative.Generate(SelectedStatement, ExplanationVerbosity);

    /// <summary>Status-bar summary for the current statement.</summary>
    public string StatementSummary => string.Join("  ·  ", StatusItems);

    /// <summary>The status bar's left-hand facts, each its own item (16px apart, no separators).</summary>
    public IReadOnlyList<string> StatusItems
    {
        get
        {
            if (SelectedStatement is not { } s)
            {
                return ["No plan loaded"];
            }

            List<string> parts = new()
            {
                $"{s.AllNodes.Count} operators",
                $"cost {Format.Cost(s.Summary.TotalSubtreeCost)}",
            };

            if (s.Summary.DegreeOfParallelism > 1)
            {
                parts.Add($"DOP {s.Summary.DegreeOfParallelism}");
            }

            if (s.Summary.QueryElapsedMs is double ms)
            {
                parts.Add($"elapsed {Format.Milliseconds(ms)}");
            }

            if (s.Summary.QueryCpuMs is double cpu)
            {
                parts.Add($"CPU {Format.Milliseconds(cpu)}");
            }

            parts.Add(s.HasRuntimeStats ? "actual plan" : "estimated plan");
            return parts;
        }
    }

    /// <summary>The centre header's title: "Statement 1 of 3".</summary>
    public string StatementTitle => SelectedStatement is { } s && Statements.IndexOf(s) is var i and >= 0
        ? $"Statement {i + 1} of {Statements.Count}"
        : "Statement";

    /// <summary>The centre header's facts: "actual plan · captured 9:33 PM".</summary>
    public string StatementFacts
    {
        get
        {
            if (SelectedStatement is not { } s)
            {
                return string.Empty;
            }

            string kind = s.HasRuntimeStats ? "actual plan" : "estimated plan";
            return SessionPlans.FirstOrDefault(p => p.IsCurrent) is { } current
                ? $"{kind} · captured {current.CapturedAt:t}"
                : kind;
        }
    }

    public string PlanKindLabel => SelectedStatement?.HasRuntimeStats == true ? "Actual" : "Estimated";

    /// <summary>Metrics that need runtime data are meaningless on an estimated plan.</summary>
    public bool RuntimeMetricsAvailable => SelectedStatement?.HasRuntimeStats == true;

    public void LoadFromXml(string xml, string sourceName, string? sourcePath = null)
    {
        ErrorMessage = null;
        try
        {
            ExecutionPlan plan = ShowplanParser.Parse(xml, sourceName);
            SetPlan(plan, sourcePath);
        }
        catch (ShowplanParseException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// Call after the connection settings change without a capture (the standalone Connect
    /// flow), so the connection-derived surfaces re-evaluate against the new server.
    /// </summary>
    public void NotifyConnectionChanged()
    {
        OnPropertyChanged(nameof(CanRerun));
        OnPropertyChanged(nameof(CanBrowseQueryStore));
        OnPropertyChanged(nameof(ConnectionDescription));
        OnPropertyChanged(nameof(HasServer));
        OnPropertyChanged(nameof(HasNoServer));
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(ConnectionTarget));
        OnPropertyChanged(nameof(ConnectionAuthLabel));
        OnPropertyChanged(nameof(CanRefreshCatalog));
        CheckIndexSuggestions();
        _ = LoadObjectContextAsync(SelectedNode);
    }

    /// <summary>Disconnect: reset the connection and drop every surface derived from it.</summary>
    public void Disconnect()
    {
        // The catalog is one of those surfaces: it is a snapshot of the schema on the server
        // we are dropping, so it goes with the connection. Leaving it would let the editor
        // keep completing tables from a server the app is no longer attached to. The cache
        // entry goes too, so reconnecting to the same server re-reads rather than resurrecting
        // a snapshot taken an unknown amount of time ago.
        _catalog.Invalidate(Connection);
        CatalogSnapshot = CatalogSnapshot.Empty;
        CatalogMessage = "Connect to a server to complete real tables and columns.";

        Connection.Reset();
        PasswordProblem = null;
        QueryStorePlans.Clear();
        SelectedObjectContext = null;
        QueryStoreMessage = null;
        OnPropertyChanged(nameof(HasQueryStorePlans));
        NotifyConnectionChanged();
    }

    public async Task CaptureAsync(string query, CaptureMode mode, CancellationToken cancellationToken = default)
    {
        ErrorMessage = null;
        IsBusy = true;
        BusyMessage = mode == CaptureMode.Actual
            ? "Running the query and capturing its actual plan…"
            : "Compiling the query for an estimated plan…";

        try
        {
            ExecutionPlan plan = await _capture.CaptureAsync(Connection, query, mode, cancellationToken)
                .ConfigureAwait(true);
            _lastCapturedQuery = query;
            _lastCaptureMode = mode;
            SetPlan(plan, sourcePath: null);
            OnPropertyChanged(nameof(CanRerun));
            OnPropertyChanged(nameof(ConnectionDescription));
            OnPropertyChanged(nameof(HasServer));
            OnPropertyChanged(nameof(HasNoServer));
            OnPropertyChanged(nameof(ConnectionLabel));
            OnPropertyChanged(nameof(ConnectionTarget));
            OnPropertyChanged(nameof(ConnectionAuthLabel));
        }
        catch (PlanCaptureException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (ShowplanParseException ex)
        {
            ErrorMessage = $"SQL Server returned a plan that could not be parsed: {ex.Message}";
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = "Capture cancelled.";
        }
        finally
        {
            IsBusy = false;
            BusyMessage = null;
            OnPropertyChanged(nameof(CanRerun));
        }
    }

    public async Task RerunAndCompareAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRerun || _lastCapturedQuery is null)
        {
            return;
        }

        int previousCount = SessionPlans.Count;
        await CaptureAsync(_lastCapturedQuery, _lastCaptureMode, cancellationToken).ConfigureAwait(true);
        if (SessionPlans.Count == previousCount + 1 && SessionPlans.Count >= 2)
        {
            CompareLatestPlans();
        }
    }

    public async Task LoadQueryStoreAsync(CancellationToken cancellationToken = default)
    {
        QueryStorePlans.Clear();
        QueryStoreMessage = null;
        if (!CanBrowseQueryStore)
        {
            QueryStoreMessage = "Capture a live plan first to choose a database connection.";
            return;
        }

        IsLoadingQueryStore = true;
        try
        {
            foreach (QueryStorePlanEntry entry in await _databaseContext.GetQueryStoreHistoryAsync(Connection, cancellationToken).ConfigureAwait(true))
            {
                QueryStorePlans.Add(entry);
            }

            QueryStoreMessage = QueryStorePlans.Count == 0 ? "Query Store contains no captured plans." : null;
        }
        catch (PlanCaptureException ex)
        {
            QueryStoreMessage = ex.Message;
        }
        finally
        {
            IsLoadingQueryStore = false;
            OnPropertyChanged(nameof(HasQueryStorePlans));
        }
    }

    public void OpenQueryStorePlan(QueryStorePlanEntry entry)
    {
        LoadFromXml(entry.PlanXml, $"Query Store · query {entry.QueryId} · plan {entry.PlanId}");
    }

    public Task<string> TestConnectionAsync(CancellationToken cancellationToken = default) =>
        _capture.TestConnectionAsync(Connection, cancellationToken);

    private void SetPlan(ExecutionPlan plan, string? sourcePath)
    {
        SessionPlanItem sessionItem = new() { Plan = plan, SourcePath = sourcePath, CapturedAt = _timeProvider.GetLocalNow().DateTime };
        Fix.ClearApplied();
        SessionPlans.Add(sessionItem);
        ActivateSessionPlan(sessionItem);
        OnPropertyChanged(nameof(HasSessionPlans));
        OnPropertyChanged(nameof(CanCompare));
        RaisePlanLoaded();
    }

    public void ActivateSessionPlan(SessionPlanItem item) => ActivateSessionPlan(item, null, null);

    /// <summary>
    /// Activates a plan, optionally keeping the caret on the statement the user was looking
    /// at. A re-plan of the same batch produces the same statements in the same order, so the
    /// index is usually right; the fingerprint is checked first because an edit that adds a
    /// statement would shift every index below it (Phase 4).
    /// </summary>
    public void ActivateSessionPlan(SessionPlanItem item, string? preferredFingerprint, int? preferredIndex)
    {
        CurrentDiff = null;
        foreach (SessionPlanItem sessionPlan in SessionPlans)
        {
            sessionPlan.IsCurrent = ReferenceEquals(sessionPlan, item);
        }

        ExecutionPlan plan = item.Plan;
        Plan = plan;
        _planSourcePath = item.SourcePath;
        _annotations = new Dictionary<int, string>(_annotationStore.Load(item.SourcePath));
        _triage = _triageStore.Load(item.SourcePath);

        Statements.Clear();
        foreach (PlanStatement s in plan.Statements)
        {
            Statements.Add(s);
        }

        SelectedStatement = ChooseStatement(plan, preferredFingerprint, preferredIndex);

        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(HasNoPlan));
        OnPropertyChanged(nameof(HasMultipleStatements));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(CanAnnotate));
        OnPropertyChanged(nameof(CanPersistTriage));
        OnPropertyChanged(nameof(CanUseRegressionBaseline));
        OnPropertyChanged(nameof(AnnotationHint));
    }

    /// <summary>
    /// Picks which statement to open on. Falling back to the costliest is the original rule:
    /// in a batch of ten, nine are usually trivial and the tenth is why you opened the plan.
    /// </summary>
    private static PlanStatement ChooseStatement(ExecutionPlan plan, string? preferredFingerprint, int? preferredIndex)
    {
        if (preferredFingerprint is { Length: > 0 })
        {
            PlanStatement? match = plan.Statements.FirstOrDefault(s =>
                string.Equals(s.Fingerprint, preferredFingerprint, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }
        }

        if (preferredIndex is int index && index >= 0 && index < plan.Statements.Count)
        {
            return plan.Statements[index];
        }

        return plan.Statements.OrderByDescending(s => s.Summary.TotalSubtreeCost).First();
    }

    /// <summary>
    /// Compiles the edited batch and swaps in the plan it produces
    /// (live-plan-editor-plan.md Phase 4).
    ///
    /// Estimated only: SET SHOWPLAN_XML compiles without executing, so an edited DELETE is
    /// safe to press Ctrl+Enter on. The actual run is Phase 7 and is gated behind its own
    /// confirmation.
    /// </summary>
    public Task ReplanAsync(CancellationToken cancellationToken = default) =>
        CaptureFromEditorAsync(CaptureMode.EstimatedOnly, cancellationToken);

    /// <summary>
    /// Runs the edited batch and captures its actual plan
    /// (live-plan-editor-plan.md Phase 7). Reuses the Phase 4 pipeline unchanged — the
    /// difference between this and Ctrl+Enter is the capture mode and the confirmation the
    /// caller is required to have obtained first.
    /// </summary>
    public Task RunActualAsync(CancellationToken cancellationToken = default) =>
        CaptureFromEditorAsync(CaptureMode.Actual, cancellationToken);

    /// <summary>
    /// Classifies what the batch would do if executed. The caller shows this to the user and
    /// gets a deliberate confirmation before <see cref="RunActualAsync"/>.
    /// </summary>
    public BatchSafetyReport AnalyseBatchSafety()
    {
        ComposedBatch batch = Editor.Compose();

        // Classify the composed batch, prelude included: the DECLARE statements are part of
        // what will run, and a table-valued parameter's generated INSERTs are real INSERTs.
        return BatchSafetyAnalyzer.Analyse(batch.Text, Editor.ParserVersion);
    }

    private async Task CaptureFromEditorAsync(CaptureMode mode, CancellationToken cancellationToken)
    {
        if (!Editor.CanReplan)
        {
            return;
        }

        if (!Connection.HasTarget)
        {
            Editor.ApplyError("Connect to a server before re-planning. Highlighting, completions and parameters work offline; compiling does not.");
            return;
        }

        ComposedBatch batch = Editor.Compose();
        if (!batch.IsValid)
        {
            Editor.ApplyError(string.Join(Environment.NewLine, batch.Errors));
            return;
        }

        // The statement the user is looking at, so the same one can be reselected afterwards.
        string? preferredFingerprint = SelectedStatement?.Fingerprint;
        int? preferredIndex = SelectedStatement is null ? null : (int?)Statements.IndexOf(SelectedStatement);

#pragma warning disable CA1849 // Awaiting here would let another re-plan in before this source is disposed and replaced.
        _replanCancellation?.Cancel();
#pragma warning restore CA1849
        _replanCancellation?.Dispose();
        _replanCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _replanCancellation.Token;

        Editor.ClearError();
        Editor.IsBusy = true;
        Editor.StatusMessage = mode == CaptureMode.Actual
            ? "Running the edited batch and capturing its actual plan…"
            : "Compiling the edited batch…";
        ErrorMessage = null;
        OnPropertyChanged(nameof(CanCancelReplan));

        try
        {
            ExecutionPlan plan = await _capture
                .CaptureAsync(Connection, batch.Text, mode, token)
                .ConfigureAwait(true);

            _lastCapturedQuery = batch.Text;
            _lastCaptureMode = mode;

            // Straight through the session-plan machinery, so a re-plan is a first-class
            // entry in history and stays inspectable and comparable like any other.
            SessionPlanItem sessionItem = new() { Plan = plan, SourcePath = null, CapturedAt = _timeProvider.GetLocalNow().DateTime };
            SessionPlans.Add(sessionItem);

            // The editor's text is the source of this plan, not a thing to be overwritten by
            // it — activating normally would replace what the user just typed with the
            // statement text SQL Server echoed back.
            _syncEditorText = false;
            try
            {
                ActivateSessionPlan(sessionItem, preferredFingerprint, preferredIndex);
            }
            finally
            {
                _syncEditorText = true;
            }
            OnPropertyChanged(nameof(HasSessionPlans));
            OnPropertyChanged(nameof(CanCompare));

            Editor.MarkCaptured(Editor.Text);
            TuningSession.IsStale = false;
            TuningSession.SetCurrent(SelectedStatement);

            // The canvas already knows how to recolour by diff; this is the wire-up the plan
            // says is "mostly free", and it is.
            CurrentDiff = TuningSession.Diff;
        }
        catch (PlanCaptureException ex)
        {
            Editor.ApplyCaptureError(ex, batch);
        }
        catch (ShowplanParseException ex)
        {
            Editor.ApplyError($"SQL Server returned a plan that could not be parsed: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            Editor.StatusMessage = mode == CaptureMode.Actual ? "Run cancelled." : "Re-plan cancelled.";
        }
        finally
        {
            Editor.IsBusy = false;
            OnPropertyChanged(nameof(CanRerun));
            OnPropertyChanged(nameof(CanCancelReplan));
        }
    }

    public bool CanCancelReplan => Editor.IsBusy;

    /// <summary>Re-anchors the comparison to the plan on screen, banking an improvement.</summary>
    public void PinBaseline()
    {
        TuningSession.PinCurrent();
        CurrentDiff = TuningSession.Diff;
    }

    /// <summary>
    /// Per-line impacts for the editor's gutter and annotations. Returns nothing when the
    /// text has moved on from the plan: marks pointing at lines that have since been edited
    /// are worse than no marks.
    /// </summary>
    public IReadOnlyList<LineImpact> EditorLineImpacts() =>
        Editor.IsStale
            ? []
            : SqlDeltaMapper.Map(Editor.Text, TuningSession.Diff, Editor.ParserVersion);

    /// <summary>Cancels an in-flight re-plan. The plan explicitly requires captures to be cancellable.</summary>
    public void CancelReplan() => _replanCancellation?.Cancel();

    public void CompareLatestPlans()
    {
        if (SessionPlans.Count < 2)
        {
            return;
        }

        SessionPlanItem beforeItem = SessionPlans[^2];
        SessionPlanItem afterItem = SessionPlans[^1];
        ActivateSessionPlan(afterItem);
        PlanStatement before = beforeItem.Plan.Statements.OrderByDescending(s => s.Summary.TotalSubtreeCost).First();
        PlanStatement after = afterItem.Plan.Statements.OrderByDescending(s => s.Summary.TotalSubtreeCost).First();
        CurrentDiff = Diagnostics.PlanDiff.Compare(before, after);
    }

    public void SortDiffDeltas(int mode)
    {
        IEnumerable<PlanDeltaItem> sorted = mode switch
        {
            1 => DiffDeltas.OrderByDescending(item => Math.Abs(item.Delta.RowsDelta ?? 0)),
            2 => DiffDeltas.OrderBy(item => item.Delta.Kind),
            3 => DiffDeltas.OrderBy(item => item.Operator, StringComparer.CurrentCultureIgnoreCase),
            _ => DiffDeltas.OrderByDescending(item => item.Delta.CostDelta),
        };

        List<PlanDeltaItem> snapshot = sorted.ToList();
        DiffDeltas.Clear();
        foreach (PlanDeltaItem item in snapshot)
        {
            DiffDeltas.Add(item);
        }
    }

    partial void OnSelectedStatementChanged(PlanStatement? value)
    {
        SelectedNode = null;

        // Parameter types and the plan-object completions always follow the selected
        // statement; the text does so only when the plan did not come from the editor.
        Editor.SetSourceStatement(value, replaceText: _syncEditorText);

        // Opening a plan starts a tuning session anchored on it, so the very first re-plan
        // already has something to be better or worse than.
        if (_syncEditorText)
        {
            Fix.ClearApplied();
            TuningSession.Reset();
        }

        TuningSession.SetCurrent(value);

        MissingIndexes.Clear();
        Warnings.Clear();
        Findings.Clear();
        RebuildRankedOperators(value);

        if (value is not null)
        {
            foreach (MissingIndexSuggestion mi in value.MissingIndexes)
            {
                MissingIndexes.Add(new IndexSuggestionItem(mi));
            }

            foreach ((PlanNode node, PlanWarning warning) in value.AllWarnings.OrderByDescending(w => w.Warning.Severity))
            {
                Warnings.Add(new WarningItem(node, warning));
            }

            foreach (PlanFinding finding in value.Findings)
            {
                Findings.Add(CreateFindingItem(finding, value, ExplanationVerbosity));
            }
        }

        CheckIndexSuggestions();

        // An estimated plan has no runtime numbers, so a runtime metric would colour
        // every node identically — fall back rather than showing a blank canvas.
        if (!RuntimeMetricsAvailable
            && Metric is SizeMetric.ActualRows or SizeMetric.ElapsedTime
                       or SizeMetric.Efficiency or SizeMetric.SelfTime or SizeMetric.EstimateSkew)
        {
            Metric = SizeMetric.SubtreeCost;
        }

        // Start with a relevant record selected (Gauge DESIGN.md): the top finding. The page
        // selects its operator once the canvas has taken the new statement.
        SelectedFinding = Findings.FirstOrDefault();

        OnPropertyChanged(nameof(StatementSummary));
        OnPropertyChanged(nameof(StatusItems));
        OnPropertyChanged(nameof(StatementTitle));
        OnPropertyChanged(nameof(StatementFacts));
        OnPropertyChanged(nameof(PlanKindLabel));
        OnPropertyChanged(nameof(RuntimeMetricsAvailable));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(MissingIndexCount));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(HasMissingIndexes));
        OnPropertyChanged(nameof(FindingCount));
        OnPropertyChanged(nameof(CriticalCountText));
        OnPropertyChanged(nameof(WarningFindingCountText));
        OnPropertyChanged(nameof(HasBothSeverityCounts));
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(Narrative));
    }

    /// <summary>
    /// Ranks by self time (or estimated operator cost on an estimated plan) by default; by
    /// absolute cost-model divergence when <see cref="RankOperatorsByDivergence"/> is set
    /// (hot-path-plan.md Phase 2) — the "sorted by absolute delta" view onto the same list.
    /// </summary>
    private void RebuildRankedOperators(PlanStatement? statement)
    {
        RankedOperators.Clear();
        if (statement is null)
        {
            OnPropertyChanged(nameof(RankedOperatorCountText));
            return;
        }

        IOrderedEnumerable<PlanNode> orderedNodes = RankOperatorsByDivergence
            ? statement.AllNodes.OrderByDescending(n =>
                CostModelDivergenceRule.ComputeShares(n, statement)?.Delta ?? -1)
            : statement.AllNodes.OrderByDescending(n => n.SelfTimeMs ?? n.EstimatedOperatorCost);

        int rank = 1;
        foreach (PlanNode node in orderedNodes)
        {
            RankedOperators.Add(new OperatorRankItem { Rank = rank++, Node = node, Statement = statement, IsSelected = ReferenceEquals(node, SelectedNode) });
        }

        OnPropertyChanged(nameof(RankedOperatorCountText));
    }

    partial void OnRankOperatorsByDivergenceChanged(bool value)
    {
        RebuildRankedOperators(SelectedStatement);
        OnPropertyChanged(nameof(RankedOperatorsTitle));
    }

    partial void OnSelectedNodeChanged(PlanNode? value)
    {
        foreach (OperatorRankItem ranked in RankedOperators)
        {
            ranked.IsSelected = ReferenceEquals(ranked.Node, value);
        }

        SelectedAnnotation = value is not null && _annotations.TryGetValue(value.NodeId, out string? annotation)
            ? annotation
            : string.Empty;
        OnPropertyChanged(nameof(SelectedDetail));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(CanAnnotate));
        _ = LoadObjectContextAsync(value);
    }

    /// <summary>
    /// Reads the details of the operator's table from the chosen server. Call it when either changes:
    /// it stops the read before it, whose answer is about another table or server.
    /// </summary>
    private async Task LoadObjectContextAsync(PlanNode? node)
    {
#pragma warning disable CA1849 // Awaiting here would let another selection in before this source is disposed and replaced.
        _objectContextCancellation?.Cancel();
#pragma warning restore CA1849
        _objectContextCancellation?.Dispose();
        _objectContextCancellation = new CancellationTokenSource();
        CancellationToken token = _objectContextCancellation.Token;

        SelectedObjectContext = null;
        ObjectContextMessage = string.IsNullOrEmpty(node?.ObjectTable)
            ? "This operator is not tied to a database object."
            : !Connection.HasTarget
                ? "Capture a plan from a live connection to load object context."
                : null;
        if (node is null || string.IsNullOrEmpty(node.ObjectTable) || !Connection.HasTarget)
        {
            IsLoadingObjectContext = false;
            return;
        }

        IsLoadingObjectContext = true;
        try
        {
            DatabaseObjectContext? context = await _databaseContext
                .GetObjectContextAsync(Connection, node.ObjectSchema, node.ObjectTable, token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            SelectedObjectContext = context;
            ObjectContextMessage = SelectedObjectContext is null
                ? $"{(string.IsNullOrEmpty(node.ObjectSchema) ? string.Empty : node.ObjectSchema + ".")}{node.ObjectTable} was not found in the connected database."
                : null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (PlanCaptureException ex)
        {
            // Stopping a query that is running can also end in an error from SQL Server.
            if (!token.IsCancellationRequested)
            {
                ObjectContextMessage = ex.Message;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsLoadingObjectContext = false;
            }
        }
    }

    partial void OnSelectedObjectContextChanged(DatabaseObjectContext? value)
    {
        OnPropertyChanged(nameof(HasObjectContext));
        OnPropertyChanged(nameof(HasNoObjectContext));
    }

    partial void OnIsLoadingObjectContextChanged(bool value) => OnPropertyChanged(nameof(HasNoObjectContext));

    /// <summary>
    /// Checks the missing-index suggestions on screen against the chosen server. Call it when either
    /// changes: it stops the check before it, whose answers are about another plan or server.
    /// </summary>
    private void CheckIndexSuggestions()
    {
        _indexCheckCancellation?.Cancel();
        _indexCheckCancellation?.Dispose();
        _indexCheckCancellation = null;

        // A copy: the list can change while the server is asked.
        List<IndexSuggestionItem> items = [.. MissingIndexes];
        if (items.Count == 0)
        {
            return;
        }

        if (!Connection.HasTarget)
        {
            foreach (IndexSuggestionItem item in items)
            {
                item.MarkUnavailable("No live connection is available; DDL is hidden until the suggestion can be checked against sys.indexes.");
            }

            return;
        }

        foreach (IndexSuggestionItem item in items)
        {
            item.MarkChecking();
        }

        _indexCheckCancellation = new CancellationTokenSource();
        _ = VerifyIndexSuggestionsAsync(items, _indexCheckCancellation.Token);
    }

    private async Task VerifyIndexSuggestionsAsync(List<IndexSuggestionItem> items, CancellationToken token)
    {
        Dictionary<string, DatabaseObjectContext?> contexts = new(StringComparer.OrdinalIgnoreCase);
        foreach (IndexSuggestionItem item in items)
        {
            try
            {
                if (!contexts.TryGetValue(item.DisplayTarget, out DatabaseObjectContext? context))
                {
                    context = await _databaseContext
                        .GetObjectContextAsync(Connection, item.Suggestion.Schema, item.Suggestion.Table, token)
                        .ConfigureAwait(true);
                    contexts[item.DisplayTarget] = context;
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                item.ApplyVerification(context);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (PlanCaptureException ex)
            {
                // Stopping a query that is running can also end in an error from SQL Server.
                if (token.IsCancellationRequested)
                {
                    return;
                }

                item.MarkUnavailable($"Verification failed: {ex.Message} DDL is hidden.");
            }
        }
    }

    public void SaveSelectedAnnotation()
    {
        if (SelectedNode is not { } node || string.IsNullOrWhiteSpace(_planSourcePath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedAnnotation))
        {
            _annotations.Remove(node.NodeId);
        }
        else
        {
            _annotations[node.NodeId] = SelectedAnnotation.Trim();
        }

        _annotationStore.Save(_planSourcePath, _annotations);
    }

    public string SaveRegressionBaseline()
    {
        if (SelectedStatement is null || string.IsNullOrWhiteSpace(_planSourcePath))
        {
            return "Open a plan file before saving a regression baseline.";
        }

        string path = PlanRegressionBaselineStore.PathFor(_planSourcePath);
        PlanRegressionBaselineStore.Save(SelectedStatement, path, _timeProvider);
        return $"Saved baseline beside the plan as {Path.GetFileName(path)}.";
    }

    public RegressionCheckResult CheckRegressionBaseline()
    {
        if (SelectedStatement is null || string.IsNullOrWhiteSpace(_planSourcePath))
        {
            return new RegressionCheckResult(false, "Open a plan file before checking a regression baseline.");
        }

        return PlanRegressionBaselineStore.Check(SelectedStatement, PlanRegressionBaselineStore.PathFor(_planSourcePath));
    }

    partial void OnExplanationVerbosityChanged(ExplanationVerbosity value)
    {
        string? selectedKey = SelectedFinding?.PersistenceKey;
        Findings.Clear();
        if (SelectedStatement is { } statement)
        {
            foreach (PlanFinding finding in statement.Findings)
            {
                Findings.Add(CreateFindingItem(finding, statement, value));
            }
        }

        // The same finding stays selected across a change of explanation depth.
        SelectedFinding = Findings.FirstOrDefault(f => f.PersistenceKey == selectedKey) ?? Findings.FirstOrDefault();

        OnPropertyChanged(nameof(Narrative));
        OnPropertyChanged(nameof(FindingCount));
        OnPropertyChanged(nameof(CriticalCountText));
        OnPropertyChanged(nameof(WarningFindingCountText));
        OnPropertyChanged(nameof(HasBothSeverityCounts));
        OnPropertyChanged(nameof(HasFindings));
    }

    public void SetFindingTriage(FindingItem item, FixTriageState state)
    {
        item.TriageState = state;
        if (state == FixTriageState.Untried)
        {
            _triage.Remove(item.PersistenceKey);
        }
        else
        {
            _triage[item.PersistenceKey] = state;
        }

        if (!string.IsNullOrWhiteSpace(_planSourcePath))
        {
            _triageStore.Save(_planSourcePath, _triage);
        }
    }

    private FindingItem CreateFindingItem(PlanFinding finding, PlanStatement statement, ExplanationVerbosity verbosity)
    {
        string key = FindingItem.CreatePersistenceKey(finding);
        return new FindingItem(finding, statement, verbosity, _triage.GetValueOrDefault(key), CanPersistTriage);
    }

    partial void OnCurrentDiffChanged(PlanDiffResult? value)
    {
        DiffDeltas.Clear();
        if (value is not null)
        {
            foreach (PlanNodeDelta delta in value.Nodes
                         .Where(delta => delta.Kind != PlanDiffKind.Unchanged)
                         .OrderByDescending(delta => delta.CostDelta))
            {
                DiffDeltas.Add(new PlanDeltaItem { Delta = delta });
            }
        }

        OnPropertyChanged(nameof(HasDiff));
    }

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
}
