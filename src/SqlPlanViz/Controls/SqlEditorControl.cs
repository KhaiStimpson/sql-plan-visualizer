using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SqlPlanViz.Editing;
using Windows.Foundation;
using Windows.UI;

namespace SqlPlanViz.Controls;

/// <summary>
/// A native T-SQL editor drawn immediate-mode on Win2D (live-plan-editor-plan.md Phase 1).
///
/// The plan rules out WebView2 and Monaco, so this is a real editor built on the same
/// primitives as <see cref="PlanCanvas"/>: one <see cref="CanvasControl"/>, per-frame drawing,
/// and viewport virtualization so only the visible lines are laid out and painted. Text
/// itself lives in <see cref="SqlDocument"/> and classification in <see cref="TSqlTokenizer"/>;
/// neither knows this control exists, which is what makes them testable off Windows.
///
/// Input arrives through <see cref="Windows.UI.Text.Core.CoreTextEditContext"/> where the
/// system provides one, so IME composition, dead keys and the touch keyboard behave — see
/// <c>SqlEditorControl.Input.cs</c>.
/// </summary>
public sealed partial class SqlEditorControl : UserControl
{
    private const float GutterMarkWidth = 14f;
    private const float LineNumberPadding = 10f;
    private const float TextLeftPadding = 8f;
    /// <summary>Lines drawn beyond the viewport, so a fast scroll never shows a blank band.</summary>
    private const int OverdrawLines = 2;

    private readonly CanvasControl _canvas = new();
    private readonly ScrollBar _verticalScroll = new()
    {
        Orientation = Orientation.Vertical,
        IndicatorMode = ScrollingIndicatorMode.MouseIndicator,
    };

    private readonly ScrollBar _horizontalScroll = new()
    {
        Orientation = Orientation.Horizontal,
        IndicatorMode = ScrollingIndicatorMode.MouseIndicator,
    };

    private readonly DispatcherTimer _caretTimer = new() { Interval = TimeSpan.FromMilliseconds(530) };

    /// <summary>Text layouts for lines currently on screen. Rebuilt only for lines that changed.</summary>
    private readonly Dictionary<int, CanvasTextLayout> _lineLayouts = [];

    private SqlDocument _document = new();
    private TSqlTokenizer _tokenizer;
    private SqlSyntaxTheme _theme = SqlSyntaxTheme.For(isDark: false);

    private CanvasTextFormat _textFormat = null!;
    private CanvasTextFormat _lineNumberFormat = null!;
    private CanvasTextFormat _annotationFormat = null!;

    private float _lineHeight = 17f;
    private float _charWidth = 8f;
    private float _gutterWidth = 56f;

    private int _caret;
    private int _anchor;

    /// <summary>Column the caret "wants" while moving vertically, so up/down across short lines is stable.</summary>
    private int _desiredColumn = -1;

    private double _scrollX;
    private double _scrollY;

    private bool _caretVisible = true;
    private bool _hasFocus;

    /// <summary>The bracket pair to highlight this frame, recomputed on caret move and on edit.</summary>
    private (int Open, int Close)? _bracketMatch;

    public SqlEditorControl()
    {
        _tokenizer = new TSqlTokenizer(_document);
        _tokenizer.Retokenized += (_, _) => InvalidateLineCache();
        _document.Changed += OnDocumentChanged;

        CreateTextFormats();

        _canvas.ClearColor = Colors.Transparent;
        _canvas.CreateResources += OnCreateResources;
        _canvas.Draw += OnDraw;
        _canvas.SizeChanged += (_, _) => UpdateScrollRanges();
        CaretMoved += (_, _) => UpdateBracketMatch();

        _verticalScroll.Scroll += (_, e) => SetScroll(_scrollX, e.NewValue);
        _horizontalScroll.Scroll += (_, e) => SetScroll(e.NewValue, _scrollY);

        Grid grid = new();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid.SetColumn(_canvas, 0);
        Grid.SetRow(_canvas, 0);
        Grid.SetColumn(_verticalScroll, 1);
        Grid.SetRow(_verticalScroll, 0);
        Grid.SetColumn(_horizontalScroll, 0);
        Grid.SetRow(_horizontalScroll, 1);

        grid.Children.Add(_canvas);
        grid.Children.Add(_verticalScroll);
        grid.Children.Add(_horizontalScroll);
        grid.Children.Add(BuildFindOverlay());
        Content = grid;

        IsTabStop = true;
        UseSystemFocusVisuals = true;

        _caretTimer.Tick += (_, _) =>
        {
            _caretVisible = !_caretVisible;
            Redraw();
        };

        AttachInput();
        AttachCompletion();
        ActualThemeChanged += (_, _) => ApplyTheme();
        Loaded += (_, _) => ApplyTheme();
    }

