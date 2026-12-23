using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace SqlPlanViz.Capture;

public sealed record DatabaseObjectContext
{
    public string Schema { get; init; } = string.Empty;
    public string Table { get; init; } = string.Empty;
    public long RowCount { get; init; }
    public double ReservedMb { get; init; }
    public double UsedMb { get; init; }

    /// <summary>True for a table without a clustered index. Its rows aren't in <see cref="Indexes"/>: a heap isn't one.</summary>
    public bool IsHeap { get; init; }
    public IReadOnlyList<DatabaseIndexInfo> Indexes { get; init; } = [];
    public IReadOnlyList<DatabaseStatisticInfo> Statistics { get; init; } = [];

    public string DisplayName => $"{Schema}.{Table}";

    public string RowCountText => RowCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);

    public string SizeText => $"{UsedMb:N1} MB used · {ReservedMb:N1} MB reserved";
}

public sealed record DatabaseIndexInfo
{
    public string Name { get; init; } = string.Empty;
    public bool IsUnique { get; init; }
    public bool IsPrimaryKey { get; init; }
    public IReadOnlyList<string> KeyColumns { get; init; } = [];
    public IReadOnlyList<string> IncludedColumns { get; init; } = [];

    /// <summary>The columns in <see cref="KeyColumns"/> that are sorted descending.</summary>
    public IReadOnlyList<string> DescendingColumns { get; init; } = [];

    /// <summary>
    /// The partition column when it is neither a key nor included. SQL Server adds it to an index on
    /// the table's partitions, so the index has its values but can't seek on it.
    /// </summary>
    public string? PartitionColumn { get; init; }

    /// <summary>The condition of a filtered index, which only has the rows that meet it. Null for an index on every row.</summary>
    public string? Filter { get; init; }

    /// <summary>True for an index that is switched off: SQL Server keeps its definition and never uses it.</summary>
    public bool IsDisabled { get; init; }

    /// <summary>
    /// True for a columnstore index. It has no keys to search by, so it never covers a suggested index;
    /// SQL Server lists its columns as included ones.
    /// </summary>
    public bool IsColumnstore { get; init; }

    public bool IsClustered { get; init; }

    public string ColumnSummary => Columns
        + (Filter is null ? string.Empty : $" WHERE {Filter}")
        + (PartitionColumn is null ? string.Empty : $" · partitioned by {PartitionColumn}");

    private string Columns => IsColumnstore
        ? IsClustered ? "All columns" : $"({string.Join(", ", IncludedColumns)})"
        : $"({string.Join(", ", KeyColumns.Select(c => DescendingColumns.Contains(c) ? c + " DESC" : c))})"
            + (IncludedColumns.Count == 0 ? string.Empty : $" INCLUDE ({string.Join(", ", IncludedColumns)})");

    public string Kind => (IsColumnstore ? IsClustered ? "Clustered columnstore" : "Nonclustered columnstore"
            : IsPrimaryKey ? "Primary key" : IsUnique ? "Unique" : "Index")
        + (IsDisabled ? " · disabled" : string.Empty);
}

public sealed record DatabaseStatisticInfo
{
    public string Name { get; init; } = string.Empty;
    public DateTime? LastUpdated { get; init; }
    public long? Rows { get; init; }
    public long? ModificationCount { get; init; }

    public string Detail => $"Updated {(LastUpdated is null ? "unknown" : LastUpdated.Value.ToString("g", CultureInfo.CurrentCulture))}"
        + $" · {(Rows is null ? "?" : Rows.Value.ToString("N0", CultureInfo.CurrentCulture))} rows"
        + $" · {(ModificationCount is null ? "?" : ModificationCount.Value.ToString("N0", CultureInfo.CurrentCulture))} modified";
}

public sealed record QueryStorePlanEntry
{
    public long QueryId { get; init; }
    public long PlanId { get; init; }
    public DateTimeOffset? LastExecutionTime { get; init; }
    public long ExecutionCount { get; init; }
    public double AverageDurationMs { get; init; }
    public string QueryText { get; init; } = string.Empty;
    public string PlanXml { get; init; } = string.Empty;

    public string Title => QueryText.Replace('\r', ' ').Replace('\n', ' ').Trim() is { Length: > 90 } text ? text[..90] + "…" : QueryText.Replace('\r', ' ').Replace('\n', ' ').Trim();
    public string Detail => $"Plan {PlanId} · {ExecutionCount:N0} executions · {AverageDurationMs:N1} ms avg · {(LastExecutionTime is null ? "never" : LastExecutionTime.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))}";
}

