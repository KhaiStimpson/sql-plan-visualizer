using SqlPlanViz.Capture;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>The connect window: only Connect may change the app's connection or anything saved.</summary>
public sealed class ConnectionFormTests : IDisposable
{
    private const string Server = "made-up.invalid";
    private const string Login = "made-up-login";

    private readonly StorageTestFolder _folder = new();
    private readonly FakeVault _vault = new();
    private readonly PasswordVaultStore _store;
    private readonly RememberedPassword _passwords;
    private readonly RecentConnectionsStore _recent;

    public ConnectionFormTests()
    {
        _store = new PasswordVaultStore(_vault);
        _passwords = new RememberedPassword(_store);
        _recent = new RecentConnectionsStore(_folder.PathOf("recent-connections.json"));
    }

    public void Dispose() => _folder.Dispose();

    // Unticked, connecting deletes the saved password, so a test that did what Connect does would too.
    private static ConnectionForm SqlLogin => new() { Server = Server, UserId = Login, Password = "typed", Auth = AuthMode.SqlLogin };

    [Theory]
    [InlineData("")]
    [InlineData("in-use.invalid")]
    public async Task ReadingAndTestingTheFormChangeNothing(string inUse)
    {
        ConnectionSettings connection = new() { Server = inUse, Database = "db", CommandTimeoutSeconds = 7 };
        _store.Save(Server, Login, "saved");
        using CancellationTokenSource stopped = new();
        await stopped.CancelAsync();
        ConnectionForm refused = new() { UseConnectionString = true, ConnectionString = "Server=made-up.invalid;Integrated Security=true;Authentication=SqlPassword" };

        // A test that fails, and one stopped because the window closed.
        await Assert.ThrowsAsync<PlanCaptureException>(() => refused.TestAsync(new PlanCaptureService()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SqlLogin.TestAsync(new PlanCaptureService(), stopped.Token));

        // The copy belongs to the window: changing it reaches nothing either.
        SqlLogin.ToSettings().Server = "changed.invalid";

        Assert.Equal(inUse, connection.Server);
        Assert.Equal("db", connection.Database);
        Assert.False(connection.UseConnectionString);
        Assert.Equal("saved", _store.Retrieve(Server, Login));
        Assert.Empty(_folder.FileNames);
    }

    [Fact]
    public void ConnectChangesTheConnectionAndRemembersIt()
    {
        ConnectionSettings connection = new() { UseConnectionString = true, RawConnectionString = "Server=in-use.invalid", CommandTimeoutSeconds = 7 };

        Assert.Null((SqlLogin with { Server = $" {Server} ", Encrypt = false, RememberPassword = true }).Commit(connection, _recent, _passwords));

        Assert.Equal((Server, Login, "typed", AuthMode.SqlLogin), (connection.Server, connection.UserId, connection.Password, connection.Auth));
        Assert.False(connection.UseConnectionString);
        Assert.Empty(connection.RawConnectionString);
        Assert.False(connection.Encrypt);
        Assert.Equal(7, connection.CommandTimeoutSeconds);
        Assert.Equal(Server, Assert.Single(_recent.Load()).Server);
        Assert.Equal("typed", _store.Retrieve(Server, Login));
    }

    [Fact]
    public void AConnectionStringIsUsedButNotRemembered()
    {
        ConnectionSettings connection = new() { Server = "in-use.invalid", UserId = "old" };
        ConnectionForm form = SqlLogin with { UseConnectionString = true, ConnectionString = " Server=made-up.invalid " };

        Assert.Null(form.Commit(connection, _recent, _passwords));

        Assert.Equal("Server=made-up.invalid", connection.RawConnectionString);
        Assert.Equal(Server, connection.EffectiveServer);
        Assert.Empty(connection.Server);
        Assert.Empty(connection.UserId);
        Assert.Empty(_folder.FileNames);
        Assert.Empty(_vault.Passwords);
    }
}