    /// <summary>Raised after any document mutation, including undo and programmatic edits.</summary>
    public event EventHandler? TextChanged;

    public event EventHandler? CaretMoved;

    /// <summary>Raised when a gutter mark is clicked, carrying the mark that was hit (Phase 5).</summary>
    public event EventHandler<GutterMark>? GutterMarkClicked;

    public SqlDocument Document
    {
        get => _document;
        set
        {
            if (ReferenceEquals(_document, value))
            {
                return;
            }

            _document.Changed -= OnDocumentChanged;
            _tokenizer.Detach();

            _document = value ?? new SqlDocument();
            _tokenizer = new TSqlTokenizer(_document);
            _tokenizer.Retokenized += (_, _) => InvalidateLineCache();
            _document.Changed += OnDocumentChanged;

            _caret = _anchor = 0;
            _scrollX = _scrollY = 0;
            DismissCompletion(CompletionDismissReason.DocumentReplaced);
            InvalidateLineCache();
            UpdateScrollRanges();
            Redraw();
        }
    }

    public TSqlTokenizer Tokenizer => _tokenizer;

    /// <summary>Convenience over <see cref="SqlDocument"/> for binding and for the view model.</summary>
    public string Text
    {
        get => _document.Text;
        set
        {
            if (_document.Text == (value ?? string.Empty))
            {
                return;
            }

            _document.SetText(value ?? string.Empty);
            _caret = _anchor = 0;
            DismissCompletion(CompletionDismissReason.DocumentReplaced);
            ScrollToCaret();
        }
    }

    /// <summary>Set while a capture is in flight — the plan requires editing to stop, not the caret.</summary>
    public bool IsReadOnly { get; set; }

    public int CaretOffset => _caret;

    public int SelectionStart => Math.Min(_caret, _anchor);

    public int SelectionLength => Math.Abs(_caret - _anchor);

    public bool HasSelection => _caret != _anchor;

    public string SelectedText => _document.GetText(SelectionStart, SelectionLength);

    /// <summary>Gutter marks to draw (Phase 5). Setting replaces the whole set.</summary>
    public IReadOnlyList<GutterMark> GutterMarks { get; set; } = [];

    public IReadOnlyList<InlineAnnotation> InlineAnnotations { get; set; } = [];

    /// <summary>Toggle for end-of-line annotations, which the plan calls the noisiest surface.</summary>
    public bool ShowInlineAnnotations { get; set; } = true;

    /// <summary>Compile-error squiggles (Phase 4).</summary>
    public IReadOnlyList<EditorSquiggle> Squiggles { get; set; } = [];

    public new double FontSize { get; private set; } = 12;

    /// <summary>Repaints without recomputing anything. Cheap enough for the caret blink.</summary>
    public void Redraw() => _canvas.Invalidate();

    public void SetDecorations(
        IReadOnlyList<GutterMark>? marks = null,
        IReadOnlyList<InlineAnnotation>? annotations = null,
        IReadOnlyList<EditorSquiggle>? squiggles = null)
    {
        if (marks is not null)
        {
            GutterMarks = marks;
        }

        if (annotations is not null)
        {
            InlineAnnotations = annotations;
        }

        if (squiggles is not null)
        {
            Squiggles = squiggles;
        }

        Redraw();
    }

