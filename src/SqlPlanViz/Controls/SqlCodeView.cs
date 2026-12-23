using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SqlPlanViz.Sql;
using Windows.Foundation;

namespace SqlPlanViz.Controls;

/// <summary>
/// The statement text, syntax-coloured, with the clause an operator maps to highlighted and
/// scrolled into view (tuning-roadmap.md Phase 5.7).
///
/// A <see cref="TextBox"/> cannot do this: its selection is invisible unless the box has focus,
/// and stealing focus from the canvas on every node click is not acceptable. So each line is its
/// own <see cref="TextBlock"/> of coloured <see cref="Run"/>s, the mapped span is painted with a
/// <see cref="TextHighlighter"/> (which does not need focus), and the line is scrolled to the
/// middle of the viewport. One element per line rather than per token keeps a long statement
/// cheap to build.
/// </summary>
public sealed class SqlCodeView : UserControl
{
    /// <summary>A statement longer than this is pathological; render the head and say so.</summary>
    private const int MaxRenderedLines = 4000;

    private const double GutterWidth = 44;

    private readonly ScrollViewer _scroll;
    private readonly StackPanel _lines;
    private readonly List<CodeLine> _rows = [];
    private readonly List<CodeLine> _highlighted = [];
    private readonly FontFamily _mono = Themes.GaugeFonts.Mono;
    private readonly SolidColorBrush _transparent = new(Colors.Transparent);
    private readonly Dictionary<SqlTokenKind, SolidColorBrush> _brushes = [];

    private SqlSyntaxPalette _palette = SqlSyntaxPalette.For(isDark: false);
    private SolidColorBrush _lineNumberBrush = new(Themes.GaugeTokens.Dark.Fg3);
    private SolidColorBrush _spanBrush = new(Colors.Transparent);
    private SolidColorBrush _rowBrush = new(Colors.Transparent);
    private SolidColorBrush _accentBrush = new(Colors.Transparent);

    private string _source = string.Empty;
    private bool _formatted = true;
    private (int Start, int Length)? _highlight;

