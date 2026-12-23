using Microsoft.Data.SqlClient;

namespace SqlPlanViz.Capture;

/// <summary>
/// The one place a connection to SQL Server is opened, so every way it can fail is one the callers
/// handle: a <see cref="SqlException"/>, a <see cref="PlanCaptureException"/> or a cancellation.
/// </summary>
internal static class SqlConnections
{
    public static async Task<SqlConnection> OpenAsync(ConnectionSettings settings, CancellationToken cancellationToken)
    {
        SqlConnection connection = Create(PlanCaptureService.BuildConnectionString(settings));
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            if (ex is SqlException or OperationCanceledException)
            {
                throw;
            }

            throw new PlanCaptureException($"Could not connect: {ex.Message}", ex);
        }
    }

    private static SqlConnection Create(string connectionString)
    {
        try
        {
            return new SqlConnection(connectionString);
        }
        catch (ArgumentException ex)
        {
            // Settings that are fine one by one but not together, such as a password with
            // Microsoft Entra MFA. The message names the settings and never quotes the string.
            throw new PlanCaptureException($"That connection string has a setting PlanLens can't use. {ex.Message}", ex);
        }
    }
}
