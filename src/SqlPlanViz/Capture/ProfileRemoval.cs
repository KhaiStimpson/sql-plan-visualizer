namespace SqlPlanViz.Capture;

/// <summary>Removes a saved profile together with the password saved with it.</summary>
public static class ProfileRemoval
{
    /// <summary>
    /// True when another saved profile uses the same saved password, so removing
    /// <paramref name="profile"/> must leave it.
    /// </summary>
    public static bool IsPasswordShared(ConnectionProfile profile, IEnumerable<ConnectionProfile> profiles) =>
        profiles.Any(other => !string.Equals(other.Name, profile.Name, StringComparison.OrdinalIgnoreCase) && other.HasSamePasswordAs(profile));

    /// <summary>
    /// Returns what went wrong, or null. The password goes first, and the profile stays when that
    /// fails, so the user can try again instead of leaving a password in Windows unseen. A
    /// password another profile uses is left for it.
    /// </summary>
    public static string? Remove(ConnectionProfile profile, ConnectionProfileStore profiles, PasswordVaultStore passwords)
    {
        IReadOnlyList<ConnectionProfile> saved = profiles.Load(out string? unread);
        if (unread is not null)
        {
            // Without the other profiles, nobody can say whether they need the password.
            return unread;
        }

        // The caller's copy can be older than the file, with another password key in it.
        profile = saved.FirstOrDefault(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)) ?? profile;
        bool deletePassword = profile.PasswordIsVaulted && !IsPasswordShared(profile, saved);
        if (deletePassword)
        {
            try
            {
                passwords.Remove(profile.PasswordServer, profile.PasswordLogin);
            }
            catch (PasswordVaultException ex)
            {
                return $"{ex.Message} “{profile.Name}” was kept, so you can try again.";
            }
        }

        try
        {
            profiles.Remove(profile);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string problem = $"Could not remove “{profile.Name}”: {ex.Message}";
            return deletePassword ? $"{problem} Its saved password was deleted." : problem;
        }
    }
}
