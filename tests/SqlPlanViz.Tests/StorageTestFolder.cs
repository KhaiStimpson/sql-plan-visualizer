using System.Security.AccessControl;
using System.Security.Principal;

namespace SqlPlanViz.Tests;

/// <summary>A throwaway folder for storage tests, with ways to make a file in it fail.</summary>
internal sealed class StorageTestFolder : IDisposable
{
    public StorageTestFolder() => Directory.CreateDirectory(Root);

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "planlens-storage-" + Guid.NewGuid().ToString("N"));

    public string PathOf(string fileName) => Path.Combine(Root, fileName);

    /// <summary>The names in the folder, so a test can see leftovers and kept copies.</summary>
    public IReadOnlyList<string> FileNames =>
        Directory.GetFiles(Root).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToList();

    /// <summary>Reads work and writes fail.</summary>
    public static void MakeReadOnly(string path) => File.SetAttributes(path, FileAttributes.ReadOnly);

    /// <summary>Reads fail and writes work, until the result is disposed.</summary>
    public static IDisposable DenyReading(string path)
    {
        FileInfo file = new(path);
        FileSystemAccessRule rule = new(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        FileSecurity security = file.GetAccessControl();
        security.AddAccessRule(rule);
        file.SetAccessControl(security);
        return new Undo(() =>
        {
            FileSecurity denied = file.GetAccessControl();
            denied.RemoveAccessRuleSpecific(rule);
            file.SetAccessControl(denied);
        });
    }

    public void Dispose()
    {
        foreach (string file in Directory.GetFiles(Root))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(Root, recursive: true);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
