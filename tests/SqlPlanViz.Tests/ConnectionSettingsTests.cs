using SqlPlanViz.Capture;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>How a pasted connection string is named on screen, which must work for any text.</summary>
public sealed class ConnectionSettingsTests
{
    // One for each kind of exception the SQL client throws.
    [Theory]
    [InlineData("Server=\"a.invalid")]
    [InlineData("Server=a.invalid;Nonsense=1")]
    [InlineData("Server=a.invalid;Integrated Security=1")]
    [InlineData("Server=a.invalid;Min Pool Size=99999999999999999")]
    [InlineData("Server=a.invalid;Context Connection=true")]
    [InlineData("Server=a.invalid;Network Library=dbmssocn")]
    public void AStringTheSqlClientCannotReadStillHasAName(string text)
    {
        ConnectionSettings settings = new() { UseConnectionString = true, RawConnectionString = text };

        Assert.Equal(string.Empty, settings.EffectiveServer);
        Assert.Equal(string.Empty, settings.EffectiveDatabase);
        Assert.Equal("Connection string", settings.DescribeTarget());
        Assert.Equal("Connection string", settings.Describe());
        Assert.True(settings.HasTarget);
    }

    [Theory]
    [InlineData("Server=a.invalid;User ID=u;Password=zq9;Authentication=Active Directory Interactive", "'Authentication=Active Directory Interactive' with 'Password'")]
    [InlineData("Server=a.invalid;User ID=u;Password=zq9;Integrated Security=true;Authentication=SqlPassword", "'Authentication' with 'Integrated Security'")]
    [InlineData("Server=a.invalid;User ID=u;Password=zq9;Min Pool Size=9;Max Pool Size=1", "pool size")]
    public async Task SettingsThatDoNotGoTogetherAreReportedEverywhere(string text, string reason)
    {
        ConnectionSettings settings = new() { UseConnectionString = true, RawConnectionString = text };
        PlanCaptureService capture = new();
        DatabaseContextService context = new();
        Func<Task>[] connects =
        [
            () => capture.TestConnectionAsync(settings),
            () => capture.CaptureAsync(settings, "SELECT 1", CaptureMode.EstimatedOnly),
            () => capture.ExecuteScriptAsync(settings, "SELECT 1"),
            () => context.GetObjectContextAsync(settings, "dbo", "Orders"),
            () => context.GetQueryStoreHistoryAsync(settings),
            () => new CatalogMetadataService().GetAsync(settings, forceRefresh: true),
        ];

        foreach (Func<Task> connect in connects)
        {
            PlanCaptureException error = await Assert.ThrowsAsync<PlanCaptureException>(connect);

            Assert.StartsWith("That connection string has a setting PlanLens can't use. ", error.Message, StringComparison.Ordinal);
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("zq9", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ChoosingAServerIsNotCalledConnected()
    {
        MainViewModel viewModel = new(TimeProvider.System);
        Assert.Equal("Not connected", viewModel.ConnectionLabel);
        List<string?> changed = [];
        viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        viewModel.Connection.Server = "made-up.invalid";
        viewModel.NotifyConnectionChanged();

        Assert.True(viewModel.HasServer);
        Assert.Equal("Server", viewModel.ConnectionLabel);
        Assert.Contains(nameof(MainViewModel.ConnectionLabel), changed);

        viewModel.Disconnect();
        Assert.Equal("Not connected", viewModel.ConnectionLabel);
    }

    [Fact]
    public void AReadableStringIsNamedByServerAndDatabase()
    {
        ConnectionSettings settings = new() { UseConnectionString = true, RawConnectionString = "Server=a.invalid;Database=d" };

        Assert.Equal("a.invalid", settings.EffectiveServer);
        Assert.Equal("d", settings.EffectiveDatabase);
        Assert.Equal("a.invalid · d", settings.DescribeTarget());
        Assert.Equal("a.invalid · d · connection string", settings.Describe());
    }
}
