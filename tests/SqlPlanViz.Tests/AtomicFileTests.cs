using SqlPlanViz.Common;
using Xunit;

namespace SqlPlanViz.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly StorageTestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void ReplacesTheFileAndLeavesNothingBehind()
    {
        string path = _folder.PathOf("a.json");
        AtomicFile.WriteAllText(path, "old");
        AtomicFile.WriteAllText(path, "new");

        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal(["a.json"], _folder.FileNames);
    }

    [Fact]
    public void AFailedWriteThrowsAndKeepsTheOldFile()
    {
        string path = _folder.PathOf("a.json");
        AtomicFile.WriteAllText(path, "old");
        StorageTestFolder.MakeReadOnly(path);

        Assert.Throws<UnauthorizedAccessException>(() => AtomicFile.WriteAllText(path, "new"));

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Equal(["a.json"], _folder.FileNames);
    }
}
