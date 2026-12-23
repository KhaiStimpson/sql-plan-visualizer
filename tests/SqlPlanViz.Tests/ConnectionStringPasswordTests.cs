using Microsoft.Data.SqlClient;
using SqlPlanViz.Capture;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>A password is found however it is written, and the rest of the string is kept as typed.</summary>
public sealed class ConnectionStringPasswordTests
{
    [Theory]
    [InlineData("Server=a.invalid;User ID=u;Password=zq9;Encrypt=False", "Server=a.invalid;User ID=u;Encrypt=False", "zq9")]
    [InlineData("server=a.invalid; uid=u; PWD = zq9 ; app=My App;", "server=a.invalid; uid=u; app=My App;", "zq9")]
    [InlineData("Password=\"zq;9\";Server=a.invalid", "Server=a.invalid", "zq;9")]
    [InlineData("Server=a.invalid;Password='zq''9;x=y' ;Database=d", "Server=a.invalid;Database=d", "zq'9;x=y")]
    [InlineData("Server=a.invalid;Password=\"zq\"\"9\"", "Server=a.invalid;", "zq\"9")]
    [InlineData("Server=a.invalid;Pwd=first;Password=zq9", "Server=a.invalid;", "zq9")]
    [InlineData("Server=a.invalid;Password=zq=9", "Server=a.invalid;", "zq=9")]
    [InlineData("Server=a.invalid;\r\nPassword=zq9;\r\nDatabase=d", "Server=a.invalid;\r\nDatabase=d", "zq9")]
    [InlineData("Server=a.invalid;Database=\"Password=no\"", "Server=a.invalid;Database=\"Password=no\"", null)]
    [InlineData("Server=a.invalid;Integrated Security=true", "Server=a.invalid;Integrated Security=true", null)]
    [InlineData("", "", null)]
    public void TakesThePasswordOutAndKeepsTheRest(string text, string expected, string? password)
    {
        Assert.True(ConnectionStringPassword.TrySplit(text, out string without, out string? found));

        Assert.Equal(expected, without);
        Assert.Equal(password, found);
        Assert.Empty(new SqlConnectionStringBuilder(without).Password);
    }

    [Fact]
    public void APasswordThatALaterOneBlanksIsStillTakenOut()
    {
        Assert.True(ConnectionStringPassword.TrySplit("Server=a.invalid;Password=zq9;Password=", out string without, out string? found));

        Assert.DoesNotContain("zq9", without, StringComparison.Ordinal);
        Assert.Null(found);
    }

    [Theory]
    [InlineData("Server=a.invalid;Password=zq;9x=y")]
    [InlineData("Server=a.invalid;Password=\"zq9")]
    [InlineData("Server=a.invalid;Pasword=zq9")]
    [InlineData("Password=zq9;Connect Timeout=99999999999")]
    [InlineData("Server=a.invalid;Password=zq9;Network Library=dbmssocn")]
    [InlineData("Server=a.invalid;Password=zq9;Context Connection=true")]
    public void AStringTheSqlClientCannotReadIsNotSplit(string text) =>
        Assert.False(ConnectionStringPassword.TrySplit(text, out _, out _));

    [Theory]
    [InlineData("Server=a.invalid;User ID=u", true)]
    [InlineData("Server=a.invalid;User ID=u;Password=x", false)]
    [InlineData("Server=a.invalid;User ID=u;Integrated Security=true", false)]
    [InlineData("Server=a.invalid;User ID=u;Authentication=Active Directory Interactive", false)]
    [InlineData("Server=a.invalid", false)]
    [InlineData("Server=a.invalid;User ID=u;Network Library=dbmssocn", false)]
    [InlineData("Server=a.invalid;User ID=u;Context Connection=true", false)]
    public void KnowsWhenToAskForAPassword(string text, bool missing) =>
        Assert.Equal(missing, ConnectionStringPassword.IsMissing(text));

    [Theory]
    [InlineData("Server=a.invalid;User ID=u", "apart")]
    [InlineData("Server=a.invalid;User ID=u;Password=inside", "inside")]
    [InlineData("Server=a.invalid;User ID=u;Authentication=Active Directory Interactive", "")]
    public void PutsThePasswordBackOnlyWhereItIsNeeded(string text, string expected)
    {
        SqlConnectionStringBuilder builder = new(text);

        ConnectionStringPassword.AddTo(builder, "apart");

        Assert.Equal(expected, builder.Password);
    }

    [Theory]
    [InlineData("Server=a.invalid;Password=zq;fragment=y")]
    [InlineData("Password=zq9;Connect Timeout=99999999999")]
    public async Task AParseErrorNeverQuotesAStringWithAPasswordInIt(string text)
    {
        ConnectionSettings settings = new() { UseConnectionString = true, RawConnectionString = text };

        PlanCaptureException error = await Assert.ThrowsAsync<PlanCaptureException>(() => new PlanCaptureService().TestConnectionAsync(settings));

        Assert.Equal("That connection string could not be parsed. Check each setting, and put quotes around a password that has a semicolon in it.", error.Message);
        Assert.DoesNotContain("fragment", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Server=a.invalid;Password=zq9;Network Library=zq9", "'Network Library'")]
    [InlineData("Server=a.invalid;Password=zq9;Context Connection=true", "context connection")]
    public async Task ASettingTheSqlClientRefusesIsNamed(string text, string setting)
    {
        ConnectionSettings settings = new() { UseConnectionString = true, RawConnectionString = text };

        PlanCaptureException error = await Assert.ThrowsAsync<PlanCaptureException>(() => new PlanCaptureService().TestConnectionAsync(settings));

        Assert.StartsWith("That connection string has a setting PlanLens can't use. ", error.Message, StringComparison.Ordinal);
        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("zq9", error.ToString(), StringComparison.Ordinal);
    }
}
