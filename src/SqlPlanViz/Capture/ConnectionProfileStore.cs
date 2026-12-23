using System.Text.Json.Serialization;
using SqlPlanViz.Common;

namespace SqlPlanViz.Capture;

/// <summary>
/// One user-named connection profile — the full form config (or a raw connection string),
/// minus the secret. <see cref="PasswordIsVaulted"/> records that a SQL-auth password for
/// <see cref="Server"/> + <see cref="UserId"/> lives in Windows Credential Manager
/// (<see cref="PasswordVaultStore"/>); <see cref="IsRawConnectionString"/> records that
/// <see cref="RawConnectionString"/> is authoritative and the other fields are ignored. Its
/// password is in the vault too, under a <see cref="PasswordKey"/> of its own.
/// </summary>
public sealed class ConnectionProfile
{
    public ConnectionProfile()
    {
    }

    public ConnectionProfile(
        string name,
        string server,
        string database,
        AuthMode auth,
        string userId,
        bool encrypt,
        bool trustServerCertificate,
        bool passwordIsVaulted,
        bool isRawConnectionString,
        string rawConnectionString)
    {
        Name = name;
        Server = server;
        Database = database;
        Auth = auth;
        UserId = userId;
        Encrypt = encrypt;
        TrustServerCertificate = trustServerCertificate;
        PasswordIsVaulted = passwordIsVaulted;
        IsRawConnectionString = isRawConnectionString;
        RawConnectionString = rawConnectionString;
    }

    /// <summary>The vault's "server" for every connection string's password; the "login" is its key.</summary>
    internal const string ConnectionStringOwner = "connection string";

    public string Name { get; set; } = string.Empty;

    public string Server { get; set; } = string.Empty;

    public string Database { get; set; } = string.Empty;

    public AuthMode Auth { get; set; } = AuthMode.Windows;

    public string UserId { get; set; } = string.Empty;

    public bool Encrypt { get; set; } = true;

    public bool TrustServerCertificate { get; set; } = true;

    public bool PasswordIsVaulted { get; set; }

    public bool IsRawConnectionString { get; set; }

    /// <summary>Never has a password in it, except in a file from an earlier version.</summary>
    public string RawConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Names the saved password of a connection string, or empty when none is saved. Random
    /// rather than server and login: two strings can use one login with different passwords, and
    /// a string can have no login at all.
    /// </summary>
    public string PasswordKey { get; set; } = string.Empty;

    /// <summary>The server to give <see cref="PasswordVaultStore"/> for this profile's password.</summary>
    [JsonIgnore]
    public string PasswordServer => IsRawConnectionString ? ConnectionStringOwner : Server;

    /// <summary>The login to give <see cref="PasswordVaultStore"/> for this profile's password.</summary>
    [JsonIgnore]
    public string PasswordLogin => IsRawConnectionString ? PasswordKey : UserId;

    public ConnectionProfile WithName(string name)
    {
        ConnectionProfile copy = Copy();
        copy.Name = name;
        return copy;
    }

    /// <summary>A copy with this connection string, which must have no password in it.</summary>
    public ConnectionProfile WithConnectionString(string withoutPassword, string passwordKey)
    {
        ConnectionProfile copy = Copy();
        copy.RawConnectionString = withoutPassword;
        copy.PasswordKey = passwordKey;
        copy.PasswordIsVaulted = passwordKey.Length > 0;
        return copy;
    }

    /// <summary>A copy marked as having a saved password.</summary>
    public ConnectionProfile WithSavedPassword()
    {
        ConnectionProfile copy = Copy();
        copy.PasswordIsVaulted = true;
        return copy;
    }

    /// <summary>
    /// True when both use one entry in Windows Credential Manager, which ignores case. A SQL login
    /// profile counts even when it isn't marked as having a password: the connect form fills in
    /// whatever is saved for its server and login.
    /// </summary>
    public bool HasSamePasswordAs(ConnectionProfile other) =>
        (IsRawConnectionString || Auth == AuthMode.SqlLogin)
        && !string.IsNullOrWhiteSpace(PasswordLogin)
        && string.Equals(PasswordServer?.Trim(), other.PasswordServer?.Trim(), StringComparison.OrdinalIgnoreCase)
        && string.Equals(PasswordLogin.Trim(), other.PasswordLogin?.Trim(), StringComparison.OrdinalIgnoreCase);

    private ConnectionProfile Copy() => (ConnectionProfile)MemberwiseClone();
}

/// <summary>
/// Named connection profiles — persistence separate from <see cref="RecentConnectionsStore"/>
/// (recent targets are an automatic MRU list; profiles are explicit, user-named, and hold the
/// full config). Plain JSON under the per-user local app-data folder, same rationale as the
/// recent-connections store: the app is <b>unpackaged</b> so <c>ApplicationData.Current</c>
/// throws — <see cref="Environment.SpecialFolder.LocalApplicationData"/> + an app subfolder is
/// used instead. Never stores a password (the vault does).
/// </summary>
public sealed class ConnectionProfileStore
{
    private readonly JsonListFile<ConnectionProfile> _file;

