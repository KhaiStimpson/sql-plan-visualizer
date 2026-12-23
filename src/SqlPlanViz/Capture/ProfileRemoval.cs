namespace SqlPlanViz.Capture;

/// <summary>Removes a saved profile together with the password saved with it.</summary>
public static class ProfileRemoval
{
    /// <summary>
    /// Returns what went wrong, or null. The password goes first, and the profile stays when that
    /// fails, so the user can try again instead of leaving a password in Windows unseen.
    /// </summary>
    public static string? Remove(ConnectionProfile profile, ConnectionProfileStore profiles, PasswordVaultStore passwords)
    {
        if (profile.PasswordIsVaulted)
        {
            try
            {
                passwords.Remove(profile.Server, profile.UserId);
            }
            catch (PasswordVaultException ex)
            {
                return $"{ex.Message} “{profile.Name}” was kept, so you can try again.";
            }
        }

        try
        {
            profiles.Delete(profile.Name);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string problem = $"Could not remove “{profile.Name}”: {ex.Message}";
            return profile.PasswordIsVaulted ? $"{problem} Its saved password was deleted." : problem;
        }
    }
}
