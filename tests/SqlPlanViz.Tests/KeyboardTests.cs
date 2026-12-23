using System.Globalization;
using SqlPlanViz.Common;
using SqlPlanViz.ViewModels;
using Xunit;

namespace SqlPlanViz.Tests;

public class KeyChordTests
{
    private DateTime _now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    private KeyChord Create() => new(() => _now);

    [Fact]
    public void GThenRWithinTheWindowCompletes()
    {
        KeyChord chord = Create();
        Assert.Null(chord.Press('G', out bool first));
        Assert.True(first);
        _now = _now.AddMilliseconds(1100);
        Assert.Equal('R', chord.Press('r', out bool second));
        Assert.True(second);
    }

    [Fact]
    public void GThenRAfter1300MsDoesNothing()
    {
        KeyChord chord = Create();
        chord.Press('G', out _);
        _now = _now.AddMilliseconds(1300);
        Assert.Null(chord.Press('R', out bool consumed));
        Assert.False(consumed);
    }

    [Fact]
    public void ALetterWithoutGIsNotConsumed()
    {
        KeyChord chord = Create();
        Assert.Null(chord.Press('F', out bool consumed));
        Assert.False(consumed);
    }

    [Fact]
    public void ResetAbandonsThePendingChord()
    {
        KeyChord chord = Create();
        chord.Press('G', out _);
        chord.Reset();
        Assert.False(chord.IsPending);
        Assert.Null(chord.Press('C', out bool consumed));
        Assert.False(consumed);
    }
}

public class SelectionHistoryTests
{
    private sealed record Item(string Name);

    [Fact]
    public void BackAndForwardWalkTheSelections()
    {
        SelectionHistory<Item> history = new();
        Item a = new("A");
        Item b = new("B");
        Item c = new("C");
        history.Push(a);
        history.Push(b);
        history.Push(c);

        Assert.Same(b, history.Back());
        Assert.Same(a, history.Back());
        Assert.Null(history.Back());
        Assert.Same(b, history.Forward());
    }

    [Fact]
    public void SelectingAfterGoingBackDropsTheForwardHistory()
    {
        SelectionHistory<Item> history = new();
        Item a = new("A");
        Item b = new("B");
        Item c = new("C");
        Item d = new("D");
        history.Push(a);
        history.Push(b);
        history.Push(c);
        history.Back();
        history.Back();
        history.Forward(); // B
        history.Push(d);

        Assert.False(history.CanGoForward);
        Assert.Same(b, history.Back());
        Assert.Same(a, history.Back());
    }

    [Fact]
    public void HistoryIsCappedAt100()
    {
        SelectionHistory<Item> history = new();
        List<Item> items = Enumerable.Range(0, 150).Select(i => new Item(i.ToString(CultureInfo.CurrentCulture))).ToList();
        items.ForEach(history.Push);

        int steps = 0;
        while (history.Back() is not null)
        {
            steps++;
        }

        Assert.Equal(SelectionHistory<Item>.Capacity - 1, steps);
        Assert.Equal("50", history.Current!.Name);
    }

    [Fact]
    public void ClearForgetsEverything()
    {
        SelectionHistory<Item> history = new();
        history.Push(new Item("A"));
        history.Push(new Item("B"));
        history.Clear();
        Assert.Null(history.Current);
        Assert.False(history.CanGoBack);
    }
}
