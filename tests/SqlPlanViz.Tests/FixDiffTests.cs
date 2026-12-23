using SqlPlanViz.Diagnostics;
using Xunit;

namespace SqlPlanViz.Tests;

public sealed class FixDiffTests
{
    private const string Sql =
        "SELECT o.OrderId, o.Total\r\n" +
        "FROM dbo.Orders AS o\r\n" +
        "WHERE o.CustomerId = @CustomerId\r\n" +
        "  AND YEAR(o.OrderDate) = 2024\r\n" +
        "ORDER BY o.OrderDate DESC;";

    private static SqlEdit EditFor(string sql, string before, string after) =>
        new(sql.IndexOf(before, StringComparison.Ordinal), before.Length, after);

    [Fact]
    public void Rewrite_shows_the_edited_line_removed_and_added_with_one_line_of_context()
    {
        SqlEdit edit = EditFor(Sql, "YEAR(o.OrderDate) = 2024", "o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'");

        IReadOnlyList<DiffLine> lines = FixDiff.ForEdits(Sql, [edit]);

        Assert.Collection(
            lines,
            l => Assert.Equal((DiffLineKind.Context, 3, "WHERE o.CustomerId = @CustomerId"), (l.Kind, l.Number, l.Text)),
            l => Assert.Equal((DiffLineKind.Removed, 4, "  AND YEAR(o.OrderDate) = 2024"), (l.Kind, l.Number, l.Text)),
            l => Assert.Equal((DiffLineKind.Added, 4, "  AND o.OrderDate >= '2024-01-01' AND o.OrderDate < '2025-01-01'"), (l.Kind, l.Number, l.Text)),
            l => Assert.Equal((DiffLineKind.Context, 5, "ORDER BY o.OrderDate DESC;"), (l.Kind, l.Number, l.Text)));
        Assert.Equal("−", lines[1].Marker);
        Assert.Equal("+", lines[2].Marker);
        Assert.Equal(string.Empty, lines[0].Marker);
    }

    [Fact]
    public void An_edit_that_adds_lines_numbers_the_added_lines_after_the_change()
    {
        SqlEdit edit = EditFor(Sql, "YEAR(o.OrderDate) = 2024", "o.OrderDate >= '2024-01-01'\r\n  AND o.OrderDate < '2025-01-01'");

        IReadOnlyList<DiffLine> lines = FixDiff.ForEdits(Sql, [edit]);

        List<DiffLine> added = lines.Where(l => l.Kind == DiffLineKind.Added).ToList();
        Assert.Equal([4, 5], added.Select(l => l.Number!.Value));
        Assert.Equal("  AND o.OrderDate < '2025-01-01'", added[1].Text);

        // Trailing context keeps its number in today's SQL.
        Assert.Equal(5, lines[^1].Number);
        Assert.Equal(DiffLineKind.Context, lines[^1].Kind);
    }

    [Fact]
    public void Distant_edits_become_separate_hunks_with_a_gap_row()
    {
        string sql = string.Join("\n", Enumerable.Range(1, 10).Select(i => $"line {i}"));
        SqlEdit first = EditFor(sql, "line 2", "LINE 2");
        SqlEdit second = EditFor(sql, "line 9", "LINE 9");

        IReadOnlyList<DiffLine> lines = FixDiff.ForEdits(sql, [second, first]);

        Assert.Single(lines, l => l.Kind == DiffLineKind.Gap);
        Assert.Equal(
            ["1 ", "2 line 2", "2 LINE 2", "3 ", " …", "8 ", "9 line 9", "9 LINE 9", "10 "],
            lines.Select(l => $"{l.NumberText} {(l.Kind is DiffLineKind.Context ? string.Empty : l.Text)}"));
    }

    [Fact]
    public void Adjacent_context_is_not_repeated_between_nearby_hunks()
    {
        string sql = "a\nb\nc\nd\ne";
        IReadOnlyList<DiffLine> lines = FixDiff.ForEdits(sql, [EditFor(sql, "b", "B"), EditFor(sql, "d", "D")]);

        Assert.DoesNotContain(lines, l => l.Kind == DiffLineKind.Gap);
        Assert.Single(lines, l => l.Kind == DiffLineKind.Context && l.Number == 3);
    }

    [Fact]
    public void Out_of_range_edits_are_ignored()
    {
        Assert.Empty(FixDiff.ForEdits("SELECT 1", [new SqlEdit(50, 2, "x")]));
    }

    [Fact]
    public void Script_lines_are_all_added_and_numbered_from_one()
    {
        IReadOnlyList<DiffLine> lines = FixDiff.ForScript("CREATE NONCLUSTERED INDEX [IX_Orders_CustomerId_OrderDate]\r\nON [dbo].[Orders] ([CustomerId], [OrderDate] DESC)\r\nINCLUDE ([Total]);\r\n");

        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Equal(DiffLineKind.Added, l.Kind));
        Assert.Equal([1, 2, 3], lines.Select(l => l.Number!.Value));
    }

    [Fact]
    public void Copy_text_puts_the_query_first_then_each_script_after_go()
    {
        ProposedChange index = new()
        {
            Title = "Add one index",
            Kind = ChangeKind.Index,
            Safety = ChangeSafety.ChangesDatabase,
            Explanation = "x",
            Script = "CREATE INDEX IX ON dbo.Orders (CustomerId);",
        };

        string text = FixDiff.ComposeCopyText("SELECT 1;", [index]);

        Assert.Equal("SELECT 1;\r\nGO\r\n\r\n-- Add one index\r\nCREATE INDEX IX ON dbo.Orders (CustomerId);\r\n".Replace("\r\n", Environment.NewLine), text);
    }

    [Fact]
    public void Batches_split_on_go_lines_only()
    {
        IReadOnlyList<string> batches = FixDiff.SplitBatches("CREATE INDEX a ON t (c);\r\nGO\r\nUPDATE STATISTICS t;\ngo -- done\nSELECT 'GO';");

        Assert.Equal(["CREATE INDEX a ON t (c);", "UPDATE STATISTICS t;", "SELECT 'GO';"], batches);
    }
}
