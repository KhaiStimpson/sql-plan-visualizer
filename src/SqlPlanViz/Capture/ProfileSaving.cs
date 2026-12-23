namespace SqlPlanViz.Capture;

/// <summary>What <see cref="ProfileSaving.Save"/> did, in words for the user.</summary>
public sealed record ProfileSaveResult(string Message, bool Failed);

/// <summary>
/// Saves a profile from the connect form. A password in a connection string never reaches the
/// file: it goes to Windows Credential Manager when the user asked for that, or is left out.
/// </summary>
public static class ProfileSaving
{
    /// <param name="password">The password typed beside a connection string that doesn't have one.</param>
    /// <param name="remember">Whether the user asked to keep a connection string's password.</param>
    public static ProfileSaveResult Save(
        ConnectionProfile profile,
        string password,
        bool remember,
        ConnectionProfileStore profiles,
        PasswordVaultStore passwords)
    {
        string name = profile.Name;
        ConnectionProfile? replaced = profiles.Load().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        string? secret = null;
        string newKey = string.Empty;

        if (profile.IsRawConnectionString)
        {
            if (!ConnectionStringPassword.TrySplit(profile.RawConnectionString, out string text, out secret))
            {
                return new($"Could not save “{name}”: PlanLens can't read that connection string, so it can't tell whether there is a password in it. Correct it, then save again.", Failed: true);
            }

            secret ??= string.IsNullOrEmpty(password) ? null : password;
            string key = string.Empty;
            if (remember && secret is not null)
            {
                try
                {
                    key = newKey = passwords.SaveForConnectionString(secret);
                }
                catch (PasswordVaultException ex)
                {
                    return new($"{ex.Message} “{name}” was not saved. To save it without the password, untick Remember password with the profile.", Failed: true);
                }
            }
            else if (remember && replaced is { IsRawConnectionString: true } && ConnectionStringPassword.IsSameLogin(replaced.RawConnectionString, text))
            {
                // Nothing typed, for example because the saved password couldn't be read: it stays.
                key = replaced.PasswordKey;
            }

            profile = profile.WithConnectionString(text, key);
        }
        else if (ConnectionStringPassword.MayBeIn(profile.Server)
            || ConnectionStringPassword.MayBeIn(profile.Database)
            || ConnectionStringPassword.MayBeIn(profile.UserId))
        {
            return new($"Could not save “{name}”: the server, database or login has a password in it. Use Paste connection string for a connection string.", Failed: true);
        }

        string? damagedCopy;
        try
        {
            damagedCopy = profiles.Save(profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string problem = $"Could not save “{name}”: {ex.Message}";
            return new(Forget(newKey, passwords) is { } left ? $"{problem} {left}" : problem, Failed: true);
        }

        string message = secret is null ? $"Saved “{name}”."
            : remember ? $"Saved “{name}”. Its password is kept in Windows Credential Manager."
            : $"Saved “{name}” without its password, so you type it when you load the profile. To keep the password, tick Remember password with the profile and save again.";
        if (damagedCopy is not null)
        {
            message += $" The old profiles file was damaged, so a copy was kept, without any passwords, as {Path.GetFileName(damagedCopy)}.";
        }

        // The password of the connection string this one replaced belongs to nothing now.
        if (replaced is not null
            && replaced.PasswordKey != profile.PasswordKey
            && !ProfileRemoval.IsPasswordShared(replaced, profiles.Load())
            && Forget(replaced.PasswordKey, passwords) is { } kept)
        {
            return new($"{message} {kept}", Failed: true);
        }

        return new(message, Failed: false);
    }

    /// <summary>Deletes a connection string's password. Returns what to tell the user when that fails, or null.</summary>
    internal static string? Forget(string passwordKey, PasswordVaultStore passwords)
    {
        try
        {
            passwords.Remove(ConnectionProfile.ConnectionStringOwner, passwordKey);
            return null;
        }
        catch (PasswordVaultException ex)
        {
            return $"{ex.Message} You can delete it yourself in Windows Credential Manager, under Web Credentials.";
        }
    }
}