/// <summary>Read-only catalog and DMV lookups used to judge plan suggestions against the live database.</summary>
public sealed class DatabaseContextService
{
    /// <summary>The index_id sys.indexes gives the rows of a table without a clustered index.</summary>
    private const int HeapIndexId = 0;

    // The sys.indexes types this file tells apart.
    private const byte ClusteredIndexType = 1;
    private const byte ClusteredColumnstoreType = 5;
    private const byte NonclusteredColumnstoreType = 6;

    public async Task<IReadOnlyList<QueryStorePlanEntry>> GetQueryStoreHistoryAsync(
        ConnectionSettings settings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqlConnection connection = await SqlConnections.OpenAsync(settings, cancellationToken).ConfigureAwait(false);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandTimeout = settings.CommandTimeoutSeconds;
            command.CommandText = QueryStoreSql;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await ReadQueryStoreHistoryAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or PlanCaptureException))
        {
            // Not only SQL Server's own errors: nothing above handles one from the connection or a row.
            throw HistoryUnreadable(ex);
        }
    }

    /// <summary>Reads the rows of <see cref="QueryStoreSql"/>, most recently run first. Any failure is a <see cref="PlanCaptureException"/>. Public for the tests.</summary>
    public static async Task<IReadOnlyList<QueryStorePlanEntry>> ReadQueryStoreHistoryAsync(
        DbDataReader reader,
        CancellationToken cancellationToken = default)
    {
        try
        {
            List<QueryStorePlanEntry> entries = new();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(new QueryStorePlanEntry
                {
                    QueryId = reader.GetInt64(0),
                    PlanId = reader.GetInt64(1),
                    LastExecutionTime = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false),
                    ExecutionCount = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? 0 : Convert.ToInt64(reader.GetValue(3), CultureInfo.CurrentCulture),
                    AverageDurationMs = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? 0 : Convert.ToDouble(reader.GetValue(4), CultureInfo.CurrentCulture),
                    QueryText = reader.GetString(5),
                    PlanXml = reader.GetString(6),
                });
            }

            return entries;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw HistoryUnreadable(ex);
        }
    }

    private static PlanCaptureException HistoryUnreadable(Exception ex) =>
        new($"Could not read Query Store history: {ex.Message}", ex);

    public async Task<DatabaseObjectContext?> GetObjectContextAsync(
        ConnectionSettings settings,
        string? schema,
        string table,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqlConnection connection = await SqlConnections.OpenAsync(settings, cancellationToken).ConfigureAwait(false);

            await using SqlCommand command = connection.CreateCommand();
            command.CommandTimeout = settings.CommandTimeoutSeconds;
            command.CommandText = ContextSql;
            command.Parameters.AddWithValue("@objectName", QualifiedName(schema, table));

            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await ReadObjectContextAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or PlanCaptureException))
        {
            // Not only SQL Server's own errors: nothing above handles one from the connection or a row.
            throw new PlanCaptureException($"Could not read database context: {ex.Message}", ex);
        }
    }

    /// <summary>Reads the three results of <see cref="ContextSql"/>, or null when there is no such table. Public for the tests.</summary>
    public static async Task<DatabaseObjectContext?> ReadObjectContextAsync(
        DbDataReader reader,
        CancellationToken cancellationToken = default)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string schema = reader.GetString(0);
        string table = reader.GetString(1);
        long rowCount = reader.GetInt64(2);
        double reservedMb = reader.GetDouble(3);
        double usedMb = reader.GetDouble(4);

        bool isHeap = false;
        Dictionary<int, MutableIndex> indexRows = new();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            int indexId = reader.GetInt32(0);
            if (indexId == HeapIndexId)
            {
                // The table's own rows, not an index: the row has no name and no columns.
                isHeap = true;
                continue;
            }

            if (!indexRows.TryGetValue(indexId, out MutableIndex? index))
            {
                index = new MutableIndex(reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3))
                {
                    IsDisabled = reader.GetBoolean(9),
                    Type = reader.GetByte(11),
                    Filter = await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(10),
                };
                indexRows[indexId] = index;
            }

            if (!await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false))
            {
                string column = reader.GetString(4);
                bool isKey = reader.GetByte(6) > 0;
                if (reader.GetBoolean(5))
                {
                    index.Included.Add(column);
                }
                else if (!isKey && reader.GetByte(7) > 0)
                {
                    index.PartitionColumn = column;
                }
                else
                {
                    index.Keys.Add(column);
                    if (reader.GetBoolean(8))
                    {
                        index.Descending.Add(column);
                    }
                }
            }
        }

        List<DatabaseStatisticInfo> statistics = new();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            statistics.Add(new DatabaseStatisticInfo
            {
                Name = reader.GetString(0),
                LastUpdated = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetDateTime(1),
                Rows = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(2),
                ModificationCount = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(3),
            });
        }

        return new DatabaseObjectContext
        {
            Schema = schema,
            Table = table,
            RowCount = rowCount,
            ReservedMb = reservedMb,
            UsedMb = usedMb,
            IsHeap = isHeap,
            Indexes = indexRows.Values.Select(index => index.ToInfo()).ToList(),
            Statistics = statistics,
        };
    }

    private static string QualifiedName(string? schema, string table) =>
        string.IsNullOrEmpty(schema) ? Bracket(table) : $"{Bracket(schema)}.{Bracket(table)}";

    private static string Bracket(string name) => $"[{name.Trim('[', ']')}]";

    private sealed class MutableIndex(string name, bool unique, bool primaryKey)
    {
        public List<string> Keys { get; } = [];
        public List<string> Included { get; } = [];
        public List<string> Descending { get; } = [];
        public string? PartitionColumn { get; set; }
        public byte Type { get; init; }
        public string? Filter { get; init; }
        public bool IsDisabled { get; init; }

        public DatabaseIndexInfo ToInfo() => new()
        {
            Name = name,
            IsUnique = unique,
            IsPrimaryKey = primaryKey,
            KeyColumns = Keys,
            IncludedColumns = Included,
            DescendingColumns = Descending,
            PartitionColumn = PartitionColumn,
            Filter = Filter,
            IsDisabled = IsDisabled,
            IsClustered = Type is ClusteredIndexType or ClusteredColumnstoreType,
            IsColumnstore = Type is ClusteredColumnstoreType or NonclusteredColumnstoreType,
        };
    }

    private const string ContextSql = """
        DECLARE @objectId int = OBJECT_ID(@objectName);

        SELECT s.name, t.name,
               CONVERT(bigint, COALESCE(SUM(CASE WHEN ps.index_id IN (0,1) THEN ps.row_count ELSE 0 END), 0)),
               CONVERT(float, COALESCE(SUM(ps.reserved_page_count), 0)) * 8.0 / 1024.0,
               CONVERT(float, COALESCE(SUM(ps.used_page_count), 0)) * 8.0 / 1024.0
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        LEFT JOIN sys.dm_db_partition_stats ps ON ps.object_id = t.object_id
        WHERE t.object_id = @objectId
        GROUP BY s.name, t.name;

        SELECT i.index_id, i.name, i.is_unique, i.is_primary_key, c.name, ic.is_included_column,
               ic.key_ordinal, ic.partition_ordinal, ic.is_descending_key,
               i.is_disabled, i.filter_definition, i.type
        FROM sys.indexes i
        LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
        LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE i.object_id = @objectId AND i.is_hypothetical = 0
        ORDER BY i.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;

        SELECT st.name, sp.last_updated, CONVERT(bigint, sp.rows), CONVERT(bigint, sp.modification_counter)
        FROM sys.stats st
        OUTER APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) sp
        WHERE st.object_id = @objectId
        ORDER BY st.name;
        """;

    private const string QueryStoreSql = """
        SELECT TOP (100)
               q.query_id,
               p.plan_id,
               MAX(rs.last_execution_time),
               COALESCE(SUM(CONVERT(bigint, rs.count_executions)), 0),
               COALESCE(SUM(CONVERT(float, rs.avg_duration) * rs.count_executions)
                        / NULLIF(SUM(CONVERT(float, rs.count_executions)), 0) / 1000.0, 0),
               qt.query_sql_text,
               CONVERT(nvarchar(max), p.query_plan)
        FROM sys.query_store_query_text qt
        JOIN sys.query_store_query q ON q.query_text_id = qt.query_text_id
        JOIN sys.query_store_plan p ON p.query_id = q.query_id
        LEFT JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
        WHERE p.query_plan IS NOT NULL
        GROUP BY q.query_id, p.plan_id, qt.query_sql_text, p.query_plan
        ORDER BY MAX(rs.last_execution_time) DESC;
        """;
}
