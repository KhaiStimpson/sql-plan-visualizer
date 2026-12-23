using Windows.Security.Credentials;

namespace SqlPlanViz.Capture;

/// <summary>
/// The operations PlanLens needs from Windows Credential Manager, so tests can stand in for it.
/// Every one of them can fail; an entry that isn't there fails with HRESULT 0x80070490.
/// </summary>
public interface IPasswordVault
{
    string Retrieve(string resource, string account);

    /// <summary>Adds the entry, or replaces the password of the one already there.</summary>
    void Add(string resource, string account, string password);

    void Remove(string resource, string account);
}

/// <summary>
/// Windows Credential Manager through <see cref="PasswordVault"/>, which works for this
/// UNPACKAGED app (<c>WindowsPackageType=None</c>), so the DPAPI (<c>ProtectedData</c>)
/// fallback was not needed.
/// </summary>
public sealed class WindowsPasswordVault : IPasswordVault
{
    public string Retrieve(string resource, string account)
    {
        PasswordCredential credential = new PasswordVault().Retrieve(resource, account);
        credential.RetrievePassword();
        return credential.Password;
    }

    public void Add(string resource, string account, string password) =>
        new PasswordVault().Add(new PasswordCredential(resource, account, password));

    public void Remove(string resource, string account)
    {
        PasswordVault vault = new();
        vault.Remove(vault.Retrieve(resource, account));
    }
}

/// <summary>Windows Credential Manager failed. The message is written for the user.</summary>
public sealed class PasswordVaultException : Exception
{
    public PasswordVaultException(string problem, Exception inner)
        : base($"{problem}: {Reason(inner)}", inner)
    {
    }

    /// <summary>The first line of a Windows error, which can repeat itself over several, as a sentence.</summary>
    private static string Reason(Exception inner)
    {
        string line = inner.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
            ?? $"Windows error 0x{inner.HResult:X8}";
        return line.EndsWith('.') ? line : line + ".";
    }
}

/// <summary>
/// Optional, opt-in storage for a SQL-auth password, backed by Windows Credential Manager.
/// Never plaintext to disk. "Not saved" is a normal answer; any other failure is a
/// <see cref="PasswordVaultException"/>.
/// </summary>
public sealed class PasswordVaultStore
{
    // All credentials this app stores share one resource; the account is Server + UserId.
    // Entries under the old resource name are neither read nor deleted (Sagaro app standard §6).
    private const string Resource = "Sagaro PlanLens";

    /// <summary>HRESULT_FROM_WIN32(ERROR_NOT_FOUND): no entry for this server + login.</summary>
    private const int NotFound = unchecked((int)0x80070490);

    private readonly IPasswordVault _vault;

    public PasswordVaultStore()
        : this(new WindowsPasswordVault())
    {
    }

    /// <summary>Test/override seam.</summary>
    public PasswordVaultStore(IPasswordVault vault) => _vault = vault;

    private static string AccountFor(string server, string userId) =>
        $"{server?.Trim() ?? string.Empty}|{userId?.Trim() ?? string.Empty}";

    /// <summary>The stored password for this server + login, or null when none is saved.</summary>
    public string? Retrieve(string server, string userId)
    {
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        try
        {
            return _vault.Retrieve(Resource, AccountFor(server, userId));
        }
        catch (Exception ex) when (ex.HResult == NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            throw new PasswordVaultException("Could not read the saved password", ex);
        }
    }

    /// <summary>
    /// Stores (or overwrites) the password for this server + login. No-ops on blanks. A failure
    /// leaves the password that was there before.
    /// </summary>
    public void Save(string server, string userId, string password)
    {
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(userId)
            || string.IsNullOrEmpty(password))
        {
            return;
        }

        try
        {
            _vault.Add(Resource, AccountFor(server, userId), password);
        }
        catch (Exception ex)
        {
            throw new PasswordVaultException("Could not save the password", ex);
        }
    }

    /// <summary>
    /// Stores a connection string's password and returns the new
    /// <see cref="ConnectionProfile.PasswordKey"/> for it. Windows has given the password back by
    /// then, so the caller can drop its own copy. A failure leaves nothing behind.
    /// </summary>
    public string SaveForConnectionString(string password)
    {
        string key = Guid.NewGuid().ToString("N");
        Save(ConnectionProfile.ConnectionStringOwner, key, password);
        try
        {
            if (Retrieve(ConnectionProfile.ConnectionStringOwner, key) == password)
            {
                return key;
            }

            throw new PasswordVaultException("Could not save the password", new InvalidOperationException("Windows did not give the same password back."));
        }
        catch (PasswordVaultException)
        {
            try
            {
                Remove(ConnectionProfile.ConnectionStringOwner, key);
            }
            catch (PasswordVaultException)
            {
                // The first failure is the one to report; this entry has no profile pointing at it.
            }

            throw;
        }
    }

    /// <summary>Removes any stored password for this server + login. Safe when none exists.</summary>
    public void Remove(string server, string userId)
    {
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(userId))
        {
            return;
        }

        try
        {
            _vault.Remove(Resource, AccountFor(server, userId));
        }
        catch (Exception ex) when (ex.HResult == NotFound)
        {
            // Nothing stored for this key — fine.
        }
        catch (Exception ex)
        {
            throw new PasswordVaultException("Could not delete the saved password", ex);
        }
    }
}
