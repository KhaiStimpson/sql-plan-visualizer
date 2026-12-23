using System.Collections.ObjectModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SqlPlanViz.Capture;
using SqlPlanViz.Common;
using SqlPlanViz.Controls;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Editing;
using SqlPlanViz.Editing.Completion;
using SqlPlanViz.Model;
using SqlPlanViz.Sql;
using SqlPlanViz.Themes;
using SqlPlanViz.ViewModels;
using SqlPlanViz.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace SqlPlanViz;

public sealed partial class MainPage : Page
{
    public MainPage()
    {
        // x:Bind expressions are initialized while InitializeComponent builds the page.
        // The binding source must exist before that generated code dereferences it.
        ViewModel = new MainViewModel(TimeProvider.System);
        InitializeComponent();

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Fix.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FixViewModel.UnfinishedMessage) && ViewModel.Fix.HasUnfinishedMessage)
            {
                // After layout, because an element that isn't on screen yet announces nothing. The
                // message is in both panes, and one reading is enough.
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => LiveRegion.Announce(
                    FixPane.Visibility == Visibility.Visible ? FixUnfinished : CausesUnfinished));
            }
        };
        ViewModel.PlanLoaded += OnPlanLoaded;
        Canvas.PlaybackChanged += OnPlaybackChanged;
        Canvas.FocusChanged += OnFocusChanged;
        Canvas.SearchRequested += OnSearchRequested;
        SetUpEditor();
        SetViewMode(ViewMode.Tree);
        UpdateMetricAvailability();
        SetUpSettingsViews();
        SetUpShell();
        SetUpEntityLinks();
        SetUpKeyboard();

        // Code-built text (the narrative) and data-bound row brushes take literal Gauge
        // colours, so they are re-evaluated when the theme changes.
        ActualThemeChanged += (_, _) =>
        {
            RenderNarrative();
            ViewModel.Fix.RefreshTheme();
            foreach (FindingItem finding in ViewModel.Findings)
            {
                finding.RefreshTheme();
            }

            foreach (OperatorRankItem ranked in ViewModel.RankedOperators)
            {
                ranked.RefreshTheme();
            }
        };

        // The palette button's passthrough rect follows the button whenever it moves or resizes.
        PaletteButton.SizeChanged += (_, _) => TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
        AppTitleBar.SizeChanged += (_, _) => TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
        Palette.OpenChanged += (_, _) => TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);

        // Start on the canvas rather than letting the first title-bar control take focus.
        Loaded += (_, _) => Canvas.Focus(FocusState.Pointer);

        // Before anything reads the profiles; shown once the page is there to read out.
        string? passwordsMoved = ProfilePasswordMove.Run(_profileStore, _profilePasswords);
        if (passwordsMoved is not null)
        {
            Loaded += (_, _) => ShowPasswordProblem(passwordsMoved);
        }

        RefreshConnectionProfiles();
    }

    /// <summary>Completions come from here; Phase 6 registers the catalog and tuning providers on it.</summary>
    private readonly CompletionEngine _completionEngine = new();

    private readonly PlanObjectProvider _planObjectProvider = new();

    private readonly CatalogProvider _catalogProvider = new();

    private readonly TuningProvider _tuningProvider = new();

    /// <summary>Stops the editor and the view model from echoing each other's text updates.</summary>
    private bool _syncingEditorText;

    private void SetUpEditor()
    {
        _completionEngine.Register(new KeywordProvider());
        _completionEngine.Register(_planObjectProvider);
        _completionEngine.Register(_catalogProvider);
        _completionEngine.Register(_tuningProvider);
        SqlEditor.CompletionEngine = _completionEngine;

        Parameters.Bind(ViewModel.Editor);
        Parameters.BindingsChanged += (_, _) =>
        {
            ApplyTableTypeShapes();
            UpdateEditorStatus();
        };

        _parameterRefresh.Tick += (_, _) =>
        {
            _parameterRefresh.Stop();
            ViewModel.Editor.RefreshParameters();
            UpdateEditorStatus();

            // The Fix view's diffs are built against the editor's text, so they follow an edit
            // once typing pauses, the same as the parameter strip.
            ViewModel.RefreshFix();
        };

        ViewModel.Editor.PropertyChanged += OnEditorPropertyChanged;
        ViewModel.Editor.StaleChanged += (_, _) => UpdateTuningSurfaces();
        ViewModel.TuningSession.Changed += (_, _) => UpdateTuningSurfaces();

        SqlEditor.TextChanged += OnEditorTextChanged;
        SqlEditor.CaretMoved += (_, _) => UpdateEditorStatus();
        SqlEditor.GutterMarkClicked += OnGutterMarkClicked;

        // The IME candidate window is positioned in screen coordinates; without this it can
        // only anchor to the window rather than to the caret.
        SqlEditor.ClientToScreen = ClientRectToScreen;

        EditorSplitter.TargetRow = EditorPaneRow;
        EditorSplitter.MinimumHeight = 0;
        EditorSplitter.Resized += (_, height) => EditorPane.Visibility =
            height < 8 ? Visibility.Collapsed : Visibility.Visible;

        // Ctrl+Enter re-plans from anywhere in the page, matching the toolbar button.
        KeyboardAccelerator replan = new() { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control };
        replan.Invoked += (sender, args) =>
        {
            args.Handled = true;
            _ = ReplanAsync();
        };
        KeyboardAccelerators.Add(replan);

        // Ctrl+K toggles the command palette from anywhere in the page.
        KeyboardAccelerator palette = new() { Key = VirtualKey.K, Modifiers = VirtualKeyModifiers.Control };
        palette.Invoked += (_, args) =>
        {
            args.Handled = true;
            TogglePalette();
        };
        KeyboardAccelerators.Add(palette);

        // Ctrl+, opens Settings from anywhere, including the SQL editor (Std §10).
        KeyboardAccelerator settings = new() { Key = (VirtualKey)188, Modifiers = VirtualKeyModifiers.Control };
        settings.Invoked += (_, args) =>
        {
            args.Handled = true;
            OpenSettings();
        };
        KeyboardAccelerators.Add(settings);

        // Shift+Alt+F formats from anywhere in the page, matching the toolbar button.
        KeyboardAccelerator format = new() { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Shift | VirtualKeyModifiers.Menu };
        format.Invoked += (_, args) =>
        {
            args.Handled = true;
            FormatSql();
        };
        KeyboardAccelerators.Add(format);

        UpdateEditorStatus();
        UpdateTuningSurfaces();
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_syncingEditorText)
        {
            return;
        }

        _syncingEditorText = true;
        try
        {
            ViewModel.Editor.Text = SqlEditor.Text;
        }
        finally
        {
            _syncingEditorText = false;
        }

        // Re-extraction is a parse, not a round trip, but it still does not need to run on
        // every keystroke — one pass once typing pauses keeps the strip current for free.
        _parameterRefresh.Stop();
        _parameterRefresh.Start();
        UpdateEditorStatus();
    }

    private readonly DispatcherTimer _parameterRefresh = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SqlEditorViewModel.Text))
        {
            UpdateSqlMapping();
        }

        if (e.PropertyName is nameof(SqlEditorViewModel.Squiggles) or nameof(SqlEditorViewModel.ErrorMessage))
        {
            ApplyEditorDecorations();
        }

        UpdateEditorStatus();
    }

    private void OnReplan(object sender, RoutedEventArgs e) => _ = ReplanAsync();

    private async Task ReplanAsync()
    {
        if (!ViewModel.Editor.CanReplan)
        {
            UpdateEditorStatus();
            return;
        }

        // Extraction is debounced, so force it current before composing: pressing Ctrl+Enter
        // within 400ms of typing a parameter must not send a batch missing its DECLARE.
        _parameterRefresh.Stop();
        ViewModel.Editor.RefreshParameters();

        await ViewModel.ReplanAsync();
        UpdateTuningSurfaces();
        UpdateEditorStatus();
    }

    private void OnCancelReplan(object sender, RoutedEventArgs e) => ViewModel.CancelReplan();

    /// <summary>
    /// The guarded actual run (docs/live-plan-editor-plan.md Phase 7). The confirmation is
    /// the point of the phase: the dialog names the server, names every modifying statement
    /// it found, and its run button stays disabled until the user ticks a box saying so. The
    /// close button is the default, so pressing Enter cancels.
    /// </summary>
    private async void OnRunActual(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.Editor.CanReplan)
        {
            UpdateEditorStatus();
            return;
        }

        _parameterRefresh.Stop();
        ViewModel.Editor.RefreshParameters();

        BatchSafetyReport report = ViewModel.AnalyseBatchSafety();
        ConfirmRunDialog view = new(ViewModel.Connection, report);

        ContentDialog dialog = CreateDialog("Run for an actual plan?", view.Subtitle, view);
        dialog.PrimaryButtonText = view.RunButtonText;
        dialog.CloseButtonText = "Cancel";

        // Never make running the default action: Enter and Esc both back out.
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.IsPrimaryButtonEnabled = false;

        // A batch that may change data is a high-risk approval: the danger button (Std §7).
        if (!report.IsReadOnly)
        {
            dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["GaugeDangerButton"];
        }

        view.ConfirmationChanged += (_, confirmed) => dialog.IsPrimaryButtonEnabled = confirmed;

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || !view.IsConfirmed)
        {
            return;
        }

        await ViewModel.RunActualAsync();
        UpdateTuningSurfaces();
        UpdateEditorStatus();
    }

    private void OnGutterMarkClicked(object? sender, GutterMark mark)
    {
        if (mark.NodeId is not int nodeId || ViewModel.SelectedStatement is not { } statement)
        {
            return;
        }

        ViewModel.SelectedNode = statement.AllNodes.FirstOrDefault(n => n.NodeId == nodeId);
    }

    private void ApplyEditorDecorations() =>
        SqlEditor.SetDecorations(squiggles: ViewModel.Editor.Squiggles);

    private void OnPinBaseline(object sender, RoutedEventArgs e)
    {
        ViewModel.PinBaseline();
        UpdateTuningSurfaces();
    }

    private void OnToggleInlineAnnotations(object sender, RoutedEventArgs e)
    {
        SqlEditor.ShowInlineAnnotations = AnnotationsToggle.IsChecked == true;
        SqlEditor.Redraw();
    }

    /// <summary>
    /// Refreshes the four Phase 5 surfaces at once: the cost bar, the canvas recolouring, the
    /// gutter marks and the inline annotations. They are computed together because they all
    /// describe the same diff, and letting them drift apart would be worse than any one of
    /// them being absent.
    /// </summary>
    private void UpdateTuningSurfaces()
    {
        TuningSession session = ViewModel.TuningSession;
        session.IsStale = ViewModel.Editor.IsStale;

        // The verdict is a word (Better / Worse) first, so it reads without the colour. Only
        // Worse is coloured (crit): "better" is never decorated green (Std §7).
        string[] parts = session.Headline.Split("  ·  ", 2);
        CostBarHeadline.Inlines.Clear();
        Run verdict = new() { Text = parts[0] };
        string? verdictBrush = session.IsStale
            ? null
            : session.Direction switch
            {
                TuningDirection.Regressed when session.HasComparison => "GaugeCritBrush",
                _ => null,
            };
        if (verdictBrush is not null && ThemeBrush(verdictBrush) is { } themed)
        {
            verdict.Foreground = themed;
        }

        CostBarHeadline.Inlines.Add(verdict);
        if (parts.Length > 1)
        {
            CostBarHeadline.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " · " + parts[1].Replace("  ·  ", " · ") });
        }

        CostBarDetail.Text = session.Detail;
        ToolTipService.SetToolTip(CostBarDetail, string.IsNullOrEmpty(session.Detail) ? null : session.Detail);
        PinBaselineButton.IsEnabled = session.Current is not null;

        // Gutter marks and annotations are inference and go silent when the text has moved on
        // — a mark pointing at a line that has since been edited is worse than no mark.
        IReadOnlyList<LineImpact> impacts = ViewModel.EditorLineImpacts();
        SqlEditor.SetDecorations(
            marks: SqlDeltaMapper.ToGutterMarks(impacts),
            annotations: SqlDeltaMapper.ToAnnotations(impacts),
            squiggles: ViewModel.Editor.Squiggles);
    }

    private void UpdateEditorStatus()
    {
        SqlEditorViewModel editor = ViewModel.Editor;
        SqlEditor.IsReadOnly = editor.IsBusy;
        ReplanButton.IsEnabled = editor.CanReplan;
        RunActualButton.IsEnabled = editor.CanReplan && ViewModel.Connection.HasTarget;

        (int line, int column) = SqlEditor.Document.PositionOf(SqlEditor.CaretOffset);
        List<string> parts = new() { $"Ln {line + 1}, Col {column + 1}" };

        if (editor.HasError)
        {
            parts.Add(editor.ErrorMessage!.Split(Environment.NewLine)[0]);
        }
        else if (!editor.AllParametersValid)
        {
            parts.Add("Some parameters need a valid value.");
        }
        else if (editor.IsStale)
        {
            parts.Add("Edited since the plan was captured — Ctrl+Enter to re-plan.");
        }
        else if (!string.IsNullOrEmpty(editor.StatusMessage))
        {
            parts.Add(editor.StatusMessage);
        }

        EditorStatusText.Text = string.Join(" · ", parts);
        EditorStatusText.Margin = new Thickness(SqlMappingLabel.Text.Length > 0 ? 4 : 0, 0, 0, 0);
        if (SqlMappingLabel.Text.Length > 0)
        {
            EditorStatusText.Text = "· " + EditorStatusText.Text;
        }
    }

    /// <summary>Best-effort client-to-screen mapping for the IME candidate window.</summary>
    private Windows.Foundation.Rect ClientRectToScreen(Windows.Foundation.Rect rect)
    {
        try
        {
            GeneralTransform transform = SqlEditor.TransformToVisual(null);
            Point topLeft = transform.TransformPoint(new Windows.Foundation.Point(rect.X, rect.Y));
            double scale = XamlRoot?.RasterizationScale ?? 1.0;
            return new Windows.Foundation.Rect(topLeft.X * scale, topLeft.Y * scale, rect.Width * scale, rect.Height * scale);
        }
#pragma warning disable CA1031 // Windows calls this for the IME, and mapping can fail with any error while the page is loading or closing.
        catch (Exception)
#pragma warning restore CA1031
        {
            return rect;
        }
    }

    public MainViewModel ViewModel { get; }

    private readonly ConnectionProfileStore _profileStore = new();
    private readonly PasswordVaultStore _profilePasswords = new();

    /// <summary>Saved connection profiles offered as one-click connect buttons in the empty state.</summary>
    public ObservableCollection<ConnectionProfile> ConnectionProfiles { get; } = new();

    /// <summary>Why the saved profiles couldn't be read, or null.</summary>
    private string? _profilesProblem;

    private void RefreshConnectionProfiles()
    {
        ConnectionProfiles.Clear();
        foreach (ConnectionProfile profile in _profileStore.Load(out _profilesProblem))
        {
            ConnectionProfiles.Add(profile);
        }

        ProfilesPanel.Visibility = ConnectionProfiles.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnConnectProfile(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionProfile profile)
        {
            ConnectProfile(profile);
        }
    }

    private void ConnectProfile(ConnectionProfile profile)
    {
        string? password = null;
        string? problem = null;
        if (profile.PasswordIsVaulted)
        {
            try
            {
                password = _profilePasswords.Retrieve(profile.PasswordServer, profile.PasswordLogin);
            }
            catch (PasswordVaultException ex)
            {
                problem = $"{ex.Message} It was kept; choose Connect and type it.";
            }
        }

        if (problem is null && password is null && profile.IsRawConnectionString && ConnectionStringPassword.IsMissing(profile.RawConnectionString))
        {
            problem = $"No password is saved for “{profile.Name}”. Choose Connect and type it.";
        }

        ShowPasswordProblem(problem);
        ViewModel.Connection.ApplyProfile(profile, password);
        ViewModel.NotifyConnectionChanged();
        _ = RefreshCatalogAsync(forceRefresh: false);
    }

    public IReadOnlyList<AntiPatternInfo> AntiPatterns => AntiPatternLibrary.All;

    /// <summary>x:Bind helper for the profiles table: "server · database".</summary>
    public static string ProfileTarget(string server, string database) =>
        string.IsNullOrWhiteSpace(database) ? server : $"{server} · {database}";

    /// <summary>x:Bind helper for the profiles table's authentication column.</summary>
    public static string ProfileAuth(AuthMode auth, bool passwordIsVaulted, bool isRawConnectionString) =>
        isRawConnectionString
            ? passwordIsVaulted ? "Connection string · saved password" : "Connection string"
            : auth switch
            {
                AuthMode.EntraMfa => "Microsoft Entra MFA",
                AuthMode.SqlLogin => passwordIsVaulted ? "SQL Server · saved password" : "SQL Server",
                _ => "Windows",
            };

    /// <summary>The element the host window hands to SetTitleBar for the custom caption.</summary>
    public UIElement TitleBar => AppTitleBar;

    /// <summary>Opens a plan by path — used for "Open with" and command-line invocation.</summary>
    public async Task OpenPathAsync(string path)
    {
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            await LoadFileAsync(file);
        }