    private void CreateTextFormats()
    {
        // Gauge code: 12px mono at a 1.6 line height. A uniform line spacing keeps every
        // row the same height, so hit testing stays arithmetic.
        float lineSpacing = (float)Math.Round(FontSize * 1.6);
        float baseline = (float)Math.Round(lineSpacing * 0.74);

        _textFormat = new CanvasTextFormat
        {
            FontFamily = Themes.GaugeFonts.MonoSingle,
            FontSize = (float)FontSize,
            WordWrapping = CanvasWordWrapping.NoWrap,
            LineSpacingMode = CanvasLineSpacingMode.Uniform,
            LineSpacing = lineSpacing,
            LineSpacingBaseline = baseline,
        };

        _lineNumberFormat = new CanvasTextFormat
        {
            FontFamily = Themes.GaugeFonts.MonoSingle,
            FontSize = (float)FontSize,
            WordWrapping = CanvasWordWrapping.NoWrap,
            HorizontalAlignment = CanvasHorizontalAlignment.Right,
            LineSpacingMode = CanvasLineSpacingMode.Uniform,
            LineSpacing = lineSpacing,
            LineSpacingBaseline = baseline,
        };

        // End-of-line annotations: 11.5px sans fg-2, on the same baseline as the code.
        _annotationFormat = new CanvasTextFormat
        {
            FontFamily = Themes.GaugeFonts.SansSingle,
            FontSize = (float)FontSize,
            WordWrapping = CanvasWordWrapping.NoWrap,
            LineSpacingMode = CanvasLineSpacingMode.Uniform,
            LineSpacing = lineSpacing,
            LineSpacingBaseline = baseline,
        };
    }

    private void OnCreateResources(CanvasControl sender, Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesEventArgs args)
    {
        MeasureFont(sender);
        InvalidateLineCache();
        UpdateScrollRanges();
    }

    /// <summary>
    /// The font is monospaced, so one measured glyph gives the column width and the line
    /// height — which is what lets scroll extents and hit testing be arithmetic rather than
    /// a text layout per query.
    ///
    /// <see cref="CanvasTextLayout.LayoutBounds"/> is the tight ink box of the drawn glyphs,
    /// not their advance width — it excludes side bearing, so dividing it by the probe length
    /// understates <see cref="_charWidth"/> by a fraction of a pixel per character. That
    /// shortfall compounds across every column to its right, which is why <c>ColumnX</c>-based
    /// carets and highlights used to drift further from the real glyph position the further
    /// right (or the further down a long document) they sat. <see cref="CanvasTextLayout.GetCaretPosition"/>
    /// reports the actual advance metrics the layout used to place glyphs, so it stays exact.
    /// </summary>
    private void MeasureFont(ICanvasResourceCreator resourceCreator)
    {
        const int probeChars = 32;
        using CanvasTextLayout probe = new(resourceCreator, new string('0', probeChars), _textFormat, 0, 0);
        Vector2 caretRegion = probe.GetCaretPosition(probeChars - 1, trailingSideOfCharacter: true);
        _charWidth = (float)caretRegion.X / probeChars;
        _lineHeight = (float)Math.Ceiling(probe.LayoutBounds.Height);
        if (_charWidth <= 0)
        {
            _charWidth = 8f;
        }

        if (_lineHeight <= 0)
        {
            _lineHeight = 17f;
        }
    }

    private void ApplyTheme()
    {
        _theme = SqlSyntaxTheme.Current(ActualTheme == ElementTheme.Dark);
        InvalidateLineCache();
        Redraw();
    }

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (e.IsWholeDocument)
        {
            InvalidateLineCache();
        }
        else
        {
            // A single-line edit only invalidates that line; anything that changed the line
            // count shifts every cached layout below it, so those go too.
            if (e.EndLineAfter != e.EndLineBefore)
            {
                InvalidateLineCache();
            }
            else
            {
                for (int line = e.StartLine; line <= e.EndLineAfter; line++)
                {
                    DisposeLayout(line);
                }
            }
        }

        UpdateScrollRanges();
        UpdateBracketMatch();
        TextChanged?.Invoke(this, EventArgs.Empty);
        NotifyTextChangedToEditContext(e);

        if (FrameworkElementAutomationPeer.FromElement(this) is SqlEditorAutomationPeer peer)
        {
            peer.RaiseTextChanged();
        }

