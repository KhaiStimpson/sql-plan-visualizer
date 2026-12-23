using SqlPlanViz.Capture;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>A profile action that fails says so, and never loses the profiles already saved.</summary>
public sealed class ConnectionProfileStoreTests : IDisposable
{
    private const string FileName = "connection-profiles.json";

    private readonly StorageTestFolder _folder = new();
    private readonly ConnectionProfileStore _store;

    public ConnectionProfileStoreTests() => _store = new ConnectionProfileStore(_folder.PathOf(FileName));

    public void Dispose() => _folder.Dispose();

    private static ConnectionProfile Profile(string name) => new() { Name = name, Server = "made-up.invalid" };

    private IEnumerable<string> Names => _store.Load().Select(p => p.Name);

    [Fact]
    public void SavesRenamesAndDeletes()
    {
        Assert.Null(_store.Save(Profile("b")));
        _store.Save(Profile("a"));
        Assert.Equal(["a", "b"], Names);

        Assert.Equal(ProfileRenameResult.Renamed, _store.Rename("b", "c"));
        Assert.Equal(["a", "c"], Names);

        _store.Remove(Profile("a"));
        Assert.Equal(["c"], Names);
        Assert.Equal([FileName], _folder.FileNames);
    }

    [Fact]
    public void RenameSaysWhyItDidNothing()
    {
        _store.Save(Profile("a"));
        _store.Save(Profile("b"));

        Assert.Equal(ProfileRenameResult.NameInUse, _store.Rename("a", "B"));
        Assert.Equal(ProfileRenameResult.NotFound, _store.Rename("gone", "c"));
        Assert.Equal(["a", "b"], Names);
    }

    [Fact]
    public void AFailedWriteIsReportedAndChangesNothing()
    {
        _store.Save(Profile("a"));
        StorageTestFolder.MakeReadOnly(_store.FilePath);

        Assert.Throws<UnauthorizedAccessException>(() => _store.Save(Profile("b")));
        Assert.Throws<UnauthorizedAccessException>(() => _store.Rename("a", "b"));
        Assert.Throws<UnauthorizedAccessException>(() => _store.Remove(Profile("a")));

        Assert.Equal(["a"], Names);
    }

    [Fact]
    public void AnUnreadableFileIsReportedAndNeverReplaced()
    {
        _store.Save(Profile("a"));
        _store.Save(Profile("b"));

        using (StorageTestFolder.DenyReading(_store.FilePath))
        {
            Assert.Empty(_store.Load(out string? problem));
            Assert.StartsWith("Could not read your saved profiles: ", problem, StringComparison.Ordinal);
            Assert.Throws<UnauthorizedAccessException>(() => _store.Save(Profile("c")));
        }

        Assert.Equal(["a", "b"], Names);
    }

    [Theory]
    [InlineData("[{\"Name\":\"a\",\"Server\":\"made-up")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[null]")]
    public void ADamagedFileIsReportedAndCopiedBeforeItIsReplaced(string damaged)
    {
        File.WriteAllText(_store.FilePath, damaged);

        Assert.Empty(_store.Load(out string? problem));
        Assert.StartsWith("Your saved profiles file is damaged", problem, StringComparison.Ordinal);

        Assert.Equal(_folder.PathOf("connection-profiles.damaged.json"), _store.Save(Profile("b")));
        Assert.Equal(damaged, File.ReadAllText(_folder.PathOf("connection-profiles.damaged.json")));
        Assert.Equal(["b"], Names);
    }

    [Fact]
    public void ASecondDamagedFileDoesNotReplaceTheFirstCopy()
    {
        File.WriteAllText(_store.FilePath, "first");
        _store.Save(Profile("a"));
        File.WriteAllText(_store.FilePath, "second");
        _store.Save(Profile("a"));

        Assert.Equal("first", File.ReadAllText(_folder.PathOf("connection-profiles.damaged.json")));
        Assert.Equal("second", File.ReadAllText(_folder.PathOf("connection-profiles.damaged-2.json")));
    }

    [Fact]
    public void DeletingFromADamagedFileLeavesItAlone()
    {
        File.WriteAllText(_store.FilePath, "damaged");

        _store.Remove(Profile("a"));

        Assert.Equal("damaged", File.ReadAllText(_store.FilePath));
    }
}

/// <summary>Recent connections stay quiet about failures, but never lose the list to one.</summary>
public sealed class RecentConnectionsStoreTests : IDisposable
{
    private readonly StorageTestFolder _folder = new();
    private readonly RecentConnectionsStore _store;

    public RecentConnectionsStoreTests() => _store = new RecentConnectionsStore(_folder.PathOf("recent-connections.json"));

    public void Dispose() => _folder.Dispose();

    private static RecentConnection Target(string server) => new(server, "db", "", AuthMode.Windows);

    [Fact]
    public void AnUnreadableFileIsNotReplaced()
    {
        _store.Record(Target("one.invalid"));
        _store.Record(Target("two.invalid"));

        using (StorageTestFolder.DenyReading(_store.FilePath))
        {
            _store.Record(Target("three.invalid"));
        }

        Assert.Equal(["two.invalid", "one.invalid"], _store.Load().Select(c => c.Server));
    }

    [Fact]
    public void ADamagedFileIsCopiedBeforeItIsReplaced()
    {
        File.WriteAllText(_store.FilePath, "damaged");

        _store.Record(Target("one.invalid"));

        Assert.Equal("damaged", File.ReadAllText(_folder.PathOf("recent-connections.damaged.json")));
        Assert.Equal(["one.invalid"], _store.Load().Select(c => c.Server));
    }
}