#pragma warning disable CA1031 // Opening a file can fail with any Windows error. This is the last stop, and it shows the message.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ViewModel.ErrorMessage = $"Could not open {path}: {ex.Message}";
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedStatement)
            or nameof(MainViewModel.RuntimeMetricsAvailable))
        {
            UpdateMetricAvailability();
            UpdateTabLabels();
            UpdateSqlMapping();

            // The canvas clears its selection when the statement changes, so the top finding's
            // operator is selected after it has taken the new statement.
            if (e.PropertyName is nameof(MainViewModel.SelectedStatement))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ViewModel.SelectedNode is null && ViewModel.SelectedFinding?.PrimaryNode is { } node)
                    {
                        ViewModel.SelectedNode = node;
                    }
                });
            }
        }

        if (e.PropertyName is nameof(MainViewModel.Narrative))
        {
            RenderNarrative();
        }

        if (e.PropertyName is nameof(MainViewModel.Metric))
        {
            SyncMetricSelector();
        }
        if (e.PropertyName is nameof(MainViewModel.CurrentDiff))
        {
            Canvas.SetDiff(ViewModel.CurrentDiff);
            UpdateTuningSurfaces();
            // A comparison lands the user on the Compare view; the canvas keeps its diff overlay.
            if (ViewModel.CurrentDiff is not null)
            {
                SetViewMode(ViewMode.Compare);
            }
            else if (ViewModel.ViewMode == ViewMode.Compare)
            {
                SetViewMode(ViewMode.Tree);
            }
        }

        if (e.PropertyName is nameof(MainViewModel.SelectedNode))
        {
            UpdateSqlMapping();
        }
    }

    private void UpdateSqlMapping()
    {
        if (!_syncingEditorText && SqlEditor.Text != ViewModel.Editor.Text)
        {
            _syncingEditorText = true;
            try
            {
                SqlEditor.Text = ViewModel.Editor.Text;
            }
            finally
            {
                _syncingEditorText = false;
            }
        }

        _planObjectProvider.Load(ViewModel.SelectedStatement);
        _tuningProvider.Load(ViewModel.SelectedStatement);

        // The mapper reads what is in the editor, so its offsets line up with what is on
        // screen even after the batch has been edited.
        string sql = SqlEditor.Text;
        if (ViewModel.SelectedNode is not { } node)
        {
            SqlEditor.ClearClauseHighlight();
            SetSqlMapping("Select an operator to highlight its likely clause", null, null, null);
            UpdateEditorStatus();
            return;
        }

        if (SqlNodeMapper.Map(sql, node) is not { } span)
        {
            // Exchanges and spools move rows around; no part of the statement is theirs.
            SqlEditor.ClearClauseHighlight();
            SqlEditor.SelectRange(0, 0);
            SetSqlMapping("No clause maps to ", null, null, node);
            UpdateEditorStatus();
            return;
        }

        // The clause gets the accent-dim row wash; the caret moves to its end without
        // selecting it, so the code keeps its syntax colours.
        SqlEditor.HighlightClause(span.Start, span.Length);
        SqlEditor.SelectRange(span.Start + span.Length, 0);
        if (span.Clause == SqlClauseSplitter.StatementKind)
        {
            SetSqlMapping("Likely source of ", null, null, node);
        }
        else
        {
            SetSqlMapping("Likely ", span.Clause, " clause for ", node);
        }

        UpdateEditorStatus();
    }

    /// <summary>"Likely <c>ORDER BY</c> clause for <u>Sort</u>": the clause in mono, the operator as an entity link.</summary>
    private void SetSqlMapping(string lead, string? clause, string? join, PlanNode? node)
    {
        // TextBlocks drop edge whitespace, so the gaps are margins on the clause and entity.
        SqlMappingLabel.Text = lead.Trim();
        SqlMappingClause.Text = clause ?? string.Empty;
        SqlMappingClause.Visibility = clause is null ? Visibility.Collapsed : Visibility.Visible;
        SqlMappingJoin.Text = join?.Trim() ?? string.Empty;
        SqlMappingEntity.Content = node?.PhysicalOp;
        SqlMappingEntity.Tag = node;
        SqlMappingEntity.Visibility = node is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSqlMappingEntity(object sender, RoutedEventArgs e)
    {
        if (SqlMappingEntity.Tag is PlanNode node)
        {
            SetViewMode(ViewMode.Tree);
            Canvas.BringIntoView(node);
        }
    }

    private void OnFormatSql(object sender, RoutedEventArgs e) => FormatSql();

    /// <summary>
    /// Re-lays out the batch on demand. This is a text edit like any other, so it travels the
    /// normal TextChanged path: the view model, the parameter strip and the staleness flag all
    /// follow on their own, and one Ctrl+Z takes the whole reflow back.
    /// </summary>
    private void FormatSql()
    {
        if (string.IsNullOrWhiteSpace(SqlEditor.Text)
            || !SqlEditor.ReplaceAll(SqlFormatter.Format(SqlEditor.Text)))
        {
            return;
        }

        // A reflow moves every offset in the batch at once, so marks placed against the old
        // layout are now pointing at the wrong lines. Recomputing drops them until the next
        // re-plan, which is the same thing editing the text does.
        UpdateTuningSurfaces();
    }

    private void OnCopySql(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(SqlEditor.Text))
        {
            return;
        }

        DataPackage package = new();
        package.SetText(SqlEditor.Text);
        Clipboard.SetContent(package);
    }

    /// <summary>An estimated plan has no actual rows or timings, so those metrics are off.</summary>
    private void UpdateMetricAvailability()
    {
        bool available = ViewModel.RuntimeMetricsAvailable;
        RowsMetricItem.IsEnabled = available;
        TimeMetricItem.IsEnabled = available;
        SelfTimeMetricItem.IsEnabled = available;
        EfficiencyMetricItem.IsEnabled = available;
        EstimateSkewMetricItem.IsEnabled = available;
        SyncMetricSelector();
    }

    /// <summary>Counts in the tab labels, so a spill three levels deep isn't invisible (§8).</summary>
    private void UpdateTabLabels()
    {
        // Always counted, "0" included: an empty tab is disabled rather than hidden.
        IndexesTab.Content = $"Indexes {ViewModel.MissingIndexCount}";
        WarningsTab.Content = $"Warnings {ViewModel.WarningCount}";

        EnsureVisibleInspectorTab();
    }

    private void SyncMetricSelector()
    {
        int index = ViewModel.Metric switch
        {
            SizeMetric.SubtreeCost => 0,
            SizeMetric.OperatorCost => 1,
            SizeMetric.ActualRows => 2,
            SizeMetric.ElapsedTime => 3,
            SizeMetric.SelfTime => 4,
            SizeMetric.Efficiency => 5,
            SizeMetric.EstimateSkew => 6,
            _ => 0,
        };

        if (MetricSelector is not null && MetricSelector.SelectedIndex != index)
        {
            MetricSelector.SelectedIndex = index;
        }
    }

    #region Command strip

    private async void OnOpenFile(object sender, RoutedEventArgs e)
    {
        FileOpenPicker picker = new()
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            ViewMode = PickerViewMode.List,
        };
        picker.FileTypeFilter.Add(".sqlplan");
        picker.FileTypeFilter.Add(".xml");

        // Unpackaged apps have no implicit window for the picker to parent to.
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);

        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        await LoadFileAsync(file);
    }

    private async Task LoadFileAsync(StorageFile file)
    {
        try
        {
            string xml = await FileIO.ReadTextAsync(file);
            ViewModel.LoadFromXml(xml, file.Name, file.Path);
        }
#pragma warning disable CA1031 // Reading a file can fail with any Windows error. This is the last stop, and it shows the message.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ViewModel.ErrorMessage = $"Could not read {file.Name}: {ex.Message}";
        }
    }

    private async void OnPasteXml(object sender, RoutedEventArgs e)
    {
        TextBox input = new()
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 380,
            Width = 520,
            FontFamily = Themes.GaugeFonts.Mono,
            FontSize = 12,
            PlaceholderText = "Paste Showplan XML here…",
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Auto);

        // Pre-fill from the clipboard when it already holds something plausible.
        DataPackageView clipboard = Clipboard.GetContent();
        if (clipboard.Contains(StandardDataFormats.Text))
        {
            string text = await clipboard.GetTextAsync();
            if (text.TrimStart().StartsWith('<'))
            {
                input.Text = text;
            }
        }

        ContentDialog dialog = CreateDialog("Paste Showplan XML", "Paste the XML from SSMS (Show Execution Plan XML) or a .sqlplan file.", input);
        dialog.PrimaryButtonText = "Visualize";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;

        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            ViewModel.LoadFromXml(input.Text, "Pasted XML");
        }
    }

    /// <summary>Test connection sits in the footer, left of Cancel; the dialog stays open for it.</summary>
    private static void AddTestButton(ContentDialog dialog, ConnectView view)
    {
        dialog.SecondaryButtonText = "Test connection";
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            // No deferral: the dialog must still close while a test is running.
            args.Cancel = true;
            await view.TestConnectionAsync();
        };
        dialog.Closed += (_, _) => view.StopTest();
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        ConnectView view = new(ViewModel.Connection) { ConnectOnly = true };

        ContentDialog dialog = CreateDialog("Connect to SQL Server", "Connect once, then re-plan edits and capture plans against this server.", view);
        dialog.PrimaryButtonText = "Connect";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;

        AddTestButton(dialog, view);

        // Profiles can be saved and deleted in the dialog, whichever way it closes.
        ContentDialogResult result = await ShowDialogAsync(dialog);
        RefreshConnectionProfiles();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        ShowPasswordProblem(view.Commit());
        ViewModel.NotifyConnectionChanged();

        // Connecting without capturing is still a connection: the editor's completion and the
        // parser dialect are derived from the server, not from the plan, so they refresh here
        // exactly as they do on the capture path.
        await RefreshCatalogAsync(forceRefresh: false);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        ViewModel.Disconnect();

        // ViewModel.Disconnect() drops its own snapshot; the providers hold their own copy of
        // it, so they have to be pushed back to empty or completion keeps offering the old
        // server's tables. The dialect stays where it is — the newest parser is the fallback
        // an unconnected editor uses anyway.
        _catalogProvider.Snapshot = CatalogSnapshot.Empty;
        _tuningProvider.Snapshot = CatalogSnapshot.Empty;
        ApplyTableTypeShapes();
        UpdateEditorStatus();
    }

    private async void OnCapture(object sender, RoutedEventArgs e)
    {
        ConnectView view = new(ViewModel.Connection);

        ContentDialog dialog = CreateDialog("Capture a plan from SQL Server", "Compile a query for an estimated plan, or run it for an actual one.", view);
        dialog.PrimaryButtonText = "Capture";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;

        AddTestButton(dialog, view);

        // Profiles can be saved and deleted in the dialog, whichever way it closes.
        ContentDialogResult result = await ShowDialogAsync(dialog);
        RefreshConnectionProfiles();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        ShowPasswordProblem(view.Commit());

        // Now, not only when the capture works: the server has changed either way.
        ViewModel.NotifyConnectionChanged();
        await ViewModel.CaptureAsync(view.Query, view.Mode);

        // One schema read per connection, on connect rather than on a keystroke, and the
        // parser dialect follows the server it will actually be sent to.
        await RefreshCatalogAsync(forceRefresh: false);
    }

    private async Task RefreshCatalogAsync(bool forceRefresh)
    {
        await ViewModel.LoadCatalogAsync(forceRefresh);
        _catalogProvider.Snapshot = ViewModel.CatalogSnapshot;
        _tuningProvider.Snapshot = ViewModel.CatalogSnapshot;
        ApplyTableTypeShapes();
        UpdateEditorStatus();

        try
        {
            string banner = await ViewModel.TestConnectionAsync();
            SqlParserVersion version = TSqlParserFactory.FromServerVersion(banner);
            TSqlParserFactory.Default = version;
            ViewModel.Editor.ParserVersion = version;
            SqlEditor.ParserVersion = version;
        }
#pragma warning disable CA1031 // Connecting can fail in the SQL client, the network or the sign-in, and nothing above this handles it.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Highlighting and completion degrade to the newest dialect rather than breaking.
        }
    }

    private void OnRefreshCatalog(object sender, RoutedEventArgs e) => _ = RefreshCatalogAsync(forceRefresh: true);

    /// <summary>
    /// Shapes each table-valued parameter's row grid from sys.table_types, closing the loop
    /// the Phase 3 strip left open.
    /// </summary>
    private void ApplyTableTypeShapes()
    {
        foreach (ParameterBindingItem parameter in ViewModel.Editor.Parameters.Where(p => p.IsTableValued))
        {
            IReadOnlyList<TvpColumn> columns = ViewModel.TableTypeColumns(parameter.TableTypeName);
            if (columns.Count > 0)
            {
                Parameters.SetTableTypeColumns(parameter.Name, parameter.TableTypeName, columns);
            }
        }
    }

    private void OnMetricChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel.Metric = ((ComboBox)sender).SelectedIndex switch
        {
            1 => SizeMetric.OperatorCost,
            2 => SizeMetric.ActualRows,
            3 => SizeMetric.ElapsedTime,
            4 => SizeMetric.SelfTime,
            5 => SizeMetric.Efficiency,
            6 => SizeMetric.EstimateSkew,
            _ => SizeMetric.SubtreeCost,
        };
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) =>
        ViewModel.FilterText = SearchBox.Text ?? string.Empty;

    private void OnToggleColorMode(object sender, RoutedEventArgs e)
    {
        Canvas.ColorMode = Canvas.ColorMode == ColorMode.Blame ? ColorMode.Metric : ColorMode.Blame;
        UpdateColorModeButton();
    }

    /// <summary>Fires after a new statement loads, since PlanCanvas defaults ColorMode to Blame when findings exist.</summary>
    private void OnCanvasLayoutChanged(object? sender, EventArgs e) => UpdateColorModeButton();

    private void UpdateColorModeButton() =>
        BlameToggleButton.IsChecked = Canvas.ColorMode == ColorMode.Blame;

    private void OnZoomIn(object sender, RoutedEventArgs e) => Canvas.ZoomBy(1.25f);

    private void OnZoomOut(object sender, RoutedEventArgs e) => Canvas.ZoomBy(1 / 1.25f);

    private void OnFit(object sender, RoutedEventArgs e) => Canvas.FitToViewAnimated();

    private void OnTogglePlayback(object sender, RoutedEventArgs e) => Canvas.TogglePlayback();

    private void OnPlaybackChanged(object? sender, EventArgs e)
    {
        PlaybackButton.Content = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 14,
            Glyph = Canvas.IsPlaybackRunning ? "\uE769" : "\uE768",
        };

        string action = Canvas.IsPlaybackRunning ? "Stop playback" : "Play operators in execution order";
        ToolTipService.SetToolTip(PlaybackButton, action);
        AutomationProperties.SetName(PlaybackButton, action);
    }

    private void OnFocusChanged(object? sender, EventArgs e)
    {
        FocusBreadcrumbButton.Content = $"←  {Canvas.FocusBreadcrumb}";
        FocusBreadcrumbButton.Visibility = Canvas.IsFocused ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnExitFocus(object sender, RoutedEventArgs e) => Canvas.ExitFocus();

    private void OnSearchRequested(object? sender, EventArgs e) => SearchBox.Focus(FocusState.Keyboard);

    /// <summary>Whether the Tree view shows the flame view instead of the plan canvas.</summary>
    private bool _flameMode;

    /// <summary>
    /// The single setter of which centre view is visible: the canvas (or flame view), the
    /// ranked operator list, Query Store history or the anti-pattern library. Every rail item,
    /// toggle and "jump to" path comes through here so the views can never disagree.
    /// </summary>
    private void SetViewMode(ViewMode mode)
    {
        // Esc and the rail leave Settings and About for the view the user came from.
        if (mode is not (ViewMode.Settings or ViewMode.About))
        {
            _workingView = mode;
        }

        ViewModel.ViewMode = mode;

        // The rail's current item follows the view however it was reached.
        _syncingRail = true;
        try
        {
            RailFix.IsChecked = mode == ViewMode.Fix;
            RailTree.IsChecked = mode == ViewMode.Tree;
            RailRanked.IsChecked = mode == ViewMode.Ranked;
            RailHistory.IsChecked = mode == ViewMode.History;
            RailLibrary.IsChecked = mode == ViewMode.Library;
            RailCompare.IsChecked = mode == ViewMode.Compare;
            RailSettings.IsChecked = mode is ViewMode.Settings or ViewMode.About;
            TreeModeRadio.IsChecked = !_flameMode;
            FlameModeRadio.IsChecked = _flameMode;
        }
        finally
        {
            _syncingRail = false;
        }

        bool tree = mode == ViewMode.Tree;
        Canvas.Visibility = tree && !_flameMode ? Visibility.Visible : Visibility.Collapsed;
        Flame.Visibility = tree && _flameMode ? Visibility.Visible : Visibility.Collapsed;
        OperatorListPane.Visibility = mode == ViewMode.Ranked ? Visibility.Visible : Visibility.Collapsed;
        QueryStorePane.Visibility = mode == ViewMode.History ? Visibility.Visible : Visibility.Collapsed;
        AntiPatternPane.Visibility = mode == ViewMode.Library ? Visibility.Visible : Visibility.Collapsed;
        FixPane.Visibility = mode == ViewMode.Fix ? Visibility.Visible : Visibility.Collapsed;
        ComparePane.Visibility = mode == ViewMode.Compare ? Visibility.Visible : Visibility.Collapsed;

        // Weigh by, Blame, Detail and Tree/Flame only mean something on the canvas (calm).
        CanvasControls.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;

        // Settings and About replace the working area and the inspector; the rail stays.
        bool full = mode is ViewMode.Settings or ViewMode.About;
        FullViewHost.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        SettingsPane.Visibility = mode == ViewMode.Settings ? Visibility.Visible : Visibility.Collapsed;
        AboutPane.Visibility = mode == ViewMode.About ? Visibility.Visible : Visibility.Collapsed;
        LeftContent.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        ApplyInspectorLayout();
        if (mode == ViewMode.Settings)
        {
            RefreshConnectionProfiles();
            SettingsPane.Refresh(ConnectionProfiles.ToList(), _profilesProblem);
        }

        if (mode == ViewMode.History)
        {
            _ = ViewModel.LoadQueryStoreAsync();
        }

        // Peers (Gauge navigate role): the new view fades in over motion-fast.
        if (mode != _shownView)
        {
            _shownView = mode;
            UIElement? shown = mode switch
            {
                ViewMode.Tree => _flameMode ? Flame : Canvas,
                ViewMode.Ranked => OperatorListPane,
                ViewMode.History => QueryStorePane,
                ViewMode.Library => AntiPatternPane,
                ViewMode.Fix => FixPane,
                ViewMode.Compare => ComparePane,
                ViewMode.Settings => SettingsPane,
                ViewMode.About => AboutPane,
                _ => null,
            };
            FadeIn(shown, GaugeMotion.Fast);
        }
    }

    private ViewMode? _shownView;

    /// <summary>A whole surface fades in (never row by row); nothing under reduced motion.</summary>
    private static void FadeIn(UIElement? element, TimeSpan duration)
    {
        if (element is null || GaugeMotion.Reduced)
        {
            return;
        }

        DoubleAnimationUsingKeyFrames animation = new();
        animation.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.DiscreteDoubleKeyFrame { KeyTime = Microsoft.UI.Xaml.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        animation.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.SplineDoubleKeyFrame
        {
            KeyTime = Microsoft.UI.Xaml.Media.Animation.KeyTime.FromTimeSpan(duration),
            Value = 1,
            KeySpline = GaugeMotion.Spline(GaugeMotion.EaseStandard),
        });
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, element);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Opacity");
        Storyboard storyboard = new();
        storyboard.Children.Add(animation);
        storyboard.Begin();
    }

    private readonly DialogGate _dialogs = new();

    private bool _syncingRail;

    /// <summary>The last view that wasn't Settings or About: where Esc goes back to.</summary>
    private ViewMode _workingView = ViewMode.Tree;

    private void SetUpSettingsViews()
    {
        SettingsPane.ConnectRequested += (_, profile) =>
        {
            ConnectProfile(profile);
            SetViewMode(_workingView);
        };
        SettingsPane.RemoveRequested += async (_, profile) => await RemoveProfileAsync(profile);
        SettingsPane.AboutRequested += (_, _) => SetViewMode(ViewMode.About);

        // Esc leaves Settings or About for the previous view. Handled at the page so it works
        // wherever focus is inside them; the palette and dialogs handle their own Esc first.
        KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape && ViewModel.ViewMode is ViewMode.Settings or ViewMode.About && !Palette.IsOpen)
            {
                e.Handled = true;
                LeaveSettings();
            }
        };
    }

    /// <summary>Opens Settings: rail gear, Ctrl+, , G S and the palette's "Open settings".</summary>
    private void OpenSettings()
    {
        SetViewMode(ViewMode.Settings);
        DispatcherQueue.TryEnqueue(() => SettingsPane.FocusFirst());
    }

    private void OpenAbout() => SetViewMode(ViewMode.About);

    private void LeaveSettings()
    {
        SetViewMode(ViewModel.ViewMode == ViewMode.About ? ViewMode.Settings : _workingView);
        if (ViewModel.ViewMode != ViewMode.Settings)
        {
            RailItemFor(_workingView)?.Focus(FocusState.Keyboard);
        }
    }

    private RadioButton? RailItemFor(ViewMode mode) => mode switch
    {
        ViewMode.Fix => RailFix,
        ViewMode.Tree => RailTree,
        ViewMode.Ranked => RailRanked,
        ViewMode.History => RailHistory,
        ViewMode.Library => RailLibrary,
        ViewMode.Compare => RailCompare,
        ViewMode.Settings or ViewMode.About => RailSettings,
        _ => null,
    };

    /// <summary>Removing a saved profile is destructive, so it is confirmed; Cancel is the default.</summary>
    private async Task RemoveProfileAsync(ConnectionProfile profile)
    {
        ContentDialog dialog = CreateDialog(
            $"Remove \u201c{profile.Name}\u201d?",
            profile.PasswordIsVaulted && ProfileRemoval.IsPasswordShared(profile, _profileStore.Load())
                ? "The profile is deleted. Its saved password is kept, because another saved profile uses it. This doesn't change the server."
                : "The profile and any password saved with it are deleted. This doesn't change the server.",
            null);
        dialog.PrimaryButtonText = "Remove profile";
        dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["GaugeDangerButton"];
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        string? problem = ProfileRemoval.Remove(profile, _profileStore, _profilePasswords);
        RefreshConnectionProfiles();
        SettingsPane.Refresh(ConnectionProfiles.ToList(), problem ?? _profilesProblem);
    }

    private void OnRailItemChecked(object sender, RoutedEventArgs e)
    {
        if (!_syncingRail && sender is RadioButton { Tag: string tag } && Enum.TryParse<ViewMode>(tag, out ViewMode mode))
        {
            if (mode == ViewMode.Settings)
            {
                OpenSettings();
            }
            else
            {
                SetViewMode(mode);
            }
        }
    }

    private void SetFlameMode(bool flame)
    {
        _flameMode = flame;
        SetViewMode(ViewMode.Tree);
    }

    private void OnToggleOperatorList(object sender, RoutedEventArgs e) =>
        SetViewMode(ViewModel.ViewMode == ViewMode.Ranked ? ViewMode.Tree : ViewMode.Ranked);

    private void OnToggleFlameView(object sender, RoutedEventArgs e) => SetFlameMode(!_flameMode);

    private void OnCanvasModeChecked(object sender, RoutedEventArgs e)
    {
        // IsChecked="True" in XAML raises Checked while the page is still being built.
        if (!_syncingRail && Canvas is not null && FlameModeRadio is not null)
        {
            SetFlameMode(ReferenceEquals(sender, FlameModeRadio));
        }
    }

    private void OnBackToTree(object sender, RoutedEventArgs e) => SetViewMode(ViewMode.Tree);

    private void OnJumpToRankedOperator(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlanNode node })
        {
            SetViewMode(ViewMode.Tree);
            ViewModel.SelectedNode = node;
            Canvas.BringIntoView(node);
        }
    }

    private void OnSelectSessionPlan(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SessionPlanItem item })
        {
            ViewModel.ActivateSessionPlan(item);
        }
    }

    private void OnCompareLatest(object sender, RoutedEventArgs e) => ViewModel.CompareLatestPlans();

    private async void OnRerunAndCompare(object sender, RoutedEventArgs e) => await ViewModel.RerunAndCompareAsync();

    private void OnToggleQueryStore(object sender, RoutedEventArgs e) =>
        SetViewMode(ViewModel.ViewMode == ViewMode.History ? ViewMode.Tree : ViewMode.History);

    private void OnOpenQueryStorePlan(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: QueryStorePlanEntry entry })
        {
            SetViewMode(ViewMode.Tree);
            ViewModel.OpenQueryStorePlan(entry);
        }
    }

    private void OnToggleAntiPatterns(object sender, RoutedEventArgs e) =>
        SetViewMode(ViewModel.ViewMode == ViewMode.Library ? ViewMode.Tree : ViewMode.Library);

    private async void OnSaveRegressionBaseline(object sender, RoutedEventArgs e) =>
        await ShowBaselineResultAsync("Regression baseline", ViewModel.SaveRegressionBaseline());

    private async void OnCheckRegressionBaseline(object sender, RoutedEventArgs e)
    {
        RegressionCheckResult result = ViewModel.CheckRegressionBaseline();
        await ShowBaselineResultAsync(result.Success ? "Baseline passed" : "Baseline failed", result.Message);
    }

    private async Task ShowBaselineResultAsync(string title, string message)
    {
        ContentDialog dialog = CreateDialog(title, null, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        dialog.CloseButtonText = "Close";

        // The answer to a check, so it is never dropped.
        await ShowDialogAsync(dialog, mustBeSeen: true);
    }

    private void OnDeltaSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            ViewModel.SortDiffDeltas(combo.SelectedIndex);
        }
    }

    private void OnJumpToDelta(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlanNode node })
        {
            ViewModel.SelectedNode = node;
            Canvas.BringIntoView(node);
        }
    }

    private void OnTriageTried(object sender, RoutedEventArgs e) => SetTriage(sender, FixTriageState.Tried);
    private void OnTriageDidNotHelp(object sender, RoutedEventArgs e) => SetTriage(sender, FixTriageState.DidNotHelp);
    private void OnTriageFixed(object sender, RoutedEventArgs e) => SetTriage(sender, FixTriageState.Fixed);
    private void OnTriageReset(object sender, RoutedEventArgs e) => SetTriage(sender, FixTriageState.Untried);

    private void SetTriage(object sender, FixTriageState state)
    {
        if (sender is FrameworkElement { Tag: FindingItem item })
        {
            ViewModel.SetFindingTriage(item, state);
        }
    }

    /// <summary>A library entry is a plain collapsible section: the toggle shows its body below it.</summary>
    private void OnToggleLibraryEntry(object sender, RoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Parent: StackPanel { Children: [_, UIElement body, ..] } } toggle)
        {
            bool expanded = toggle.IsChecked == true;
            body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            if (toggle.Content is StackPanel { Children: [FontIcon chevron, ..] })
            {
                chevron.Glyph = expanded ? "" : "";
            }
        }
    }

    /// <summary>x:Bind helper: a disabled button's tooltip says why it can't run.</summary>
    public static string WhyDisabled(bool enabled, string whatItDoes, string whyNot) => enabled ? whatItDoes : whyNot;

    /// <summary>x:Bind helper: Gauge's disabled treatment (45% opacity) for a non-control group.</summary>
    public static double EnabledOpacity(bool enabled) => enabled ? 1 : 0.45;

    /// <summary>Selecting a finding row selects its operator too, but focus stays in the list.</summary>
    private void OnSelectFinding(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FindingItem item })
        {
            ViewModel.SelectedFinding = item;
            if (item.PrimaryNode is { } node)
            {
                ViewModel.SelectedNode = node;
                Canvas.BringIntoView(node);
            }
        }
    }

    private void OnFindingEntity(object sender, RoutedEventArgs e) => OnSelectFinding(sender, e);

    private void OnFindingShowInPlan(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FindingItem { PrimaryNode: { } node } })
        {
            ShowNodeInPlan(node);
        }
    }

    private void OnFindingOpenLibrary(object sender, RoutedEventArgs e) => SetViewMode(ViewMode.Library);

    private void OnVoiceChecked(object sender, RoutedEventArgs e)
    {
        // IsChecked="True" in XAML raises Checked while the page is still being built.
        if (_syncingRail || ViewModel is null || PlainRadio is null || TechnicalRadio is null)
        {
            return;
        }

        SetVoice(ReferenceEquals(sender, TechnicalRadio) ? ExplanationVoice.Technical : ExplanationVoice.Plain);
    }

    private void OnToggleLabelDetail(object sender, RoutedEventArgs e)
    {
        Canvas.LabelDetail = Canvas.LabelDetail switch
        {
            LabelDetail.Full => LabelDetail.Standard,
            LabelDetail.Standard => LabelDetail.Minimal,
            _ => LabelDetail.Full,
        };
        LabelDetailButton.Content = Canvas.LabelDetail switch
        {
            LabelDetail.Full => "Detail: Full",
            LabelDetail.Standard => "Detail: Standard",
            _ => "Detail: Minimal",
        };
    }

    private void OnCollapseAll(object sender, RoutedEventArgs e)
    {
        Canvas.CollapseAll();
        Canvas.FitToView();
    }

    private void OnExpandAll(object sender, RoutedEventArgs e)
    {
        Canvas.ExpandAll();
        Canvas.FitToView();
    }

    private void OnDismissError(object sender, RoutedEventArgs e) => ViewModel.ErrorMessage = null;

    /// <summary>Shows what went wrong with a saved password, or clears it. The connection goes ahead either way.</summary>
    private void ShowPasswordProblem(string? problem)
    {
        ViewModel.PasswordProblem = problem;
        if (problem is not null)
        {
            // After layout, because an element that isn't on screen yet announces nothing.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => LiveRegion.Announce(PasswordProblemText));
        }
    }

    private void OnDismissPasswordProblem(object sender, RoutedEventArgs e) => ViewModel.PasswordProblem = null;

    #endregion

    #region Detail pane

    private void OnInspectorTabChecked(object sender, RoutedEventArgs e)
    {
        // IsChecked="True" in XAML raises Checked while the page is still being built.
        if (sender is not RadioButton { Tag: string tag } || FindingsPane is null || StepsPane is null)
        {
            return;
        }

        int index = int.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
        FadeIn(index switch { 0 => FindingsPane, 1 => OperatorPane, 2 => IndexesPane, 3 => WarningsPane, _ => StepsPane }, GaugeMotion.Fast);
        FindingsPane.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        OperatorPane.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        IndexesPane.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        WarningsPane.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        StepsPane.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCopyIndexScript(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string script })
        {
            return;
        }

        DataPackage package = new();
        package.SetText(script);
        Clipboard.SetContent(package);
    }

    private void OnCollapseCheap(object sender, RoutedEventArgs e)
    {
        Canvas.CollapseCheapSubtrees();
        Canvas.FitToView();
    }

    private void OnFocusHotPath(object sender, RoutedEventArgs e)
    {
        Canvas.FocusHotPath();
        Canvas.FitToViewAnimated();
    }

    private void OnCopyDiagnosis(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedStatement is not { } statement)
        {
            return;
        }

        DataPackage package = new();
        package.SetText(PlanNarrative.GenerateMarkdown(statement, ViewModel.ExplanationVerbosity));
        Clipboard.SetContent(package);
    }

    private void OnJumpToWarning(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlanNode node })
        {
            Canvas.BringIntoView(node);
        }
    }

    private void OnJumpToFinding(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlanNode node })
        {
            ViewModel.SelectedNode = node;
            Canvas.BringIntoView(node);
        }
    }

    private void OnSaveAnnotation(object sender, RoutedEventArgs e) => ViewModel.SaveSelectedAnnotation();

    /// <summary>Expands or collapses a plain section in the Operator pane; the chevron follows.</summary>
    private void OnToggleOperatorSection(object sender, RoutedEventArgs e)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Tag: string bodyName } toggle || FindName(bodyName) is not UIElement body)
        {
            return;
        }

        bool expanded = toggle.IsChecked == true;
        body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (toggle.Content is StackPanel { Children: [FontIcon chevron, ..] })
        {
            chevron.Glyph = expanded ? "\uE70D" : "\uE76C";
        }
    }

    #endregion

    /// <summary>Renders the structured narrative: entity links, bold metrics, mono object names.</summary>
    private void RenderNarrative()
    {
        NarrativeText.Blocks.Clear();
        GaugeTokenSet tokens = GaugeTokens.For(ActualTheme);
        IReadOnlyList<NarrativeParagraph> paragraphs = NarrativeBuilder.Build(ViewModel.SelectedStatement, ViewModel.ExplanationVerbosity);
        for (int i = 0; i < paragraphs.Count; i++)
        {
            Paragraph paragraph = new()
            {
                Margin = new Thickness(0, 0, 0, i == paragraphs.Count - 1 ? 0 : 6),
            };

            foreach (NarrativeRun run in paragraphs[i].Runs)
            {
                switch (run.Kind)
                {
                    case NarrativeRunKind.Entity when run.Node is { } node:
                        Hyperlink link = new()
                        {
                            Foreground = new SolidColorBrush(tokens.Fg0),
                            UnderlineStyle = Microsoft.UI.Xaml.Documents.UnderlineStyle.Single,
                        };
                        link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = run.Text });
                        link.Click += (_, _) => ShowNodeInPlan(node);
                        ToolTipService.SetToolTip(link, $"Show {node.PhysicalOp} (node {node.NodeId}) in the plan");
                        paragraph.Inlines.Add(link);
                        break;
                    case NarrativeRunKind.Bold:
                        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                        {
                            Text = run.Text,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(tokens.Fg0),
                        });
                        break;
                    case NarrativeRunKind.Mono:
                        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                        {
                            Text = run.Text,
                            FontFamily = GaugeFonts.Mono,
                            FontSize = 12,
                            Foreground = new SolidColorBrush(tokens.Fg0),
                        });
                        break;
                    default:
                        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = run.Text });
                        break;
                }
            }

            NarrativeText.Blocks.Add(paragraph);
        }
    }

    /// <summary>Selects an operator and brings it into view on the canvas.</summary>
    private void ShowNodeInPlan(PlanNode node)
    {
        SetViewMode(ViewMode.Tree);
        ViewModel.SelectedNode = node;
        Canvas.BringIntoView(node);
    }

    /// <summary>
    /// A dialog in the Gauge style: a 15px title with an fg-2 subtitle in the header. Dialogs
    /// open in the window's popup layer, outside this page, so the page's resolved theme is
    /// handed to them explicitly.
    /// </summary>
    private ContentDialog CreateDialog(string title, object? subtitle, object? content)
    {
        StackPanel header = new();
        header.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (subtitle is string text)
        {
            header.Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.Resources["GaugeDialogSubtitle"] });
        }
        else if (subtitle is UIElement element)
        {
            header.Children.Add(element);
        }

        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = header,
            Content = content,
            RequestedTheme = ActualTheme,
        };

        // Reduced motion: the panel storyboards become a motion-fast fade with no grow.
        if (GaugeMotion.Reduced)
        {
            dialog.Resources["GaugeMotionBaseTime"] = dialog.Resources["GaugeMotionFastTime"] = GaugeMotion.Fast.ToString();
            dialog.Resources["GaugePanelScaleFrom"] = 1.0;
        }

        return dialog;
    }

    /// <summary>
    /// Shows a dialog the user asked for. While another is open it isn't shown, and the result is
    /// None, as if it was cancelled; one that <paramref name="mustBeSeen"/> waits for its turn
    /// instead. Never call ShowAsync on a dialog directly: a second one closes the app.
    /// </summary>
    private Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, bool mustBeSeen = false)
    {
        Task<ContentDialogResult> Show() => dialog.ShowAsync().AsTask();
        return mustBeSeen ? _dialogs.ShowNextAsync(Show) : _dialogs.ShowAsync(Show, ContentDialogResult.None);
    }

    /// <summary>A Gauge brush resolved against this page's current theme (code-built UI).</summary>
    private Brush? ThemeBrush(string key)
    {
        GaugeTokenSet tokens = GaugeTokens.For(ActualTheme);
        return key switch
        {
            "GaugeCritBrush" => new SolidColorBrush(tokens.Crit),
            "GaugeWarnBrush" => new SolidColorBrush(tokens.Warn),
            _ => null,
        };
    }

    /// <summary>The title bar's "Find a command or operator" button opens the palette.</summary>
    private void OnOpenPalette(object sender, RoutedEventArgs e) => TogglePalette();

    /// <summary>Ctrl+K and the title bar button: open the palette, or close it if it is open.</summary>
    private void TogglePalette()
    {
        if (Palette.IsOpen)
        {
            Palette.Close();
            return;
        }

        Palette.Open(BuildPaletteCommands());
    }

    /// <summary>
    /// Everything the palette can reach, grouped as Plan / Fix / Connection / Go to / View /
    /// Operators. Only commands that can run right now are listed, so nothing in the palette is
    /// a dead end; the Go to group lists every view.
    /// </summary>
    private List<PaletteCommand> BuildPaletteCommands()
    {
        RoutedEventArgs none = new();
        List<PaletteCommand> commands = new()
        {
            new("Plan", "Open plan…", () => OnOpenFile(this, none)),
            new("Plan", "Paste Showplan XML", () => OnPasteXml(this, none)),
            new("Plan", "Capture a plan from SQL Server…", () => OnCapture(this, none)),
        };

        if (ViewModel.HasPlan)
        {
            commands.Add(new("Plan", "Re-plan edited batch", () => _ = ReplanAsync(), "Ctrl+Enter"));
            if (ViewModel.Editor.CanReplan && ViewModel.Connection.HasTarget)
            {
                commands.Add(new("Plan", "Run for actual…", () => OnRunActual(this, none)));
            }

            commands.Add(new("Plan", "Pin current as baseline", () => OnPinBaseline(this, none)));
        }

        if (ViewModel.CanCompare)
        {
            commands.Add(new("Plan", "Compare the two latest plans", () => OnCompareLatest(this, none)));
        }

        if (ViewModel.CanRerun)
        {
            commands.Add(new("Plan", "Re-run and compare", () => OnRerunAndCompare(this, none)));
        }

        if (ViewModel.SelectedStatement is not null)
        {
            commands.Add(new("Plan", "Copy diagnosis as Markdown", () => OnCopyDiagnosis(this, none)));
        }

        if (ViewModel.CanUseRegressionBaseline)
        {
            commands.Add(new("Plan", "Save baseline beside plan", () => OnSaveRegressionBaseline(this, none)));
            commands.Add(new("Plan", "Check current plan against baseline", () => OnCheckRegressionBaseline(this, none)));
        }

        // After the whole Plan group, so each group is listed once.
        AddFixPaletteCommands(commands);

        commands.Add(new("Connection", "Connect…", () => OnConnect(this, none)));
        if (ViewModel.HasServer)
        {
            commands.Add(new("Connection", "Disconnect", () => OnDisconnect(this, none), ViewModel.ConnectionTarget));
            commands.Add(new("Connection", "Refresh schema", () => OnRefreshCatalog(this, none)));
        }

        foreach (ConnectionProfile profile in ConnectionProfiles)
        {
            ConnectionProfile captured = profile;
            commands.Add(new("Connection", $"Connect to \u201c{profile.Name}\u201d", () => ConnectProfile(captured), ProfileTarget(profile.Server, profile.Database)));
        }

        // Go to: every view, with its G-chord as the hint (Std §4). Always listed.
        commands.Add(new("Go to", "Fix", () => SetViewMode(ViewMode.Fix), "G F"));
        commands.Add(new("Go to", "Plan tree", () => SetFlameMode(false), "G P"));
        commands.Add(new("Go to", "Flame view", () => SetFlameMode(true)));
        commands.Add(new("Go to", "Ranked by self time", () => SetViewMode(ViewMode.Ranked), "G R"));
        commands.Add(new("Go to", "Query Store history", () => SetViewMode(ViewMode.History), "G Q"));
        commands.Add(new("Go to", "Anti-pattern library", () => SetViewMode(ViewMode.Library), "G A"));
        if (ViewModel.HasDiff)
        {
            commands.Add(new("Go to", "Compare", () => SetViewMode(ViewMode.Compare), "G C"));
        }

        commands.Add(new("Go to", "Open settings", OpenSettings, "Ctrl+,  ·  G S"));
        commands.Add(new("Go to", "About Sagaro PlanLens", OpenAbout));

        AddCalmViewPaletteCommands(commands);
        if (ViewModel.HasPlan)
        {
            commands.Add(new("View", "Focus the hot path", () => { SetViewMode(ViewMode.Tree); OnFocusHotPath(this, none); }));
            commands.Add(new("View", "Collapse cheap subtrees", () => { SetViewMode(ViewMode.Tree); OnCollapseCheap(this, none); }));
            commands.Add(new("View", "Collapse all subtrees", () => { SetViewMode(ViewMode.Tree); OnCollapseAll(this, none); }));
            commands.Add(new("View", "Expand everything", () => { SetViewMode(ViewMode.Tree); OnExpandAll(this, none); }));
        }

        // Every operator in the current statement; choosing one selects it on the canvas.
        if (ViewModel.SelectedStatement is { } statement)
        {
            foreach (PlanNode node in statement.AllNodes.OrderBy(n => n.NodeId))
            {
                PlanNode captured = node;
                string label = string.IsNullOrEmpty(node.ObjectName)
                    ? $"{node.PhysicalOp} \u00b7 node {node.NodeId}"
                    : $"{node.PhysicalOp} \u00b7 node {node.NodeId} \u00b7 {Diagnostics.NodeLabeller.TruncateObjectName(node.ObjectName)}";
                commands.Add(new("Operators", label, () => ShowNodeInPlan(captured)));
            }
        }

        return commands;
    }

    /// <summary>Raised when the title bar or its palette button is laid out again.</summary>
    public event EventHandler? TitleBarLayoutChanged;

    /// <summary>
    /// Controls inside the custom title bar are part of the drag region unless they are
    /// marked as passthrough, so the palette button gets its own non-client region.
    /// </summary>
    public void UpdateTitleBarPassthrough(Microsoft.UI.Windowing.AppWindow appWindow)
    {
        if (XamlRoot is null || PaletteButton.ActualWidth <= 0)
        {
            return;
        }

        // With the palette open its scrim covers the title bar too, so the whole bar (bar the
        // caption buttons) passes clicks through to it instead of starting a window drag.
        double scale = XamlRoot.RasterizationScale;
        FrameworkElement target = Palette.IsOpen ? (FrameworkElement)AppTitleBar : PaletteButton;
        double width = Palette.IsOpen ? Math.Max(0, AppTitleBar.ActualWidth - CaptionReserve) : PaletteButton.ActualWidth;
        GeneralTransform transform = target.TransformToVisual(null);
        Rect bounds = transform.TransformBounds(new Windows.Foundation.Rect(0, 0, width, target.ActualHeight));
        RectInt32 rect = new(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale));

        Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(appWindow.Id)
            .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, [rect]);
    }

    /// <summary>The caption buttons' width at the right of the title bar (3 × 46px).</summary>
    private const double CaptionReserve = 138;

    #region Drag and drop

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Open this plan";
        e.DragUIOverride.IsGlyphVisible = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
        if (items.FirstOrDefault() is StorageFile file)
        {
            await LoadFileAsync(file);
        }
    }

    #endregion
}
