using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using SqlPlanViz.Common;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>Only one dialog can be open: WinUI throws on a second, and the app closes.</summary>
public sealed class DialogGateTests
{
    private readonly DialogGate _gate = new();
    private readonly TaskCompletionSource<string> _first = new();

    [Fact]
    public async Task ASecondRequestIsIgnoredWhileOneIsOpen()
    {
        Task<string> first = _gate.ShowAsync(() => _first.Task, "ignored");
        Assert.True(_gate.IsOpen);

        Assert.Equal("ignored", await _gate.ShowAsync(MustNotShow, "ignored"));

        _first.SetResult("connect");
        Assert.Equal("connect", await first);
        Assert.False(_gate.IsOpen);
        Assert.Equal("later", await _gate.ShowAsync(() => Task.FromResult("later"), "ignored"));
    }

    [Fact]
    public async Task AMessageWaitsForItsTurn()
    {
        List<string> shown = [];
        Task<string> first = _gate.ShowAsync(() => _first.Task, "ignored");
        TaskCompletionSource<string> second = new();
        Task<string> message = _gate.ShowNextAsync(() => { shown.Add("message"); return second.Task; });
        Task<string> another = _gate.ShowNextAsync(() => { shown.Add("another"); return Task.FromResult("b"); });
        Assert.Empty(shown);

        _first.SetResult("closed");
        await first;

        // Nothing gets in between the two.
        Assert.True(_gate.IsOpen);
        Assert.Equal("ignored", await _gate.ShowAsync(MustNotShow, "ignored"));

        second.SetResult("a");
        Assert.Equal("a", await message);
        Assert.Equal("b", await another);
        Assert.Equal(["message", "another"], shown);
        Assert.False(_gate.IsOpen);
    }

    [Fact]
    public async Task ADialogThatFailsDoesNotBlockTheNext()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _gate.ShowAsync(() => Task.FromException<string>(new InvalidOperationException()), "ignored"));

        Assert.False(_gate.IsOpen);
    }

    /// <summary>The gate only works when every dialog goes through it.</summary>
    [Fact]
    public void EveryDialogIsShownThroughTheGate()
    {
        string source = Path.Combine(TestFolder(), "..", "..", "src", "SqlPlanViz");
        List<string> calls = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(File.ReadLines)
            .Where(line => Regex.IsMatch(line, @"\bdialog\.ShowAsync\b", RegexOptions.IgnoreCase))
            .ToList();

        // The one in MainPage.ShowDialogAsync, which hands it to the gate.
        Assert.Equal("Task<ContentDialogResult> Show() => dialog.ShowAsync().AsTask();", Assert.Single(calls).Trim());
    }

    private static Task<string> MustNotShow() => throw new InvalidOperationException("A second dialog was shown.");

    private static string TestFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
