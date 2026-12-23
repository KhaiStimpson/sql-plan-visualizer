using System.Text;
using Microsoft.Data.SqlClient;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;

namespace SqlPlanViz.Capture;

/// <summary>
/// One error SQL Server reported, with the position it reported it at. The line is one-based
/// and counted within the batch that was sent — which is the composed batch, not the editor's
/// text, so it has to go through <see cref="Editing.ComposedBatch.ToEditorLine"/> before it
/// means anything to the user.
/// </summary>
public sealed record SqlErrorDetail(int Number, int LineNumber, string Message, string? Procedure = null);

public sealed class PlanCaptureException : Exception
{
    public PlanCaptureException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    public PlanCaptureException(string message, IReadOnlyList<SqlErrorDetail> errors, Exception? inner = null)
        : base(message, inner) => Errors = errors;

    /// <summary>
    /// The individual errors, in the order SQL Server reported them. Empty for a failure that
    /// was not a SQL error — a connection that would not open, say.
    /// </summary>
    public IReadOnlyList<SqlErrorDetail> Errors { get; } = [];

    /// <summary>The first error carrying a usable line number, which is the one worth pointing at.</summary>
    public SqlErrorDetail? FirstPositioned => Errors.FirstOrDefault(e => e.LineNumber > 0);
}

/// <summary>
/// Live capture (TDD §6B): run the user's query with Showplan turned on and read the plan
/// back off the connection, so there's no round trip through SSMS.
/// </summary>
public sealed class PlanCaptureService
{
    /// <summary>The column name SQL Server gives the Showplan result set, unchanged since 2005.</summary>
    private const string ShowplanColumn = "Microsoft SQL Server 2005 XML Showplan";

    public async Task<ExecutionPlan> CaptureAsync(
        ConnectionSettings settings,
        string query,
        CaptureMode mode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new PlanCaptureException("Enter a query to capture a plan for.");
        }

        List<string> documents = new();

