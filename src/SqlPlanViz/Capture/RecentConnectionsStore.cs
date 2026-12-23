using SqlPlanViz.Common;

namespace SqlPlanViz.Capture;

/// <summary>
/// One remembered connection target. The password is deliberately absent — recent
/// connections never carry a secret (Phase 5 handles opt-in password storage separately).
/// </summary>
public sealed record RecentConnection(string Server, string Database, string UserId, AuthMode Auth);

/// <summary>
/// Remembers the most recent connection targets (server / database / login / auth — never the
/// password) in a plain JSON file under the per-user local app-data folder.
///
/// The app is <b>unpackaged</b> (<c>WindowsPackageType=None</c>), so <c>ApplicationData.Current</c>
/// throws here. We use <see cref="Environment.SpecialFolder.LocalApplicationData"/> + an app
/// subfolder instead — an ordinary directory this process can always create and write.
/// </summary>
public sealed class RecentConnectionsStore
{
    public const int MaxEntries = 10;

    private readonly JsonListFile<RecentConnection> _file;

    public RecentConnectionsStore()
        : this(DefaultFilePath())
    {
    }

    /// <summary>Test/override seam — point the store at an explicit file.</summary>
    public RecentConnectionsStore(string filePath)
    {
        FilePath = filePath;
        _file = new JsonListFile<RecentConnection>(filePath);
    }

    public string FilePath { get; }

    public static string DefaultFilePath() => AppPaths.In("recent-connections.json");

    /// <summary>Most-recent-first. Never throws — a missing or corrupt file yields an empty list.</summary>
    public IReadOnlyList<RecentConnection> Load() => _file.Load(out _, out _).Take(MaxEntries).ToList();

    /// <summary>
    /// Moves <paramref name="entry"/> to the front, de-duplicated by server + database
    /// (case-insensitive), capped at <see cref="MaxEntries"/>. Blank-server entries are
    /// ignored, and so is one with a password in it: a connection string pasted into the wrong field.
    /// </summary>
    public void Record(RecentConnection entry)
    {
        if (entry is null
            || string.IsNullOrWhiteSpace(entry.Server)
            || ConnectionStringPassword.MayBeIn(entry.Server)
            || ConnectionStringPassword.MayBeIn(entry.Database)
            || ConnectionStringPassword.MayBeIn(entry.UserId))
        {
            return;
        }

        try
        {
            _file.Update(all => all.Where(existing => !SameTarget(existing, entry)).Prepend(entry).Take(MaxEntries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Remembering connections is a convenience — never let a disk failure break connecting.
        }
    }

    private static bool SameTarget(RecentConnection a, RecentConnection b) =>
        string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Database, b.Database, StringComparison.OrdinalIgnoreCase);
}
