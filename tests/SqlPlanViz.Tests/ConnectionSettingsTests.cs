using SqlPlanViz.Capture;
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
