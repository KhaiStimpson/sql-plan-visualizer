using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SqlPlanViz.Themes;
using Windows.System;
using Windows.UI;

namespace SqlPlanViz.Controls;

/// <summary>
/// The Ctrl+F find overlay (docs/editor-and-parameters-ux-plan.md Phase 5): a small XAML toolbar
/// floated over the Win2D canvas — not itself drawn immediate-mode, since a search box is exactly
/// the kind of control XAML already gives us for free — backed by <see cref="SqlDocument.FindAll"/>
/// and a highlight-all-matches pass in <c>OnDraw</c>.
/// </summary>
public sealed partial class SqlEditorControl
{
    private readonly TextBox _findBox = new()
    {
        Width = 160,
        FontSize = 12,
        PlaceholderText = "Find",
        IsSpellCheckEnabled = false,
    };

    private readonly TextBlock _findStatus = new()
    {
        FontSize = 11.5,
        MinWidth = 46,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly Button _findPreviousButton = FindIconButton("\uE70E", "Previous match (Shift+Enter)");
    private readonly Button _findNextButton = FindIconButton("\uE70D", "Next match (Enter)");
    private readonly Button _findCloseButton = FindIconButton("\uE711", "Close (Esc)");

    private static Button FindIconButton(string glyph, string name)
    {
        Button button = new()
        {
            Content = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 11 },
            Style = (Style)Application.Current.Resources["GaugeIconButton"],
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private readonly TextBox _replaceBox = new()
    {
        Width = 160,
        FontSize = 12,
        PlaceholderText = "Replace",
        IsSpellCheckEnabled = false,
    };

    private readonly Button _replaceOneButton = new() { Content = "Replace", FontSize = 12 };
    private readonly Button _replaceAllButton = new() { Content = "All", FontSize = 12 };

    private StackPanel _replaceRow = null!;
    private Border _findOverlay = null!;
    private IReadOnlyList<int> _findMatches = [];
    private int _findMatchIndex = -1;

    /// <summary>
    /// True while either box owns keyboard focus — guards the canvas's own key handlers (see
    /// <c>SqlEditorControl.Input.cs</c>) from acting on the document's selection while the user
    /// is typing a query or replacement instead.
    /// </summary>
    private bool FindOverlayHasFocus =>
        _findBox.FocusState != FocusState.Unfocused || _replaceBox.FocusState != FocusState.Unfocused;

    private Border BuildFindOverlay()
    {
        StackPanel findRow = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
        findRow.Children.Add(_findBox);
        findRow.Children.Add(_findStatus);
        findRow.Children.Add(_findPreviousButton);
        findRow.Children.Add(_findNextButton);
        findRow.Children.Add(_findCloseButton);

        // Hidden for Ctrl+F, shown for Ctrl+H — same overlay, replace is just the find row's
        // sibling rather than a second dialog.
        _replaceRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Visibility = Visibility.Collapsed };
        _replaceRow.Children.Add(_replaceBox);
        _replaceRow.Children.Add(_replaceOneButton);
        _replaceRow.Children.Add(_replaceAllButton);

        StackPanel stack = new() { Orientation = Orientation.Vertical, Spacing = 4 };
        stack.Children.Add(findRow);
        stack.Children.Add(_replaceRow);

        _findOverlay = new Border
        {
            Background = new SolidColorBrush(Themes.GaugeTokens.For(ActualTheme).Bg2),
            BorderBrush = new SolidColorBrush(Themes.GaugeTokens.For(ActualTheme).Line2),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            Shadow = new ThemeShadow(),
            Translation = new System.Numerics.Vector3(0, 0, 16),
            Margin = new Thickness(0, 8, 20, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = stack,
        };
        _findOverlay.SetValue(Grid.ColumnProperty, 0);
        _findOverlay.SetValue(Grid.RowProperty, 0);

        // Themed at build time rather than via ThemeResource, matching how the rest of this
        // control mirrors its palette from SqlSyntaxTheme (Win2D draws outside the XAML resource
        // system, so this one XAML island keeps its own light/dark pair in step by hand).
        ActualThemeChanged += (_, _) => ApplyFindOverlayTheme();
        Loaded += (_, _) => ApplyFindOverlayTheme();

        _findBox.TextChanged += (_, _) => RunFindSearch();
        _findBox.KeyDown += OnFindBoxKeyDown;
        _findPreviousButton.Click += (_, _) => StepFindMatch(-1);
        _findNextButton.Click += (_, _) => StepFindMatch(1);
        _findCloseButton.Click += (_, _) => CloseFind();

        _replaceBox.KeyDown += OnReplaceBoxKeyDown;
        _replaceOneButton.Click += (_, _) => ReplaceCurrentMatch();
        _replaceAllButton.Click += (_, _) => ReplaceAllMatches();

        return _findOverlay;
    }

    /// <summary>The overlay is a Gauge menu surface: bg-2 with a line-2 border.</summary>
    private void ApplyFindOverlayTheme()
    {
        GaugeTokenSet tokens = Themes.GaugeTokens.For(ActualTheme);
        _findOverlay.Background = new SolidColorBrush(tokens.Bg2);
        _findOverlay.BorderBrush = new SolidColorBrush(tokens.Line2);
        _findStatus.Foreground = new SolidColorBrush(tokens.Fg2);
    }

    /// <summary>Opens the overlay, seeded from the current selection when there is a short one.</summary>
    private void OpenFind(bool withReplace = false)
    {
        if (HasSelection && SelectionLength is > 0 and < 200)
        {
            _findBox.Text = SelectedText;
        }

        _replaceRow.Visibility = withReplace && !IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        _findOverlay.Visibility = Visibility.Visible;
        _findBox.Focus(FocusState.Programmatic);
        _findBox.SelectAll();
        RunFindSearch();
    }

    private void CloseFind()
    {
        _findOverlay.Visibility = Visibility.Collapsed;
        _findMatches = [];
        _findMatchIndex = -1;
        Focus(FocusState.Programmatic);
        Redraw();
    }

    private void OnFindBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                CloseFind();
                e.Handled = true;
                break;

            case VirtualKey.Enter:
                StepFindMatch(IsDown(VirtualKey.Shift) ? -1 : 1);
                e.Handled = true;
                break;
        }
    }

