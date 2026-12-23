using System.Data;
using System.Globalization;
using SqlPlanViz.Capture;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>Query Store history, read from rows with the column types SQL Server returns.</summary>
public sealed class QueryStoreHistoryTests
{
    [Fact]
    public async Task ReadsTheColumnTypesSqlServerReturns()
    {
        // No time zone is 13:30 ahead, so the time on screen is never the one in the row.
        DateTimeOffset lastRun = new(2026, 3, 4, 23, 45, 0, new TimeSpan(13, 30, 0));
        using DataTable rows = Rows();
        rows.Rows.Add(7L, 9L, lastRun, 3L, 1.5, "SELECT 1", "<ShowPlanXML/>");
        rows.Rows.Add(8L, 10L, DBNull.Value, DBNull.Value, DBNull.Value, "SELECT 2", "<ShowPlanXML/>");
        using DataTableReader reader = rows.CreateDataReader();

        IReadOnlyList<QueryStorePlanEntry> entries = await DatabaseContextService.ReadQueryStoreHistoryAsync(reader);

        Assert.Equal([7L, 8L], entries.Select(e => e.QueryId));
        Assert.Equal(lastRun, entries[0].LastExecutionTime);
        Assert.Equal(3, entries[0].ExecutionCount);
        Assert.Equal(1.5, entries[0].AverageDurationMs);
        Assert.EndsWith(lastRun.LocalDateTime.ToString("g", CultureInfo.CurrentCulture), entries[0].Detail, StringComparison.Ordinal);
        Assert.Null(entries[1].LastExecutionTime);
        Assert.EndsWith("never", entries[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARowThatCannotBeReadIsReported()
    {
        // The query text is never null, so nothing checks for it.
        using DataTable rows = Rows();
        rows.Rows.Add(7L, 9L, DBNull.Value, 3L, 1.5, DBNull.Value, "<ShowPlanXML/>");
        using DataTableReader reader = rows.CreateDataReader();

        PlanCaptureException error = await Assert.ThrowsAsync<PlanCaptureException>(() => DatabaseContextService.ReadQueryStoreHistoryAsync(reader));

        Assert.StartsWith("Could not read Query Store history: ", error.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidCastException>(error.InnerException);
    }

    [Fact]
    public async Task AFailureThatIsNotFromSqlServerIsShown()
    {
        // The SQL client refuses this pair of settings before it looks for the server.
        MainViewModel viewModel = new(TimeProvider.System);
        viewModel.Connection.UseConnectionString = true;
        viewModel.Connection.RawConnectionString = "Server=made-up.invalid;Integrated Security=true;Authentication=SqlPassword";

        await viewModel.LoadQueryStoreAsync();

        Assert.StartsWith("That connection string has a setting PlanLens can't use. ", viewModel.QueryStoreMessage, StringComparison.Ordinal);
        Assert.False(viewModel.IsLoadingQueryStore);
    }

    private static DataTable Rows()
    {
        DataTable table = new();
        table.Columns.Add("query_id", typeof(long));
        table.Columns.Add("plan_id", typeof(long));
        table.Columns.Add("last_execution_time", typeof(DateTimeOffset));
        table.Columns.Add("executions", typeof(long));
        table.Columns.Add("average_ms", typeof(double));
        table.Columns.Add("query_sql_text", typeof(string));
        table.Columns.Add("query_plan", typeof(string));
        return table;
    }
}
