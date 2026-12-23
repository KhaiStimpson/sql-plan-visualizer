using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SqlPlanViz.Capture;
using SqlPlanViz.Controls;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;
using SqlPlanViz.Themes;
using SqlPlanViz.ViewModels;
using SqlPlanViz.Views;
using Windows.ApplicationModel.DataTransfer;

namespace SqlPlanViz;

/// <summary>
/// The fix-first page wiring: the Fix view's apply / copy / revert actions, the Causes and
/// Steps tabs, the Plain/Technical voice, and the palette commands that keep every control
/// hidden by the "calm" rules reachable.
/// </summary>
public sealed partial class MainPage
{
    private bool _applyingFix;

    /// <summary>A plan with findings opens on the Fix view; one without opens on the plan.</summary>
    private void OnPlanLoaded(object? sender, EventArgs e)
    {
        SetViewMode(ViewModel.HasFindings ? ViewMode.Fix : ViewMode.Tree);

        // Layout role: a list arrives as a whole, over motion-base, never row by row.
        FadeIn(FindingsPane, GaugeMotion.Base);
        FadeIn(OperatorListPane, GaugeMotion.Base);
    }

    /// <summary>x:Bind helper: visible only when both conditions hold.</summary>
    public static Visibility Both(bool first, bool second) =>
        first && second ? Visibility.Visible : Visibility.Collapsed;

    private void SetVoice(ExplanationVoice voice)
    {
        ViewModel.Voice = voice;
        _syncingRail = true;
        try
        {
            PlainRadio.IsChecked = voice == ExplanationVoice.Plain;
            TechnicalRadio.IsChecked = voice == ExplanationVoice.Technical;
        }
        finally
        {
            _syncingRail = false;
        }

        RenderNarrative();
    }

    /// <summary>Indexes and Warnings are disabled when empty; a disabled tab never stays selected.</summary>
    private void EnsureVisibleInspectorTab()
    {
        if ((IndexesTab.IsChecked == true && !ViewModel.HasMissingIndexes)
            || (WarningsTab.IsChecked == true && !ViewModel.HasWarnings))
        {
            FindingsTab.IsChecked = true;
        }
    }

    private void ShowStepsTab() => StepsTab.IsChecked = true;

    #region Apply, copy, revert

    private void OnApplyFix(object sender, RoutedEventArgs e) => _ = ApplyFixAsync(includeDatabaseChanges: true);

    private void OnApplyRewriteOnly(object sender, RoutedEventArgs e) => _ = ApplyFixAsync(includeDatabaseChanges: false);

    /// <summary>
    /// Applies the Fix plan. The plan is rebuilt against the editor's text first, so every
    /// offset is valid now; database scripts are confirmed (naming the server) before anything
    /// changes; the query edits go in as one ReplaceAll, so one Ctrl+Z takes them back; then
    /// the scripts run and the batch is re-planned, which is what produces the result card.
    /// </summary>
    private async Task ApplyFixAsync(bool includeDatabaseChanges)
    {
        if (_applyingFix || ViewModel.Editor.IsBusy || !ViewModel.HasPlan)
        {
            return;
        }

        _applyingFix = true;
        FixViewModel fix = ViewModel.Fix;
        try
        {
            fix.ErrorMessage = null;
            string textBefore = SqlEditor.Text;
            FixPlan plan = ViewModel.RebuildFixForApply(textBefore);
            IReadOnlyList<ProposedChange> rewrites = FixViewModel.Rewrites(plan);
            IReadOnlyList<ProposedChange> scripts = includeDatabaseChanges ? FixViewModel.DatabaseScripts(plan) : [];
            if (rewrites.Count == 0 && scripts.Count == 0)
            {
                fix.StatusMessage = "Nothing to apply: the SQL in the editor already has these changes.";
                return;
            }

            bool connected = ViewModel.Connection.HasTarget;
            if (scripts.Count > 0 && connected && _dialogs.IsOpen)
            {
                fix.StatusMessage = "Nothing was applied, because another window was open. Close it and try again.";
                return;
            }

            if (scripts.Count > 0 && connected && !await ConfirmScriptsAsync(scripts))
            {
                return;
            }

            string? textAfter = null;
            if (rewrites.Count > 0)
            {
                string rewritten = plan.ApplyEdits(rewrites);
                if (SqlEditor.ReplaceAll(rewritten))
                {
                    textAfter = rewritten;
                    SqlEditor.Focus(FocusState.Programmatic);
                }
            }

            // Applying a fix starts the comparison from the plan on screen, so the cost bar and
            // the result card both measure what the fix changed, not the distance from a .sqlplan
            // opened earlier (possibly from another server).
            if (connected && !fix.HasApplyBaseline)
            {
                ViewModel.PinBaseline();
            }

            fix.RecordApplied(plan, [.. rewrites, .. (connected ? scripts : [])], textBefore, textAfter);
            UpdateTuningSurfaces();

            if (!connected)
            {
                // The edit is in the editor; compiling and measuring it needs a server.
                ViewModel.RefreshFix();
                fix.StatusMessage = "Applied to the editor. Connect to re-plan and measure.";
                return;
            }

            if (scripts.Count > 0)
            {
                fix.StatusMessage = scripts.Count == 1 ? "Running the database change…" : $"Running {scripts.Count} database changes…";
                try
                {
                    await ViewModel.ExecuteFixScriptsAsync(scripts);
                }
                catch (PlanCaptureException ex)
                {
                    fix.StatusMessage = null;
                    fix.ErrorMessage = textAfter is null
                        ? ex.Message
                        : $"{ex.Message} The query rewrite is already in the editor; Re-plan to see it on its own, or Revert.";
                    return;
                }
                catch (OperationCanceledException)
                {
                    fix.StatusMessage = "Cancelled before the database changes finished.";
                    return;
                }
            }

            fix.StatusMessage = "Re-planning…";
            await ReplanAsync();
            if (ViewModel.Editor.HasError)
            {
                fix.StatusMessage = null;
                fix.ErrorMessage = ViewModel.Editor.ErrorMessage;
            }
            else if (fix.StatusMessage == "Re-planning…")
            {
                // The re-plan did not run (a parameter without a valid value, say).
                fix.StatusMessage = "Applied to the editor. Give every parameter a valid value, then re-plan (Ctrl+Enter).";
            }
        }
        finally
        {
            _applyingFix = false;
        }
    }