    private void OnReplaceBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                CloseFind();
                e.Handled = true;
                break;

            case VirtualKey.Enter:
                ReplaceCurrentMatch();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Replaces the current match and re-runs the search, which keeps landing on the same
    /// document position — the next match, since the one just replaced no longer matches.
    /// One call to <see cref="ReplaceRange"/> is one undo step, so repeated replace-one presses
    /// undo individually rather than as a single block.
    /// </summary>
    private void ReplaceCurrentMatch()
    {
        if (IsReadOnly || _findMatchIndex < 0 || _findMatchIndex >= _findMatches.Count)
        {
            return;
        }

        string query = _findBox.Text;
        if (query.Length == 0)
        {
            return;
        }

        ReplaceRange(_findMatches[_findMatchIndex], query.Length, _replaceBox.Text);
        RunFindSearch();
    }

    /// <summary>Replaces every match, back to front so an earlier offset never shifts under it.</summary>
    private void ReplaceAllMatches()
    {
        if (IsReadOnly || _findMatches.Count == 0)
        {
            return;
        }

        string query = _findBox.Text;
        string replacement = _replaceBox.Text;
        for (int i = _findMatches.Count - 1; i >= 0; i--)
        {
            ReplaceRange(_findMatches[i], query.Length, replacement);
        }

        RunFindSearch();
    }

    private void RunFindSearch()
    {
        string query = _findBox.Text;
        _findMatches = _document.FindAll(query);

        if (_findMatches.Count == 0)
        {
            _findMatchIndex = -1;
            _findStatus.Text = string.IsNullOrEmpty(query) ? string.Empty : "0/0";
            Redraw();
            return;
        }

        // Land on the match at or after the caret, so search continues from where you're looking
        // rather than always jumping back to the top of the document.
        _findMatchIndex = 0;
        for (int i = 0; i < _findMatches.Count; i++)
        {
            if (_findMatches[i] >= _caret)
            {
                _findMatchIndex = i;
                break;
            }
        }

        JumpToCurrentFindMatch();
    }

    private void StepFindMatch(int direction)
    {
        if (_findMatches.Count == 0)
        {
            return;
        }

        _findMatchIndex = ((_findMatchIndex + direction) % _findMatches.Count + _findMatches.Count) % _findMatches.Count;
        JumpToCurrentFindMatch();
    }

    private void JumpToCurrentFindMatch()
    {
        if (_findMatchIndex < 0 || _findMatchIndex >= _findMatches.Count)
        {
            return;
        }

        SelectRange(_findMatches[_findMatchIndex], _findBox.Text.Length);
        _findStatus.Text = $"{_findMatchIndex + 1}/{_findMatches.Count}";
    }

    /// <summary>Highlight-all-matches, clipped to one line at a time from <c>OnDraw</c>'s own loop.</summary>
    private void DrawFindMatchesForLine(CanvasDrawingSession ds, int line, int lineStart, int lineEnd, float y)
    {
        if (_findMatches.Count == 0)
        {
            return;
        }

        int queryLength = _findBox.Text.Length;
        if (queryLength == 0)
        {
            return;
        }

        for (int i = 0; i < _findMatches.Count; i++)
        {
            int matchStart = _findMatches[i];
            int matchEnd = matchStart + queryLength;
            if (matchEnd <= lineStart || matchStart >= lineEnd)
            {
                continue;
            }

            int from = Math.Max(matchStart, lineStart) - lineStart;
            int to = Math.Min(matchEnd, lineEnd) - lineStart;
            bool current = i == _findMatchIndex;
            Color brush = current ? _theme.FindMatchActiveFill : _theme.FindMatchFill;
            float x0 = ColumnXExact(line, from);
            float x1 = ColumnXExact(line, to);
            float width = Math.Max(2f, x1 - x0);
            ds.FillRectangle(x0, y, width, _lineHeight, brush);
            if (current)
            {
                // find-current-edge: a 1px outline around the current match (PLATFORMS.md "Find").
                ds.DrawRectangle(x0 + 0.5f, y + 0.5f, width - 1f, _lineHeight - 1f, _theme.FindMatchActiveEdge, 1f);
            }
        }
    }
}
