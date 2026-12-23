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
    private static readonly object?[] HeapRow = [0, null, false, false, null, null];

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
            [2, "IX_Orders", false, false, "CustomerId", false],
            [2, "IX_Orders", false, false, "Total", true]);

        Assert.True(context.IsHeap);
        DatabaseIndexInfo index = Assert.Single(context.Indexes);
        Assert.Equal("IX_Orders", index.Name);
        Assert.Equal("(CustomerId) INCLUDE (Total)", index.ColumnSummary);
    }

    [Fact]
    public async Task AClusteredTableIsNotAHeap()
    {
        DatabaseObjectContext context = await ReadAsync([1, "PK_Orders", true, true, "OrderId", false]);

        Assert.False(context.IsHeap);
        Assert.Equal("Primary key", Assert.Single(context.Indexes).Kind);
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

    private static async Task<DatabaseObjectContext> ReadAsync(params object?[][] indexes)
    {
        using DataSet results = new();
        Add(results, [typeof(string), typeof(string), typeof(long), typeof(double), typeof(double)], ["dbo", "Orders", 5000L, 2.0, 1.0]);
        Add(results, [typeof(int), typeof(string), typeof(bool), typeof(bool), typeof(string), typeof(bool)], indexes);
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
