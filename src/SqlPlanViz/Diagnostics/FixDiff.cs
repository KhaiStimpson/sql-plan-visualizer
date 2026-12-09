using System.Text;
using System.Text.RegularExpressions;

namespace SqlPlanViz.Diagnostics;

public enum DiffLineKind
{
    /// <summary>An unchanged line shown around an edit so it can be found in the editor.</summary>
    Context,

    /// <summary>A line as it is today, which the change replaces ("−").</summary>
    Removed,

    /// <summary>A line as it will be after the change ("+").</summary>
    Added,

    /// <summary>Unchanged lines skipped between two edits ("…").</summary>
    Gap,
}

/// <summary>
/// One row of a proposed change's diff block. <paramref name="Number"/> is the 1-based line in
/// the SQL as it is today for context and removed rows, and in the SQL after the change for
/// added rows; a script's rows count from 1.
/// </summary>
public sealed record DiffLine(DiffLineKind Kind, int? Number, string Text)
{
    /// <summary>The gutter mark: "−", "+", or nothing — the row background only reinforces it.</summary>
    public string Marker => Kind switch
    {
        DiffLineKind.Removed => "−",
        DiffLineKind.Added => "+",
        _ => string.Empty,
    };

    public string NumberText => Number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    public bool IsRemoved => Kind == DiffLineKind.Removed;

    public bool IsAdded => Kind == DiffLineKind.Added;

    public bool IsGap => Kind == DiffLineKind.Gap;
}

/// <summary>
/// Builds the Fix view's diff blocks from real edits: the source lines an edit touches with one
/// line of context either side, the old lines marked removed and the new ones added, each with
/// its line number. Deliberately line-based and not a general diff: the edits already say
/// exactly what changes, so all this has to do is show those lines before and after.
/// </summary>
public static class FixDiff
{
    /// <summary>The diff for a query rewrite: <paramref name="edits"/> against <paramref name="sourceSql"/>.</summary>
    public static IReadOnlyList<DiffLine> ForEdits(string sourceSql, IReadOnlyList<SqlEdit> edits, int context = 1)
    {
        sourceSql ??= string.Empty;
        var valid = edits
            .Where(e => e.Start >= 0 && e.Length >= 0 && e.Start + e.Length <= sourceSql.Length)
            .OrderBy(e => e.Start)
            .ToList();
        if (valid.Count == 0)
        {
            return [];
        }

        var lineStarts = LineStarts(sourceSql);
        var oldLines = SplitLines(sourceSql);

        // Edits on the same or adjacent lines form one hunk, so two edits in one predicate read
        // as one before/after rather than as two overlapping ones.
        var hunks = new List<(int FirstLine, int LastLine, List<SqlEdit> Edits)>();
        foreach (var edit in valid)
        {
            var first = LineOf(lineStarts, edit.Start);
            var last = LineOf(lineStarts, Math.Max(edit.Start, edit.Start + edit.Length - (edit.Length > 0 ? 1 : 0)));
            if (hunks.Count > 0 && first <= hunks[^1].LastLine + 1)
            {
                var previous = hunks[^1];
                previous.Edits.Add(edit);
                hunks[^1] = (previous.FirstLine, Math.Max(previous.LastLine, last), previous.Edits);
            }
            else
            {
                hunks.Add((first, last, [edit]));
            }
        }

        var lines = new List<DiffLine>();
        var lineShift = 0;
        var lastShown = -1;
        for (var h = 0; h < hunks.Count; h++)
        {
            var (firstLine, lastLine, hunkEdits) = hunks[h];
            // The hunk's own region, edited in isolation: from the start of its first line to
            // the end of its last, so the replacement lines come out whole.
            var regionStart = lineStarts[firstLine];
            var regionEnd = lastLine + 1 < lineStarts.Count ? lineStarts[lastLine + 1] : sourceSql.Length;
            var region = sourceSql[regionStart..regionEnd];
            var edited = new StringBuilder(region);
            foreach (var edit in hunkEdits.OrderByDescending(e => e.Start))
            {
                edited.Remove(edit.Start - regionStart, edit.Length);
                edited.Insert(edit.Start - regionStart, edit.Replacement);
            }

            var removed = SplitLines(TrimFinalNewline(region));
            var added = SplitLines(TrimFinalNewline(edited.ToString()));

            // Context already shown after the previous hunk is not repeated; lines skipped
            // between two hunks become one "…" row.
            var contextStart = Math.Max(Math.Max(0, firstLine - context), lastShown + 1);
            if (lines.Count > 0 && contextStart > lastShown + 1)
            {
                lines.Add(new DiffLine(DiffLineKind.Gap, null, "…"));
            }

            for (var i = contextStart; i < firstLine; i++)
            {
                lines.Add(new DiffLine(DiffLineKind.Context, i + 1, oldLines[i]));
            }

            for (var i = 0; i < removed.Count; i++)
            {
                lines.Add(new DiffLine(DiffLineKind.Removed, firstLine + i + 1, removed[i]));
            }

            for (var i = 0; i < added.Count; i++)
            {
                lines.Add(new DiffLine(DiffLineKind.Added, firstLine + lineShift + i + 1, added[i]));
            }

            var contextEnd = Math.Min(oldLines.Count - 1, lastLine + context);
            if (h + 1 < hunks.Count)
            {
                contextEnd = Math.Min(contextEnd, hunks[h + 1].FirstLine - 1);
            }

            for (var i = lastLine + 1; i <= contextEnd; i++)
            {
                lines.Add(new DiffLine(DiffLineKind.Context, i + 1, oldLines[i]));
            }

            lastShown = Math.Max(lastLine, contextEnd);
            lineShift += added.Count - removed.Count;
        }

        return lines;
    }

