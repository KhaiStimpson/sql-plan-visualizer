using System.Data;
using SqlPlanViz.Capture;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>Table details, read from rows shaped like the ones SQL Server returns.</summary>
public sealed class ObjectContextTests
{
    private static readonly object?[] HeapRow = [0, null, false, false, null, null, null, null, null];

    private static readonly object?[] OrdinaryIndex = [false, null, 2];

    private static readonly MissingIndexSuggestion ByCustomer = new() { Table = "[Orders]", EqualityColumns = ["[CustomerId]"] };

    [Fact]
    public async Task AHeapWithNoIndexesHasNoneListed()
    {
        DatabaseObjectContext context = await ReadAsync(HeapRow);

        Assert.True(context.IsHeap);
        Assert.Empty(context.Indexes);
        Assert.Equal("dbo.Orders", context.DisplayName);
        Assert.Null(Assert.Single(context.Statistics).LastUpdated);
    }

    [Fact]
    public async Task AHeapListsOnlyItsRealIndexes()
    {
        DatabaseObjectContext context = await ReadAsync(
            HeapRow,
            [2, "IX_Orders", false, false, "CustomerId", false, 1, 0, false],
            [2, "IX_Orders", false, false, "Total", true, 0, 0, false]);

        Assert.True(context.IsHeap);
        DatabaseIndexInfo index = Assert.Single(context.Indexes);
        Assert.Equal("IX_Orders", index.Name);
        Assert.Equal("(CustomerId) INCLUDE (Total)", index.ColumnSummary);
    }

    [Fact]
    public async Task AClusteredTableIsNotAHeap()
    {
        DatabaseObjectContext context = await ReadAsync([1, "PK_Orders", true, true, "OrderId", false, 1, 0, false]);

        Assert.False(context.IsHeap);
        Assert.Equal("Primary key", Assert.Single(context.Indexes).Kind);
    }

