namespace SqlPlanViz.Capture;

/// <summary>
/// Earlier versions saved a pasted connection string whole, password included. This moves those
/// passwords from the profiles file to Windows Credential Manager. A password leaves the file only
/// after Windows has given it back, so a failure at any point leaves it where it was.
/// </summary>
public static class ProfilePasswordMove
{
    /// <summary>
    /// Moves what it can and returns what to tell the user, or null when there was nothing to
    /// move. Safe to run at every start: a moved password isn't found again.
    /// </summary>
    public static string? Run(ConnectionProfileStore profiles, PasswordVaultStore passwords)
    {
        string fileName = Path.GetFileName(profiles.FilePath);
        List<(ConnectionProfile Old, ConnectionProfile New)> moves = [];
        List<string> unreadable = [];
        List<string> failed = [];
        string? failure = null;

        foreach (ConnectionProfile profile in profiles.Load().Where(p => p.IsRawConnectionString))
        {
            if (!ConnectionStringPassword.TrySplit(profile.RawConnectionString, out string text, out string? password))
            {
                unreadable.Add(profile.Name);
            }
            else if (password is not null)
            {
                try
                {
                    moves.Add((profile, profile.WithConnectionString(text, passwords.SaveForConnectionString(password))));
                }
                catch (PasswordVaultException ex)
                {
                    failure = ex.Message;
                    failed.Add(profile.Name);
                }
            }
        }

        List<string> messages = [];
        if (moves.Count > 0)
        {
            List<string> names = moves.Select(m => m.Old.Name).ToList();
            HashSet<string> written = [];
            try
            {
                profiles.Replace(moves, written);
                messages.Add($"{ThePasswordIn(names, "was", "were")} moved out of {fileName} into Windows Credential Manager. A backup of the old file may still have {(names.Count == 1 ? "it" : "them")}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                written.Clear();
                messages.Add($"Could not update {fileName}: {ex.Message} {StillInFile(names, fileName)}");
            }

            // Nothing in the file points at these: the write failed, or another PlanLens window got there first.
            messages.AddRange(moves
                .Where(m => !written.Contains(m.New.PasswordKey))
                .Select(m => ProfileSaving.Forget(m.New.PasswordKey, passwords))
                .OfType<string>()
                .Distinct());
        }

        if (failure is not null)
        {
            messages.Add($"{failure} {StillInFile(failed, fileName)}");
        }

        if (unreadable.Count > 0)
        {
            messages.Add($"PlanLens can't read the connection string in {Quoted(unreadable)}, so any password in it is still in {fileName}. Correct it and save the profile again, or delete the profile.");
        }

        return messages.Count == 0 ? null : string.Join(" ", messages);
    }

    private static string StillInFile(List<string> names, string fileName) =>
        $"{ThePasswordIn(names, "is", "are")} still in {fileName}. PlanLens tries again the next time it starts.";

    private static string ThePasswordIn(List<string> names, string one, string many) =>
        names.Count == 1 ? $"The password in {Quoted(names)} {one}" : $"The passwords in {Quoted(names)} {many}";

    private static string Quoted(List<string> names) => string.Join(", ", names.Select(n => $"“{n}”"));
}
