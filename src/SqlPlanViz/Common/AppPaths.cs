namespace SqlPlanViz;

/// <summary>
/// Where PlanLens keeps its data: %LOCALAPPDATA%\Sagaro\PlanLens (Sagaro app standard §6).
/// The app is unpackaged, so ApplicationData.Current is not available.
/// </summary>
public static class AppPaths
{
    public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>%LOCALAPPDATA%\Sagaro\PlanLens.</summary>
    public static string DataFolder => Path.Combine(LocalAppData, "Sagaro", "PlanLens");

    /// <summary>
    /// The folder the app used before it was renamed. Only settings.json migrates its theme from
    /// here; nothing else is read, moved or deleted.
    /// </summary>
    public static string LegacyDataFolder => Path.Combine(LocalAppData, "SqlPlanViz"); // gauge-check: allow-old-name

    public static string In(string fileName) => Path.Combine(DataFolder, fileName);
}