    /// <summary>The Gauge confirmation for database scripts: server named, scripts listed, a tick box first.</summary>
    private async Task<bool> ConfirmScriptsAsync(IReadOnlyList<ProposedChange> scripts)
    {
        ConfirmScriptDialog view = new(ViewModel.Connection, scripts);
        ContentDialog dialog = CreateDialog("Change the database?", view.Subtitle, view);
        dialog.PrimaryButtonText = view.RunButtonText;
        dialog.CloseButtonText = "Cancel";

        // Never make changing the database the default action: Enter and Esc both back out.
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.IsPrimaryButtonEnabled = false;

        // Scripts that change the database are a high-risk approval: the danger button (Std §7).
        dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["GaugeDangerButton"];
        view.ConfirmationChanged += (_, confirmed) => dialog.IsPrimaryButtonEnabled = confirmed;

        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary && view.IsConfirmed;
    }

    private void OnRevertFix(object sender, RoutedEventArgs e) => _ = RevertFixAsync();

    /// <summary>
    /// Takes the apply back: one undo while the editor still holds exactly what the apply
    /// produced, otherwise a single replace back to the text from before it. Then re-plans,
    /// so the result card compares like with like again. Database scripts are not undone.
    /// </summary>
    private async Task RevertFixAsync()
    {
        FixViewModel fix = ViewModel.Fix;
        if (!fix.CanRevert || ViewModel.Editor.IsBusy)
        {
            return;
        }

        string before = fix.TextBeforeApply!;
        bool undone = fix.TextAfterApply is { } after
                     && SqlEditor.Text == after
                     && SqlEditor.Undo()
                     && SqlEditor.Text == before;
        if (!undone && SqlEditor.Text != before)
        {
            SqlEditor.ReplaceAll(before);
        }

        fix.ClearApplied();
        UpdateTuningSurfaces();

        if (ViewModel.Connection.HasTarget)
        {
            await ReplanAsync();
        }
        else
        {
            ViewModel.RefreshFix();
            fix.StatusMessage = "Reverted in the editor.";
        }
    }

    private void OnCopyFixedSql(object sender, RoutedEventArgs e) => CopyFixedSql();

    /// <summary>Copies the rewritten query (against the editor's text now) followed by the scripts.</summary>
    private void CopyFixedSql()
    {
        if (!ViewModel.HasPlan)
        {
            return;
        }

        FixPlan plan = ViewModel.RebuildFixForApply(SqlEditor.Text);
        IReadOnlyList<ProposedChange> rewrites = FixViewModel.Rewrites(plan);
        string sql = rewrites.Count > 0 ? plan.ApplyEdits(rewrites) : SqlEditor.Text;
        CopyText(FixDiff.ComposeCopyText(sql, FixViewModel.DatabaseScripts(plan)));
    }