    [Fact]
    public async Task AnAddedPartitionColumnIsNotAKey()
    {
        // The order SQL Server returns: a column that isn't a key sorts before the keys.
        DatabaseObjectContext context = await ReadAsync(
            [2, "IX_Orders", false, false, "Region", false, 0, 1, false],
            [2, "IX_Orders", false, false, "CustomerId", false, 1, 0, true],
            [2, "IX_Orders", false, false, "OrderDate", false, 2, 0, false],
            [2, "IX_Orders", false, false, "Total", true, 0, 0, false]);

        DatabaseIndexInfo index = Assert.Single(context.Indexes);
        Assert.Equal(["CustomerId", "OrderDate"], index.KeyColumns);
        Assert.Equal("(CustomerId DESC, OrderDate) INCLUDE (Total) · partitioned by Region", index.ColumnSummary);

        // The index has all three columns, so another one like it is not worth suggesting.
        IndexSuggestionItem item = new(new MissingIndexSuggestion { Table = "[Orders]", EqualityColumns = ["[CustomerId]"], IncludedColumns = ["[Total]", "[Region]"] });
        item.ApplyVerification(context);
        Assert.False(item.CanShowScript);
        Assert.StartsWith("Existing index IX_Orders already covers", item.VerificationText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APartitionColumnThatIsAKeyStaysOne()
    {
        DatabaseObjectContext context = await ReadAsync(
            [1, "PK_Orders", true, true, "OrderId", false, 1, 0, false],
            [1, "PK_Orders", true, true, "Region", false, 2, 1, false]);

        Assert.Equal("(OrderId, Region)", Assert.Single(context.Indexes).ColumnSummary);
    }

    [Fact]
    public void TheTableIsKnownApartFromItsAliasAndIndex()
    {
        PlanNode node = ShowplanParser.Parse(SampleLoader.Load("sql2019-lookup-actual.sqlplan")).Statements
            .SelectMany(s => s.AllNodes)
            .First(n => n.PhysicalOp == "Key Lookup");

        // The name on screen has the alias and index in it, and no table is called that.
        Assert.Equal("dbo.Orders AS o.PK_Orders", node.ObjectName);
        Assert.Equal(("dbo", "Orders"), (node.ObjectSchema, node.ObjectTable));
    }

    [Fact]
    public async Task AMissingIndexOnAHeapIsChecked()
    {
        IndexSuggestionItem item = new(new MissingIndexSuggestion { Table = "[Orders]", EqualityColumns = ["[CustomerId]"] });

        item.ApplyVerification(await ReadAsync(HeapRow));

        Assert.True(item.CanShowScript);
        Assert.StartsWith("Verified against 0 existing indexes", item.VerificationText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null, "Index · disabled", "(CustomerId)", " IX_Orders has these columns but is disabled; rebuilding it may be enough.")]
    [InlineData(false, "([Total]>(5))", "Index", "(CustomerId) WHERE ([Total]>(5))", " IX_Orders has these columns, but only for rows where ([Total]>(5)).")]
    public async Task ADisabledOrFilteredIndexDoesNotCover(bool disabled, string? filter, string kind, string columns, string reason)
    {
        object?[] unusable = [2, "IX_Orders", false, false, "CustomerId", false, 1, 0, false, disabled, filter];
        DatabaseObjectContext context = await ReadAsync(unusable);

        DatabaseIndexInfo index = Assert.Single(context.Indexes);
        Assert.Equal((kind, columns), (index.Kind, index.ColumnSummary));
        IndexSuggestionItem item = Check(ByCustomer, context);
        Assert.True(item.CanShowScript);
        Assert.EndsWith("No covering equivalent was found." + reason, item.VerificationText, StringComparison.Ordinal);

        // One that can be used still counts, whichever comes first.
        item = Check(ByCustomer, await ReadAsync(unusable, [3, "IX_Good", false, false, "CustomerId", false, 1, 0, false]));
        Assert.False(item.CanShowScript);
        Assert.StartsWith("Existing index IX_Good already covers", item.VerificationText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "A", "B", "C")]
    [InlineData(true, "b", "a", "C")]
    [InlineData(true, "B", "A", "C", "E")]
    [InlineData(false, "A", "C", "B")] // The range on C stops the search before B.
    [InlineData(false, "C", "A", "B")]
    [InlineData(false, "E", "A", "B", "C")]
    [InlineData(false, "A", "B")] // C isn't a key.
    [InlineData(false, "A", "B", "E", "C")]
    [InlineData(false, "A")]
    public async Task EqualityColumnsCanBeInAnyOrder(bool covers, params string[] keys)
    {
        MissingIndexSuggestion suggestion = new() { Table = "[Orders]", EqualityColumns = ["[A]", "[B]"], InequalityColumns = ["[C]"], IncludedColumns = ["[D]"] };
        string[] columns = ["A", "B", "C", "D"];
        object?[][] index =
        [
            .. keys.Select((key, i) => new object?[] { 2, "IX", false, false, key, false, i + 1, 0, false }),
            .. columns.Except(keys, StringComparer.OrdinalIgnoreCase).Select(column => new object?[] { 2, "IX", false, false, column, true, 0, 0, false }),
        ];

        Assert.Equal(covers, !Check(suggestion, await ReadAsync(index)).CanShowScript);
    }

    [Theory]
    [InlineData(5, null, "Clustered columnstore", "All columns")]
    [InlineData(6, null, "Nonclustered columnstore", "(CustomerId, Total)")]
    [InlineData(6, "([Total]>(5))", "Nonclustered columnstore", "(CustomerId, Total) WHERE ([Total]>(5))")]
    public async Task AColumnstoreIndexIsNamedAndDoesNotCover(int type, string? filter, string kind, string columns)
    {
        DatabaseObjectContext context = await ReadAsync(
            [2, "CS_Orders", false, false, "CustomerId", true, 0, 0, false, false, filter, type],
            [2, "CS_Orders", false, false, "Total", true, 0, 0, false, false, filter, type]);

        DatabaseIndexInfo index = Assert.Single(context.Indexes);
        Assert.Equal((kind, columns), (index.Kind, index.ColumnSummary));
        IndexSuggestionItem item = Check(ByCustomer, context);
        Assert.True(item.CanShowScript);
        Assert.EndsWith("No covering equivalent was found.", item.VerificationText, StringComparison.Ordinal);
    }

    private static IndexSuggestionItem Check(MissingIndexSuggestion suggestion, DatabaseObjectContext context)
    {
        IndexSuggestionItem item = new(suggestion);
        item.ApplyVerification(context);
        return item;
    }

    /// <summary>An index row can leave out the last columns: not disabled, no filter, nonclustered.</summary>
    private static async Task<DatabaseObjectContext> ReadAsync(params object?[][] indexes)
    {
        using DataSet results = new();
        Add(results, [typeof(string), typeof(string), typeof(long), typeof(double), typeof(double)], ["dbo", "Orders", 5000L, 2.0, 1.0]);
        Add(results, [typeof(int), typeof(string), typeof(bool), typeof(bool), typeof(string), typeof(bool), typeof(byte), typeof(byte), typeof(bool), typeof(bool), typeof(string), typeof(byte)],
            [.. indexes.Select(row => (object?[])[.. row, .. OrdinaryIndex[(row.Length - 9)..]])]);
        Add(results, [typeof(string), typeof(DateTime), typeof(long), typeof(long)], ["_WA_Sys_1", null, null, null]);
        using DataTableReader reader = results.CreateDataReader();
        return (await DatabaseContextService.ReadObjectContextAsync(reader))!;
    }

    private static void Add(DataSet results, Type[] columns, params object?[][] rows)
    {
        DataTable table = results.Tables.Add();
        foreach (Type column in columns)
        {
            table.Columns.Add(null, column);
        }

        foreach (object?[] row in rows)
        {
            table.Rows.Add(row);
        }
    }
}
