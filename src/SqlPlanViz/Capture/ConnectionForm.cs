namespace SqlPlanViz.Capture;

/// <summary>
/// What is typed in the connect window. Nothing outside the window changes until
/// <see cref="Commit"/>: testing the form or saving it as a profile works on a copy.
/// </summary>
public sealed record ConnectionForm
{
    /// <summary>True when the pasted <see cref="ConnectionString"/> is in use and the other fields are ignored.</summary>
    public bool UseConnectionString { get; init; }

    public string ConnectionString { get; init; } = string.Empty;

    public string Server { get; init; } = string.Empty;

    public string Database { get; init; } = string.Empty;

    public AuthMode Auth { get; init; }

    public string UserId { get; init; } = string.Empty;

    /// <summary>The password for the entry mode in use.</summary>
    public string Password { get; init; } = string.Empty;

    public bool Encrypt { get; init; } = true;

    public bool TrustServerCertificate { get; init; } = true;

    /// <summary>"Remember password", which only a SQL login has.</summary>
    public bool RememberPassword { get; init; }

    /// <summary>The form as settings of its own, shared with nothing.</summary>
    public ConnectionSettings ToSettings() => UseConnectionString
        ? new ConnectionSettings
        {
            UseConnectionString = true,
            RawConnectionString = ConnectionString.Trim(),
            Password = Password,
        }
        : new ConnectionSettings
        {
            Server = Server.Trim(),
            Database = Database.Trim(),
            Auth = Auth,
            UserId = UserId.Trim(),
            Password = Password,
            Encrypt = Encrypt,
            TrustServerCertificate = TrustServerCertificate,
        };

    /// <summary>Tries the form's connection and returns the server's version. Changes nothing.</summary>
    public Task<string> TestAsync(PlanCaptureService capture, CancellationToken cancellationToken = default) =>
        capture.TestConnectionAsync(ToSettings(), cancellationToken);

    /// <summary>
    /// Connect: puts the form in <paramref name="connection"/>, which the whole app uses, and
    /// remembers the server and, when asked, the password. Returns what went wrong with the saved
    /// password, or null; the settings are good either way.
    /// </summary>
    public string? Commit(ConnectionSettings connection, RecentConnectionsStore recent, RememberedPassword passwords)
    {
        connection.CopyFrom(ToSettings());
        if (UseConnectionString)
        {
            // Not in the recent list: the string may have a password in it, and it isn't a form target.
            return null;
        }

        // The server, database, login and kind of sign-in, never the password.
        recent.Record(new RecentConnection(connection.Server, connection.Database, connection.UserId, connection.Auth));
        return ApplyPassword(passwords);
    }

    /// <summary>
    /// Saves a SQL login's password when "Remember password" is ticked, and deletes any saved one
    /// otherwise. Returns what went wrong, or null.
    /// </summary>
    public string? ApplyPassword(RememberedPassword passwords) => UseConnectionString
        ? null
        : passwords.Apply(Server.Trim(), UserId.Trim(), Password, remember: Auth == AuthMode.SqlLogin && RememberPassword);
}