    private void OnCopyFixChange(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FixChangeItem item })
        {
            return;
        }

        CopyText(item.Change.Kind == ChangeKind.QueryRewrite
            ? ViewModel.Fix.Plan.ApplyEdits([item.Change])
            : item.Change.Script ?? string.Empty);
    }

    private static void CopyText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        DataPackage package = new();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private void OnFixHelpedYes(object sender, RoutedEventArgs e) => ViewModel.RecordFixFeedback(helped: true);

    private void OnFixHelpedNo(object sender, RoutedEventArgs e) => ViewModel.RecordFixFeedback(helped: false);

    /// <summary>"Measure (run for actual)": the existing guarded actual run, confirmation and all.</summary>
    private void OnMeasureFix(object sender, RoutedEventArgs e) => OnRunActual(sender, e);

    #endregion

    #region Causes and Steps

    private void OnShowCauseInPlan(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RootCauseItem { PrimaryNode: { } node } })
        {
            ShowNodeInPlan(node);
        }
    }

    /// <summary>
    /// A step selects its operator, which travels the operator → clause highlight path to
    /// light up its SQL. A "today" step from before a re-plan is not on the canvas any more,
    /// so it highlights its line instead.
    /// </summary>
    private void OnStepClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: StepItem step })
        {
            return;
        }

        if (ViewModel.SelectedStatement?.AllNodes.Contains(step.Node) == true)
        {
            ViewModel.SelectedNode = step.Node;
            if (ViewModel.ViewMode == ViewMode.Tree)
            {
                Canvas.BringIntoView(step.Node);
            }
        }
        else if (step.Line is int line && line >= 1 && line <= SqlEditor.Document.LineCount)
        {
            int start = SqlEditor.Document.GetLineStart(line - 1);
            SqlEditor.HighlightClause(start, SqlEditor.Document.GetLineLength(line - 1));
            SqlEditor.SelectRange(start, 0);
        }
    }

    #endregion

    #region Palette

    /// <summary>The Fix view's commands, listed only when they can run now.</summary>
    private void AddFixPaletteCommands(List<PaletteCommand> commands)
    {
        if (!ViewModel.HasPlan)
        {
            return;
        }

        if (ViewModel.Fix.CanApply)
        {
            commands.Add(new("Fix", "Apply suggested fix", () => _ = ApplyFixAsync(includeDatabaseChanges: true)));
        }

        if (ViewModel.Fix.HasQueryRewrite)
        {
            commands.Add(new("Fix", "Apply rewrite only", () => _ = ApplyFixAsync(includeDatabaseChanges: false)));
        }

        if (ViewModel.Fix.HasChanges)
        {
            commands.Add(new("Fix", "Copy fixed SQL", CopyFixedSql));
        }

        if (ViewModel.Fix.CanRevert)
        {
            commands.Add(new("Fix", "Revert the applied fix", () => _ = RevertFixAsync()));
        }

        commands.Add(ViewModel.IsPlainVoice
            ? new("Fix", "Switch to technical explanations", () => SetVoice(ExplanationVoice.Technical))
            : new("Fix", "Switch to plain explanations", () => SetVoice(ExplanationVoice.Plain)));
        commands.Add(new("Fix", "Show steps", ShowStepsTab));
        commands.Add(new("Fix", "Show causes", () => FindingsTab.IsChecked = true));
    }

    /// <summary>The canvas controls the calm rules hide outside the Tree view, and the editor's.</summary>
    private void AddCalmViewPaletteCommands(List<PaletteCommand> commands)
    {
        if (!ViewModel.HasPlan)
        {
            return;
        }

        RoutedEventArgs none = new();
        commands.Add(new("View", "Toggle blame colouring", () =>
        {
            SetViewMode(ViewMode.Tree);
            OnToggleColorMode(this, none);
        }));
        commands.Add(new("View", "Cycle node detail", () =>
        {
            SetViewMode(ViewMode.Tree);
            OnToggleLabelDetail(this, none);
        }));

        string[] metrics = ["Subtree cost", "Operator cost", "Actual rows", "Elapsed time", "Self time", "Efficiency", "Estimate skew"];
        for (int i = 0; i < metrics.Length; i++)
        {
            if (i >= 2 && !ViewModel.RuntimeMetricsAvailable)
            {
                break;
            }

            int index = i;
            commands.Add(new("View", $"Weigh nodes by {metrics[i].ToLowerInvariant()}", () =>
            {
                SetViewMode(ViewMode.Tree);
                MetricSelector.SelectedIndex = index;
            }));
        }

        commands.Add(new("View", AnnotationsToggle.IsChecked == true ? "Hide inline annotations" : "Show inline annotations", () =>
        {
            AnnotationsToggle.IsChecked = AnnotationsToggle.IsChecked != true;
            OnToggleInlineAnnotations(this, none);
        }));
    }

    #endregion
}
