using System.Net;
using System.Net.Sockets;
using SqlPlanViz.Capture;
using SqlPlanViz.Model;
using SqlPlanViz.Parsing;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>Missing-index suggestions and table details follow the chosen server, not the one from when the plan was opened.</summary>
public sealed class IndexSuggestionCheckTests
{
    private const string NoServer = "No live connection is available; DDL is hidden until the suggestion can be checked against sys.indexes.";

    private const string NoDetails = "Capture a plan from a live connection to load object context.";

    // Refused before the SQL client looks for a server, so the answer comes at once.
    private const string Refused = "Server=made-up.invalid;Integrated Security=true;Authentication=SqlPassword";

    private readonly MainViewModel _viewModel = new(TimeProvider.System);

    private IndexSuggestionItem Item => _viewModel.MissingIndexes[0];

    [Fact]
    public void ChoosingAServerAndDisconnectingCheckAgain()
    {
        OpenPlan();
        Assert.Equal(NoServer, Item.VerificationText);

        Choose(Refused);
        Assert.StartsWith("Verification failed: That connection string has a setting PlanLens can't use.", Item.VerificationText, StringComparison.Ordinal);

        // An earlier server said the index was worth having.
        Item.ApplyVerification(new DatabaseObjectContext { RowCount = 50_000 });
        Assert.True(Item.CanShowScript);

        _viewModel.Disconnect();
        Assert.Equal(NoServer, Item.VerificationText);
        Assert.False(Item.CanShowScript);
        Assert.False(Item.IsChecking);
    }

    [Fact]
    public async Task AnAnswerFromAnEarlierServerIsDropped()
    {
        // A server that takes the connection and never answers.
        using TcpListener silent = new(IPAddress.Loopback, 0);
        silent.Start();
        OpenPlan();
        Choose($"Server=tcp:127.0.0.1,{((IPEndPoint)silent.LocalEndpoint).Port};User ID=u;Password=p;Encrypt=False;Connect Retry Count=0;Pooling=False");
        using TcpClient waiting = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Item.IsChecking);
        List<string> texts = [];
        Item.PropertyChanged += (_, _) => texts.Add(Item.VerificationText);

        _viewModel.Disconnect();
        waiting.Close();
        await Task.Delay(500);

        Assert.Equal(NoServer, Item.VerificationText);
        Assert.DoesNotContain(texts, t => t.StartsWith("Verification failed", StringComparison.Ordinal));
    }

    [Fact]
    public void TableDetailsAreReadAgainFromTheNewServerAndClearedWithoutOne()
    {
        OpenPlan();
        SelectATable();
        Assert.Equal(NoDetails, _viewModel.ObjectContextMessage);

        // What an earlier server said about the table.
        _viewModel.SelectedObjectContext = new DatabaseObjectContext { RowCount = 50_000 };
        Choose(Refused);
        Assert.Null(_viewModel.SelectedObjectContext);
        Assert.StartsWith("That connection string has a setting PlanLens can't use.", _viewModel.ObjectContextMessage, StringComparison.Ordinal);

        _viewModel.Disconnect();
        Assert.Null(_viewModel.SelectedObjectContext);
        Assert.Equal(NoDetails, _viewModel.ObjectContextMessage);
        Assert.False(_viewModel.IsLoadingObjectContext);
    }

    [Fact]
    public async Task TableDetailsFromAnEarlierServerAreDropped()
    {
        using TcpListener silent = new(IPAddress.Loopback, 0);
        silent.Start();
        _viewModel.Connection.UseConnectionString = true;
        _viewModel.Connection.RawConnectionString = $"Server=tcp:127.0.0.1,{((IPEndPoint)silent.LocalEndpoint).Port};User ID=u;Password=p;Encrypt=False;Connect Retry Count=0;Pooling=False";
        _viewModel.SelectedNode = new PlanNode { ObjectSchema = "dbo", ObjectTable = "Orders" };
        using TcpClient waiting = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(_viewModel.IsLoadingObjectContext);

        _viewModel.Disconnect();
        List<string?> messages = [];
        _viewModel.PropertyChanged += (_, _) => messages.Add(_viewModel.ObjectContextMessage);
        waiting.Close();
        await Task.Delay(500);

        Assert.Equal(NoDetails, _viewModel.ObjectContextMessage);
        Assert.All(messages, m => Assert.Equal(NoDetails, m));
        Assert.False(_viewModel.IsLoadingObjectContext);
    }

    private void SelectATable() =>
        _viewModel.SelectedNode = _viewModel.SelectedStatement!.AllNodes.First(n => !string.IsNullOrEmpty(n.ObjectTable));

    private void OpenPlan()
    {
        ExecutionPlan plan = ShowplanParser.Parse(SampleLoader.Load("orders-actual.sqlplan"));
        _viewModel.ActivateSessionPlan(new SessionPlanItem { Plan = plan, CapturedAt = default });
        _viewModel.SelectedStatement = plan.Statements.First(s => s.MissingIndexes.Count > 0);
    }

    private void Choose(string connectionString)
    {
        _viewModel.Connection.UseConnectionString = true;
        _viewModel.Connection.RawConnectionString = connectionString;
        _viewModel.NotifyConnectionChanged();
    }
}