        Redraw();
    }

    private void InvalidateLineCache()
    {
        foreach (CanvasTextLayout layout in _lineLayouts.Values)
        {
            layout.Dispose();
        }

        _lineLayouts.Clear();
        Redraw();
    }

    private void DisposeLayout(int line)
    {
        if (_lineLayouts.Remove(line, out CanvasTextLayout? layout))
        {
            layout.Dispose();
        }
    }

    private CanvasTextLayout GetLineLayout(ICanvasResourceCreator resourceCreator, int line)
    {
        if (_lineLayouts.TryGetValue(line, out CanvasTextLayout? cached))
        {
            return cached;
        }

        string text = _document.GetLineText(line);
        CanvasTextLayout layout = new(resourceCreator, text, _textFormat, 0, 0);

        foreach (ClassifiedSpan span in _tokenizer.SpansForLine(line))
        {
            int start = Math.Clamp(span.Start, 0, text.Length);
            int length = Math.Clamp(span.Length, 0, text.Length - start);
            if (length > 0)
            {
                layout.SetColor(start, length, _theme.For(span.Class));
                if (span.Class == SqlTokenClass.Comment)
                {
                    layout.SetFontStyle(start, length, Windows.UI.Text.FontStyle.Italic);
                }
            }
        }

        // Bound the cache: only visible lines are ever asked for, but a long session of
        // scrolling would otherwise accumulate every line the user passed.
        if (_lineLayouts.Count > 400)
        {
            InvalidateLineCache();
        }

        _lineLayouts[line] = layout;
        return layout;
    }

    // ---- Geometry ----------------------------------------------------------

    private float TextOriginX => _gutterWidth + TextLeftPadding;

    private double ViewportWidth => Math.Max(0, _canvas.ActualWidth - TextOriginX);

    private double ViewportHeight => Math.Max(0, _canvas.ActualHeight);

    private int FirstVisibleLine => Math.Max(0, (int)(_scrollY / _lineHeight) - OverdrawLines);

    private int LastVisibleLine => Math.Min(
        _document.LineCount - 1,
        (int)((_scrollY + ViewportHeight) / _lineHeight) + OverdrawLines);

    /// <summary>Top of a line in canvas coordinates.</summary>
    private float LineTop(int line) => (float)((line * _lineHeight) - _scrollY);

    private float ColumnX(int column) => (float)(TextOriginX + (column * _charWidth) - _scrollX);

    /// <summary>
    /// Same job as <see cref="ColumnX"/>, but anchored to the real glyph advances of
    /// <paramref name="line"/>'s own text layout instead of the uniform <see cref="_charWidth"/>.
    /// DirectWrite pixel-snaps individual glyphs when it draws them, so a run of nominally
    /// equal-width monospace characters can each land a fraction of a pixel differently —
    /// enough, over a dozen-plus columns, for a uniform <c>column * _charWidth</c> estimate to
    /// visibly drift from where the glyphs actually ended up. Highlights, selection and the
    /// caret all need to match the drawn text exactly, so they go through this instead; only
    /// scrollbar-range estimates and similar non-visual math still use the uniform width.
    /// </summary>
    private float ColumnXExact(int line, int column)
    {
        string text = _document.GetLineText(line);
        int clamped = Math.Clamp(column, 0, text.Length);

        float x = 0f;
        if (clamped > 0)
        {
            CanvasTextLayout layout = GetLineLayout(_canvas, line);
            Vector2 region = layout.GetCaretPosition(clamped - 1, trailingSideOfCharacter: true);
            x = (float)region.X;
        }

        // Columns past the end of the line — the faux column used to paint a selected
        // newline, or an inline annotation's left margin — have no glyph to anchor to, so
        // fall back to the uniform column width for that overhang only.
        if (column > text.Length)
        {
            x += (column - text.Length) * _charWidth;
        }

        return (float)(TextOriginX + x - _scrollX);
    }

    /// <summary>Document offset under a canvas point, clamped into the document.</summary>
    private int OffsetAt(Point point)
    {
        int line = Math.Clamp(
            (int)Math.Floor((point.Y + _scrollY) / _lineHeight),
            0,
            _document.LineCount - 1);

        string text = _document.GetLineText(line);
        float localX = (float)(point.X - TextOriginX + _scrollX);
        if (text.Length == 0 || localX <= 0)
        {
            return _document.OffsetOf(line, 0);
        }

        CanvasTextLayout layout = GetLineLayout(_canvas, line);
        layout.HitTest(localX, 0f, out CanvasTextLayoutRegion hit, out bool trailingSide);
        int column = hit.CharacterIndex + (trailingSide ? 1 : 0);
        return _document.OffsetOf(line, Math.Clamp(column, 0, text.Length));
    }

    private void UpdateScrollRanges()
    {
        float contentHeight = _document.LineCount * _lineHeight;
        double maxScrollY = Math.Max(0, contentHeight - ViewportHeight);

        int longestLine = 0;
        for (int i = 0; i < _document.LineCount; i++)
        {
            longestLine = Math.Max(longestLine, _document.GetLineLength(i));
        }

        float contentWidth = (longestLine + 4) * _charWidth;
        double maxScrollX = Math.Max(0, contentWidth - ViewportWidth);

        _verticalScroll.Minimum = 0;
        _verticalScroll.Maximum = maxScrollY;
        _verticalScroll.ViewportSize = ViewportHeight;
        _verticalScroll.SmallChange = _lineHeight;
        _verticalScroll.LargeChange = Math.Max(_lineHeight, ViewportHeight - _lineHeight);
        _verticalScroll.Visibility = maxScrollY > 0.5 ? Visibility.Visible : Visibility.Collapsed;

        _horizontalScroll.Minimum = 0;
        _horizontalScroll.Maximum = maxScrollX;
        _horizontalScroll.ViewportSize = ViewportWidth;
        _horizontalScroll.SmallChange = _charWidth * 4;
        _horizontalScroll.LargeChange = Math.Max(_charWidth, ViewportWidth - _charWidth);
        _horizontalScroll.Visibility = maxScrollX > 0.5 ? Visibility.Visible : Visibility.Collapsed;

        // The gutter grows with the line count so a 4-digit plan does not clip its numbers.
        int digits = Math.Max(2, _document.LineCount.ToString(CultureInfo.CurrentCulture).Length);
        _gutterWidth = GutterMarkWidth + (digits * _charWidth) + (LineNumberPadding * 2);

        SetScroll(Math.Min(_scrollX, maxScrollX), Math.Min(_scrollY, maxScrollY));
    }

    private void SetScroll(double x, double y)
    {
        _scrollX = Math.Clamp(x, 0, Math.Max(0, _horizontalScroll.Maximum));
        _scrollY = Math.Clamp(y, 0, Math.Max(0, _verticalScroll.Maximum));
        _verticalScroll.Value = _scrollY;
        _horizontalScroll.Value = _scrollX;
        NotifyLayoutChangedToEditContext();
        Redraw();
    }

    /// <summary>Brings the caret into view with a line of margin, the way every editor does.</summary>
    public void ScrollToCaret()
    {
        (int line, int column) = _document.PositionOf(_caret);
        double targetY = _scrollY;
        float top = line * _lineHeight;

        if (top < _scrollY)
        {
            targetY = top;
        }
        else if (top + _lineHeight > _scrollY + ViewportHeight)
        {
            targetY = top + _lineHeight - ViewportHeight;
        }

        double targetX = _scrollX;
        float caretX = column * _charWidth;
        if (caretX < _scrollX)
        {
            targetX = Math.Max(0, caretX - (_charWidth * 4));
        }
        else if (caretX + _charWidth > _scrollX + ViewportWidth)
        {
            targetX = caretX + _charWidth - ViewportWidth + (_charWidth * 4);
        }

        SetScroll(targetX, targetY);
    }

    public void ScrollToLine(int line)
    {
        line = Math.Clamp(line, 0, Math.Max(0, _document.LineCount - 1));
        SetScroll(_scrollX, Math.Max(0, (line * _lineHeight) - (ViewportHeight / 3)));
    }

    /// <summary>Caret rectangle in this control's coordinates — the anchor for the completion popup.</summary>
    public Rect CaretRect()
    {
        (int line, int column) = _document.PositionOf(_caret);
        return new Rect(ColumnXExact(line, column), LineTop(line), 1, _lineHeight);
    }

    // ---- Drawing -----------------------------------------------------------

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        CanvasDrawingSession ds = args.DrawingSession;
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;

        ds.FillRectangle(0, 0, width, height, _theme.Background);

        if (_document.LineCount == 0)
        {
            return;
        }

        int first = FirstVisibleLine;
        int last = LastVisibleLine;
        int caretLine = _document.LineOf(_caret);
        int selectionStart = SelectionStart;
        int selectionEnd = selectionStart + SelectionLength;

        // The clause the selected operator maps to: an accent-dim wash across the whole row.
        if (ClauseLines() is var (clauseFirst, clauseLast))
        {
            for (int line = Math.Max(first, clauseFirst); line <= Math.Min(last, clauseLast); line++)
            {
                ds.FillRectangle(0, LineTop(line), width, _lineHeight, _theme.ClauseFill);
            }
        }

        // Current-line wash, drawn under everything else and only when nothing is selected —
        // two highlights fighting over the same line reads as a rendering bug.
        if (!HasSelection && caretLine >= first && caretLine <= last)
        {
            ds.FillRectangle(TextOriginX, LineTop(caretLine), width, _lineHeight, _theme.CurrentLineFill);
        }

        for (int line = first; line <= last; line++)
        {
            float y = LineTop(line);
            int lineStart = _document.GetLineStart(line);
            int lineEnd = _document.GetLineEnd(line);

            // Selection, clipped to this line. A selection that runs past the end of a line
            // draws one extra column so the newline itself looks selected.
            if (SelectionLength > 0 && selectionEnd > lineStart && selectionStart <= lineEnd)
            {
                int from = Math.Max(selectionStart, lineStart) - lineStart;
                int to = Math.Min(selectionEnd, lineEnd) - lineStart;
                int trailingNewline = selectionEnd > lineEnd ? 1 : 0;
                float x0 = ColumnXExact(line, from);
                float x1 = ColumnXExact(line, to + trailingNewline);
                ds.FillRectangle(x0, y, Math.Max(2f, x1 - x0), _lineHeight, _theme.SelectionFill);
            }

            DrawFindMatchesForLine(ds, line, lineStart, lineEnd, y);

            CanvasTextLayout layout = GetLineLayout(sender, line);
            ds.DrawTextLayout(layout, ColumnX(0), y, _theme.Foreground);

            DrawSquigglesForLine(ds, line, lineStart, lineEnd, y);
            DrawInlineAnnotationForLine(ds, line, lineEnd - lineStart, y);
        }

        DrawBracketMatch(ds, first, last);
        DrawGutter(ds, first, last, caretLine, height);
        DrawCaret(ds, caretLine);
    }

    private void DrawGutter(CanvasDrawingSession ds, int first, int last, int caretLine, float height)
    {
        ds.FillRectangle(0, 0, _gutterWidth, height, _theme.GutterBackground);
        ds.DrawLine(_gutterWidth, 0, _gutterWidth, height, _theme.Divider);

        // The clause wash continues under the line numbers, with a 2px accent leading edge.
        if (ClauseLines() is var (clauseFirst, clauseLast))
        {
            for (int line = Math.Max(first, clauseFirst); line <= Math.Min(last, clauseLast); line++)
            {
                ds.FillRectangle(0, LineTop(line), _gutterWidth, _lineHeight, _theme.ClauseFill);
                ds.FillRectangle(0, LineTop(line), 2f, _lineHeight, _theme.ClauseEdge);
            }
        }

        float numberWidth = _gutterWidth - GutterMarkWidth - LineNumberPadding;

        for (int line = first; line <= last; line++)
        {
            float y = LineTop(line);
            Color color = line == caretLine ? _theme.LineNumberActive : _theme.LineNumber;

            using CanvasTextLayout layout = new(
                ds,
                (line + 1).ToString(CultureInfo.CurrentCulture),
                _lineNumberFormat,
                numberWidth,
                _lineHeight);
            ds.DrawTextLayout(layout, GutterMarkWidth, y, color);
        }

        // Marks sit in their own strip at the far left, so they never collide with numbers.
        foreach (GutterMark mark in GutterMarks)
        {
            if (mark.Line < first || mark.Line > last)
            {
                continue;
            }

            float y = LineTop(mark.Line);
            Color color = MarkColor(mark.Kind);
            float cy = y + (_lineHeight / 2);

            if (mark.Kind == GutterMarkKind.Added)
            {
                ds.FillRectangle(3f, y + 2f, 4f, _lineHeight - 4f, color);
            }
            else if (mark.Kind == GutterMarkKind.Error)
            {
                ds.FillCircle(6f, cy, 4f, color);
            }
            else
            {
                // A triangle: up for improved, down for regressed. Direction has to survive
                // being read in greyscale, so shape carries the meaning as well as colour.
                bool up = mark.Kind == GutterMarkKind.Improved;
                float tip = up ? cy - 4f : cy + 4f;
                float baseY = up ? cy + 3f : cy - 3f;
                using CanvasPathBuilder path = new(ds);
                path.BeginFigure(6f, tip);
                path.AddLine(1.5f, baseY);
                path.AddLine(10.5f, baseY);
                path.EndFigure(Microsoft.Graphics.Canvas.Geometry.CanvasFigureLoop.Closed);
                using CanvasGeometry geometry = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePath(path);
                ds.FillGeometry(geometry, color);
            }
        }
    }

    private Color MarkColor(GutterMarkKind kind) => kind switch
    {
        GutterMarkKind.Improved => _theme.Improved,
        GutterMarkKind.Regressed => _theme.Regressed,
        GutterMarkKind.Error => _theme.Error,
        _ => _theme.Added,
    };

    private void DrawSquigglesForLine(CanvasDrawingSession ds, int line, int lineStart, int lineEnd, float y)
    {
        foreach (EditorSquiggle squiggle in Squiggles)
        {
            int start = squiggle.Start;
            int end = squiggle.Start + Math.Max(1, squiggle.Length);
            if (end <= lineStart || start > lineEnd)
            {
                continue;
            }

            int from = Math.Max(start, lineStart) - lineStart;
            int to = Math.Max(from + 1, Math.Min(end, lineEnd) - lineStart);
            float x0 = ColumnXExact(line, from);
            float x1 = ColumnXExact(line, to);
            float baseline = y + _lineHeight - 2f;

            // Hand-drawn zig-zag: Win2D has no squiggle stroke style, and a flat underline
            // is too easily mistaken for a hyperlink.
            bool up = true;
            for (float x = x0; x < x1; x += 3f)
            {
                ds.DrawLine(x, up ? baseline : baseline - 2.5f, Math.Min(x + 3f, x1), up ? baseline - 2.5f : baseline, _theme.Error, 1.2f);
                up = !up;
            }
        }
    }

    private void DrawInlineAnnotationForLine(CanvasDrawingSession ds, int line, int lineLength, float y)
    {
        if (!ShowInlineAnnotations)
        {
            return;
        }

        foreach (InlineAnnotation annotation in InlineAnnotations)
        {
            if (annotation.Line != line || string.IsNullOrWhiteSpace(annotation.Text))
            {
                continue;
            }

            // Right-aligned at the pane's edge (14px in), unless the code runs that far, in
            // which case it trails the line. Always fg-2: the gutter mark carries direction.
            using CanvasTextLayout layout = new(ds, annotation.Text, _annotationFormat, 0, 0);
            float textWidth = (float)layout.LayoutBounds.Width;
            float codeEnd = ColumnXExact(line, lineLength) + 24f;
            float x = Math.Max(codeEnd, (float)ActualWidth - 14f - textWidth);
            ds.DrawTextLayout(layout, x, y, _theme.Annotation);
        }
    }

    private int _clauseStart = -1;
    private int _clauseLength;

    /// <summary>
    /// Marks the clause the selected operator maps to (an accent-dim row wash with a 2px
    /// accent edge). Independent of the selection, so the caret can sit anywhere.
    /// </summary>
    public void HighlightClause(int start, int length)
    {
        _clauseStart = start;
        _clauseLength = length;
        Redraw();
    }

    public void ClearClauseHighlight()
    {
        _clauseStart = -1;
        _clauseLength = 0;
        Redraw();
    }

    private (int First, int Last)? ClauseLines()
    {
        if (_clauseStart < 0 || _clauseLength <= 0 || _document.Length == 0)
        {
            return null;
        }

        int start = Math.Clamp(_clauseStart, 0, _document.Length);
        int end = Math.Clamp(_clauseStart + _clauseLength - 1, start, Math.Max(start, _document.Length - 1));
        return (_document.LineOf(start), _document.LineOf(end));
    }

    private void DrawCaret(CanvasDrawingSession ds, int caretLine)
    {
        if (!_hasFocus || !_caretVisible || IsReadOnly)
        {
            return;
        }

        Rect rect = CaretRect();
        if (rect.X < _gutterWidth)
        {
            return;
        }

        ds.FillRectangle((float)rect.X, (float)rect.Y, 1.6f, _lineHeight, _theme.Caret);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SqlEditorAutomationPeer(this);
}