        try
        {
            await using SqlConnection connection = new(BuildConnectionString(settings));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            // SET SHOWPLAN_XML must be alone in its batch, and issuing the SET separately
            // also keeps a query that legitimately starts with ";WITH" from being mangled.
            string setOn = mode == CaptureMode.Actual
                ? "SET STATISTICS XML ON;"
                : "SET SHOWPLAN_XML ON;";
            string setOff = mode == CaptureMode.Actual
                ? "SET STATISTICS XML OFF;"
                : "SET SHOWPLAN_XML OFF;";

            await ExecuteNonQueryAsync(connection, setOn, settings, cancellationToken).ConfigureAwait(false);

            try
            {
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = query;
                command.CommandTimeout = settings.CommandTimeoutSeconds;

                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                do
                {
                    if (!IsShowplanResultSet(reader))
                    {
                        // The query's own rows. Drain them so the next result set (the plan)
                        // becomes reachable.
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                        }

                        continue;
                    }

                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (!await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
                        {
                            documents.Add(reader.GetString(0));
                        }
                    }
                }
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                // Best effort: if the query failed the connection may be unusable, and the
                // original exception is the one worth surfacing.
                try
                {
                    await ExecuteNonQueryAsync(connection, setOff, settings, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (SqlException)
                {
                }
            }
        }
        catch (SqlException ex)
        {
            throw new PlanCaptureException(DescribeSqlError(ex), Describe(ex), ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlanCaptureException($"Could not connect: {ex.Message}", ex);
        }

        if (documents.Count == 0)
        {
            throw new PlanCaptureException(
                mode == CaptureMode.Actual
                    ? "The query ran but returned no execution plan. Statements like GO batches, "
                      + "or a query that SQL Server did not compile a plan for, produce no Showplan output."
                    : "SQL Server returned no estimated plan for that query.");
        }

        List<PlanStatement> statements = new();
        foreach (string doc in documents)
        {
            statements.AddRange(ShowplanParser.Parse(doc).Statements);
        }

        string label = mode == CaptureMode.Actual ? "Actual plan" : "Estimated plan";
        return new ExecutionPlan
        {
            Statements = statements,
            SourceName = $"{label} · {settings.Describe()}",
        };
    }

    /// <summary>Opens and closes a connection to verify the settings work.</summary>
    public async Task<string> TestConnectionAsync(
        ConnectionSettings settings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqlConnection connection = new(BuildConnectionString(settings));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT @@VERSION;";
            command.CommandTimeout = 15;
            string? version = (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            string firstLine = version?.Split('\n').FirstOrDefault()?.Trim() ?? "Connected";
            return firstLine;
        }
        catch (SqlException ex)
        {
            throw new PlanCaptureException(DescribeSqlError(ex), Describe(ex), ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlanCaptureException($"Could not connect: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Runs one batch of DDL (an index or statistics change from the Fix view) on a fresh
    /// connection. The caller is responsible for the confirmation that names the server; this
    /// only runs it, and turns any failure into a <see cref="PlanCaptureException"/> with
    /// SQL Server's own errors attached.
    /// </summary>
    public async Task ExecuteScriptAsync(ConnectionSettings settings, string script, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return;
        }

        try
        {
            await using SqlConnection connection = new(BuildConnectionString(settings));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, script, settings, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex)
        {
            throw new PlanCaptureException(DescribeSqlError(ex), Describe(ex), ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlanCaptureException($"Could not connect: {ex.Message}", ex);
        }
    }

    private static async Task ExecuteNonQueryAsync(
        SqlConnection connection,
        string sql,
        ConnectionSettings settings,
        CancellationToken cancellationToken)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = settings.CommandTimeoutSeconds;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsShowplanResultSet(SqlDataReader reader) =>
        reader.FieldCount == 1
        && string.Equals(reader.GetName(0), ShowplanColumn, StringComparison.OrdinalIgnoreCase);

    /// <summary>What the SQL client is given, password included: never show, log or save it.</summary>
    public static string BuildConnectionString(ConnectionSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.RawConnectionString))
        {
            return BuildFromRawConnectionString(settings.RawConnectionString.Trim(), settings.Password);
        }

        if (string.IsNullOrWhiteSpace(settings.Server))
        {
            throw new PlanCaptureException("Enter a server name.");
        }

        SqlConnectionStringBuilder builder = new()
        {
            DataSource = settings.Server.Trim(),
            ApplicationName = "Sagaro PlanLens",
            ConnectTimeout = 15,
            Encrypt = settings.Encrypt,
            TrustServerCertificate = settings.TrustServerCertificate,
            MultipleActiveResultSets = false,
        };

        if (!string.IsNullOrWhiteSpace(settings.Database))
        {
            builder.InitialCatalog = settings.Database.Trim();
        }

        switch (settings.Auth)
        {
            case AuthMode.Windows:
                builder.IntegratedSecurity = true;
                break;

            case AuthMode.EntraMfa:
                // Active Directory Interactive drives the browser/popup MFA flow. No
                // UserID / Password — MSAL (bundled with Microsoft.Data.SqlClient) prompts.
                builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryInteractive;
                break;

            default:
                builder.UserID = settings.UserId;
                builder.Password = settings.Password;
                break;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// Connection-string mode: parse the pasted ADO.NET string verbatim (this validates and
    /// normalises it), only supplying <c>ApplicationName</c> / <c>ConnectTimeout</c> when the
    /// string does not already set them, and the password when it is kept apart from the string.
    /// </summary>
    private static string BuildFromRawConnectionString(string raw, string password)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(raw);
        }
        catch (Exception ex) when (ConnectionStringPassword.IsUnsupportedSetting(ex))
        {
            throw new PlanCaptureException($"That connection string has a setting PlanLens can't use. {ex.Message}", ex);
        }
        catch (Exception ex) when (ConnectionStringPassword.IsParseError(ex))
        {
            if (ConnectionStringPassword.MayBeIn(raw))
            {
                // The parser quotes what it didn't expect, which can be part of the password.
                throw new PlanCaptureException("That connection string could not be parsed. Check each setting, and put quotes around a password that has a semicolon in it.");
            }

            throw new PlanCaptureException($"That connection string could not be parsed: {ex.Message}", ex);
        }

        ConnectionStringPassword.AddTo(builder, password);

        if (!builder.ContainsKey("Application Name"))
        {
            builder.ApplicationName = "Sagaro PlanLens";
        }

        if (!builder.ContainsKey("Connect Timeout"))
        {
            builder.ConnectTimeout = 15;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// Unpacks SqlException.Errors into positions the editor can point at. Flattening these
    /// into one message string is what the plan calls out as losing the line number.
    /// </summary>
    private static IReadOnlyList<SqlErrorDetail> Describe(SqlException ex)
    {
        List<SqlErrorDetail> errors = new(ex.Errors.Count);
        foreach (SqlError error in ex.Errors)
        {
            errors.Add(new SqlErrorDetail(
                error.Number,
                error.LineNumber,
                error.Message?.Trim() ?? string.Empty,
                string.IsNullOrEmpty(error.Procedure) ? null : error.Procedure));
        }

        return errors;
    }

    private static string DescribeSqlError(SqlException ex)
    {
        StringBuilder sb = new();
        sb.Append(ex.Message.Trim());

        // The first error is usually the useful one; the rest are transport noise.
        if (ex.Number is 18456)
        {
            sb.Append(" — check the login and password.");
        }
        else if (ex.Number is 4060)
        {
            sb.Append(" — check the database name.");
        }
        else if (ex.Number is -2)
        {
            sb.Append(" — the query exceeded the command timeout.");
        }
        else if (ex.Number is 53 or -1)
        {
            sb.Append(" — check the server name and that the instance is reachable.");
        }

        return sb.ToString();
    }
}