    /// <summary>The diff for a script that is new in full: every line added, numbered from 1.</summary>
    public static IReadOnlyList<DiffLine> ForScript(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return [];
        }

        return SplitLines(TrimFinalNewline(script.Trim('\r', '\n')))
            .Select((text, i) => new DiffLine(DiffLineKind.Added, i + 1, text))
            .ToList();
    }

    /// <summary>
    /// What "Copy SQL" puts on the clipboard: the rewritten query, then each database change
    /// under a comment naming it, separated by GO so the whole thing runs as pasted.
    /// </summary>
    public static string ComposeCopyText(string? rewrittenSql, IEnumerable<ProposedChange> scriptChanges)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(rewrittenSql))
        {
            sb.Append(rewrittenSql.TrimEnd());
            sb.AppendLine();
        }

        foreach (var change in scriptChanges.Where(c => !string.IsNullOrWhiteSpace(c.Script)))
        {
            if (sb.Length > 0)
            {
                sb.AppendLine("GO");
                sb.AppendLine();
            }

            sb.Append("-- ").AppendLine(change.Title);
            sb.Append(change.Script!.TrimEnd());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Splits a script into the batches a client would send: GO on a line of its own ends a
    /// batch, as in SSMS and sqlcmd. ADO.NET does not understand GO, so this has to happen
    /// before execution.
    /// </summary>
    public static IReadOnlyList<string> SplitBatches(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return [];
        }

        return BatchSeparator.Split(script)
            .Select(batch => batch.Trim())
            .Where(batch => batch.Length > 0)
            .ToList();
    }

    private static readonly Regex BatchSeparator = new(@"^[ \t]*GO[ \t]*(?:--[^\r\n]*)?\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }

    private static int LineOf(List<int> lineStarts, int offset)
    {
        var index = lineStarts.BinarySearch(offset);
        return index >= 0 ? index : ~index - 1;
    }

    private static List<string> SplitLines(string text) =>
        text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();

    private static string TrimFinalNewline(string text) =>
        text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2]
        : text.EndsWith('\n') ? text[..^1]
        : text;
}
