namespace SqlPlanViz.Capture;

/// <summary>
/// The connect form's "Remember password": what it reads, saves and deletes for the server and
/// login in the form. A failure comes back as a message and never stops the connection, and a
/// password that couldn't be read is never deleted because of it.
/// </summary>
public sealed class RememberedPassword
{
    private readonly PasswordVaultStore _store;
    private (string Server, string UserId)? _unread;

    public RememberedPassword(PasswordVaultStore store) => _store = store;

    /// <summary>
    /// True when Windows holds a password for the server and login last passed to
    /// <see cref="Read"/>, <see cref="Apply"/> or <see cref="Forget"/>, or may hold one because it
    /// couldn't be read or deleted.
    /// </summary>
    public bool IsStored { get; private set; }

    /// <summary>The saved password, or null. <paramref name="problem"/> says why it couldn't be read.</summary>
    public string? Read(string server, string userId, out string? problem)
    {
        problem = null;
        _unread = null;
        try
        {
            string? password = _store.Retrieve(server, userId);
            IsStored = password is not null;
            return password;
        }
        catch (PasswordVaultException ex)
        {
            _unread = Key(server, userId);
            IsStored = true;
            problem = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Saves or deletes the password as the form asks, and returns what went wrong, or null.
    /// Ticked with no password typed keeps what is stored.
    /// </summary>
    public string? Apply(string server, string userId, string password, bool remember)
    {
        if (remember && string.IsNullOrEmpty(password))
        {
            _ = Read(server, userId, out string? unread);
            return unread;
        }

        if (!remember)
        {
            return _unread == Key(server, userId)
                ? "The saved password couldn't be read, so it was left in Windows Credential Manager."
                : Forget(server, userId);
        }

        try
        {
            _store.Save(server, userId, password);
            _unread = null;
            IsStored = true;
            return null;
        }
        catch (PasswordVaultException ex)
        {
            // An older password may still be there.
            _ = Read(server, userId, out _);
            return ex.Message;
        }
    }

    /// <summary>Deletes the saved password, and returns what went wrong, or null.</summary>
    public string? Forget(string server, string userId)
    {
        try
        {
            _store.Remove(server, userId);
            _unread = null;
            IsStored = false;
            return null;
        }
        catch (PasswordVaultException ex)
        {
            IsStored = true;
            return ex.Message;
        }
    }

    private static (string Server, string UserId) Key(string server, string userId) => (server.Trim(), userId.Trim());
}