    public SqlCodeView()
    {
        _lines = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 4, 16, 8),
        };

        _scroll = new ScrollViewer
        {
            Content = _lines,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            ZoomMode = ZoomMode.Disabled,
        };

        Content = _scroll;
        ApplyPalette();
        ActualThemeChanged += (_, _) => Rebuild();
    }

    /// <summary>The text actually on screen — formatted or not — and the coordinate space every
    /// offset passed to <see cref="HighlightSpan"/> is measured in.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>Replaces the statement. Re-rendering is skipped when nothing changed, so
    /// clicking through operators does not rebuild the pane each time.</summary>
    public void SetSource(string? sql, bool formatted)
    {
        string source = sql ?? string.Empty;
        if (_source == source && _formatted == formatted)
        {
            return;
        }

        _source = source;
        _formatted = formatted;

        // Offsets from the previous text mean nothing in the new one.
        _highlight = null;
        Rebuild();
    }

    public void HighlightSpan(int start, int length)
    {
        _highlight = (start, Math.Max(0, length));
        ApplyHighlight(scrollIntoView: true);
    }

    public void ClearHighlight()
    {
        if (_highlight is null)
        {
            return;
        }

        _highlight = null;
        ApplyHighlight(scrollIntoView: false);
    }

    private void ApplyPalette()
    {
        _palette = SqlSyntaxPalette.For(ActualTheme == ElementTheme.Dark);
        _brushes.Clear();
        _lineNumberBrush = new SolidColorBrush(_palette.LineNumber);
        _spanBrush = new SolidColorBrush(_palette.SpanHighlight);
        _rowBrush = new SolidColorBrush(_palette.RowHighlight);
        _accentBrush = new SolidColorBrush(_palette.RowAccent);
    }

    private SolidColorBrush Brush(SqlTokenKind kind)
    {
        if (!_brushes.TryGetValue(kind, out SolidColorBrush? brush))
        {
            brush = new SolidColorBrush(_palette.ForKind(kind));
            _brushes[kind] = brush;
        }

        return brush;
    }

    private void Rebuild()
    {
        ApplyPalette();
        Text = _formatted ? SqlFormatter.Format(_source) : SqlFormatter.Normalize(_source).Trim();

        _lines.Children.Clear();
        _rows.Clear();
        _highlighted.Clear();

        IReadOnlyList<SqlToken> tokens = SqlTokenizer.Tokenize(Text);
        int tokenIndex = 0;
        int number = 0;
        int position = 0;

        while (true)
        {
            int newline = Text.IndexOf('\n', position);
            int length = (newline < 0 ? Text.Length : newline) - position;

            if (++number > MaxRenderedLines)
            {
                AddNotice("… the rest of this statement is not shown (it is unusually long).");
                break;
            }

            AddLine(number, position, length, tokens, ref tokenIndex);

            if (newline < 0)
            {
                break;
            }

            position = newline + 1;
        }

        ApplyHighlight(scrollIntoView: false);
    }

    private void AddLine(int number, int start, int length, IReadOnlyList<SqlToken> tokens, ref int tokenIndex)
    {
        int end = start + length;
        while (tokenIndex < tokens.Count && tokens[tokenIndex].End <= start)
        {
            tokenIndex++;
        }

        TextBlock code = new()
        {
            FontFamily = _mono,
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = Brush(SqlTokenKind.Identifier),
        };

        // A token can straddle the line break (a block comment, an indent run), so clip rather
        // than assume tokens and lines line up.
        for (int probe = tokenIndex; probe < tokens.Count && tokens[probe].Start < end; probe++)
        {
            SqlToken token = tokens[probe];
            int from = Math.Max(token.Start, start);
            int to = Math.Min(token.End, end);
            if (to > from)
            {
                code.Inlines.Add(new Run { Text = Text[from..to], Foreground = Brush(token.Kind) });
            }
        }

        if (code.Inlines.Count == 0)
        {
            // An empty TextBlock has no height, which would collapse blank lines out of the view.
            code.Inlines.Add(new Run { Text = " " });
        }

        Border accent = new() { Width = 3, Background = _transparent };

        Grid row = new() { Background = _transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GutterWidth) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        TextBlock gutter = new()
        {
            FontFamily = _mono,
            FontSize = 12,
            Foreground = _lineNumberBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 10, 0),
            Text = number.ToString(CultureInfo.CurrentCulture),
        };

        Grid.SetColumn(gutter, 1);
        Grid.SetColumn(code, 2);
        row.Children.Add(accent);
        row.Children.Add(gutter);
        row.Children.Add(code);

        _lines.Children.Add(row);
        _rows.Add(new CodeLine(start, length, row, accent, code));
    }

    private void AddNotice(string message) => _lines.Children.Add(new TextBlock
    {
        FontSize = 12,
        FontStyle = Windows.UI.Text.FontStyle.Italic,
        Foreground = _lineNumberBrush,
        Margin = new Thickness(GutterWidth + 3, 6, 0, 0),
        Text = message,
    });

    private void ApplyHighlight(bool scrollIntoView)
    {
        // Only the previously marked lines are cleared: touching every TextBlock in a long
        // statement on every operator click is the one thing that would make this pane feel slow.
        foreach (CodeLine line in _highlighted)
        {
            line.Text.TextHighlighters.Clear();
            line.Row.Background = _transparent;
            line.Accent.Background = _transparent;
        }

        _highlighted.Clear();

        if (_highlight is not { } span)
        {
            return;
        }

        (int spanStart, int spanLength) = span;
        int spanEnd = spanStart + spanLength;
        FrameworkElement? target = null;

        foreach (CodeLine line in _rows)
        {
            int lineEnd = line.Start + line.Length;

            // A blank line inside the span still belongs to it, but has no characters to paint.
            bool touches = line.Length == 0
                ? spanStart <= line.Start && spanEnd > line.Start
                : spanStart < lineEnd && spanEnd > line.Start;
            if (!touches)
            {
                continue;
            }

            int from = Math.Max(0, spanStart - line.Start);
            int to = Math.Min(line.Length, spanEnd - line.Start);
            if (to > from)
            {
                TextHighlighter highlighter = new() { Background = _spanBrush };
                highlighter.Ranges.Add(new TextRange { StartIndex = from, Length = to - from });
                line.Text.TextHighlighters.Add(highlighter);
            }

            line.Row.Background = _rowBrush;
            line.Accent.Background = _accentBrush;
            _highlighted.Add(line);
            target ??= line.Row;
        }

        if (scrollIntoView && target is not null)
        {
            ScrollTo(target);
        }
    }

    private void ScrollTo(FrameworkElement row)
    {
        UpdateLayout();
        if (TryScrollTo(row))
        {
            return;
        }

        // Nothing is measured yet on the first plan load; try again once layout has run.
        DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () => TryScrollTo(row));
    }

    private bool TryScrollTo(FrameworkElement row)
    {
        if (_scroll.ViewportHeight <= 0 || row.ActualHeight <= 0)
        {
            return false;
        }

        double offset = row.TransformToVisual(_scroll).TransformPoint(new Point(0, 0)).Y + _scroll.VerticalOffset;
        double centred = offset - Math.Max(0, (_scroll.ViewportHeight - row.ActualHeight) / 2);
        return _scroll.ChangeView(0, Math.Max(0, centred), null);
    }

    private sealed record CodeLine(int Start, int Length, Grid Row, Border Accent, TextBlock Text);
}