    public ConnectionProfileStore()
        : this(DefaultFilePath())
    {
    }

    /// <summary>Test/override seam — point the store at an explicit file.</summary>
    public ConnectionProfileStore(string filePath)
    {
        FilePath = filePath;
        _file = new JsonListFile<ConnectionProfile>(filePath);
    }

    public string FilePath { get; }

    public static string DefaultFilePath() => AppPaths.In("connection-profiles.json");

    /// <summary>All saved profiles, ordered by name (case-insensitive). Never throws.</summary>
    public IReadOnlyList<ConnectionProfile> Load() => Load(out _);

    /// <summary>
    /// All saved profiles, ordered by name (case-insensitive). Never throws: when the file can't
    /// be used the list is empty and <paramref name="problem"/> says why, in words for the user.
    /// </summary>
    public IReadOnlyList<ConnectionProfile> Load(out string? problem)
    {
        IReadOnlyList<ConnectionProfile> loaded = _file.Load(out JsonListState state, out string? error);
        problem = state switch
        {
            JsonListState.Unreadable => $"Could not read your saved profiles: {error}",
            JsonListState.Damaged => "Your saved profiles file is damaged, so it can't be read. If you save a profile, a copy of the damaged file is kept, without any passwords in it.",
            _ => null,
        };
        return loaded.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Adds <paramref name="profile"/>, replacing any existing profile of the same name
    /// (case-insensitive). No-ops on a blank name. Returns the path of the copy kept when the old
    /// file was damaged. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>, changing nothing, when it can't be saved.
    /// </summary>
    public string? Save(ConnectionProfile profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.Name))
        {
            return null;
        }

        return _file.Update(all => Ordered(all.Where(p => !SameName(p.Name, profile.Name)).Append(profile)));
    }

    /// <summary>
    /// Renames the profile <paramref name="oldName"/> to <paramref name="newName"/>, unless a
    /// different profile already has that name. Throws like <see cref="Save"/>.
    /// </summary>
    public ProfileRenameResult Rename(string oldName, string newName)
    {
        ProfileRenameResult result = ProfileRenameResult.NotFound;
        _file.Update(all =>
        {
            if (all.FirstOrDefault(p => SameName(p.Name, oldName)) is not { } source || string.IsNullOrWhiteSpace(newName))
            {
                return null;
            }

            if (all.Any(p => SameName(p.Name, newName) && !SameName(p.Name, oldName)))
            {
                result = ProfileRenameResult.NameInUse;
                return null;
            }

            result = ProfileRenameResult.Renamed;
            return Ordered(all.Where(p => !SameName(p.Name, oldName)).Append(source.WithName(newName)));
        });
        return result;
    }

    /// <summary>
    /// Deletes <paramref name="profile"/>. Safe when it isn't saved. A profile that shares its saved password is marked as
    /// having one, so the password goes when the last of them does. Throws like <see cref="Save"/>.
    /// </summary>
    public void Remove(ConnectionProfile profile) =>
        _file.Update(all => all.Any(p => SameName(p.Name, profile.Name))
            ? all.Where(p => !SameName(p.Name, profile.Name))
                .Select(p => profile.PasswordIsVaulted && p.HasSamePasswordAs(profile) ? p.WithSavedPassword() : p)
            : null);

    /// <summary>
    /// Replaces each old profile that is still in the file as it was with its new version, in one
    /// write, and adds the password keys of those to <paramref name="written"/>. Throws like
    /// <see cref="Save"/>.
    /// </summary>
    public void Replace(IReadOnlyList<(ConnectionProfile Old, ConnectionProfile New)> changes, ISet<string> written) =>
        _file.Update(all =>
        {
            List<ConnectionProfile> updated = [];
            foreach (ConnectionProfile current in all)
            {
                ConnectionProfile? replacement = changes
                    .Where(c => SameName(c.Old.Name, current.Name) && c.Old.RawConnectionString == current.RawConnectionString)
                    .Select(c => c.New)
                    .FirstOrDefault();
                updated.Add(replacement ?? current);
                if (replacement is not null)
                {
                    written.Add(replacement.PasswordKey);
                }
            }

            return written.Count > 0 ? updated : null;
        });

    private static IEnumerable<ConnectionProfile> Ordered(IEnumerable<ConnectionProfile> profiles) =>
        profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

    private static bool SameName(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What <see cref="ConnectionProfileStore.Rename"/> did.</summary>
public enum ProfileRenameResult
{
    Renamed,
    NameInUse,
    NotFound,
}
