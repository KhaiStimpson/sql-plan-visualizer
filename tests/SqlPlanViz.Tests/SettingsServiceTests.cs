using System.Text.Json.Nodes;
using SqlPlanViz.Capture;
using SqlPlanViz.Common;
using SqlPlanViz.Themes;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>settings.json under %LOCALAPPDATA%\Sagaro\PlanLens (Sagaro app standard §6).</summary>
public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "planlens-settings-" + Guid.NewGuid().ToString("N"));

    private string NewFile => Path.Combine(_root, "Sagaro", "PlanLens", "settings.json");

    private string LegacyFile => Path.Combine(_root, "Old", "ui-settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void FreshInstallWritesDefaults()
    {
        var settings = new SettingsService(NewFile, LegacyFile);

        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal(ReducedMotionPreference.System, settings.ReducedMotion);
        Assert.Equal(360, settings.InspectorWidth);
        var json = JsonNode.Parse(File.ReadAllText(NewFile))!.AsObject();
        Assert.Equal("System", (string?)json["Theme"]);
        Assert.Equal("System", (string?)json["ReducedMotion"]);
        Assert.Equal(360, (double)json["InspectorWidth"]!);
    }

    [Fact]
    public void MigratesThemeFromOldFileAndLeavesItInPlace()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyFile)!);
        const string old = "{\"Theme\":\"Dark\"}";
        File.WriteAllText(LegacyFile, old);

        var settings = new SettingsService(NewFile, LegacyFile);

        Assert.Equal(ThemePreference.Dark, settings.Theme);
        Assert.True(File.Exists(NewFile));
        Assert.Equal(old, File.ReadAllText(LegacyFile));

        // Migration happens once: the new file wins from then on.
        settings.Theme = ThemePreference.Light;
        Assert.Equal(ThemePreference.Light, new SettingsService(NewFile, LegacyFile).Theme);
    }

    [Fact]
    public void CorruptFileFallsBackToDefaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        File.WriteAllText(NewFile, "{ not json");

        var settings = new SettingsService(NewFile, LegacyFile);

        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal(360, settings.InspectorWidth);
    }

    [Fact]
    public void KeepsUnknownKeysAndRoundTripsValues()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        File.WriteAllText(NewFile, "{\"Theme\":\"Light\",\"Future\":{\"A\":1}}");

        _ = new SettingsService(NewFile, LegacyFile)
        {
            ReducedMotion = ReducedMotionPreference.On,
            InspectorWidth = 412.4,
        };

        var reread = new SettingsService(NewFile, LegacyFile);
        Assert.Equal(ThemePreference.Light, reread.Theme);
        Assert.Equal(ReducedMotionPreference.On, reread.ReducedMotion);
        Assert.Equal(412, reread.InspectorWidth);
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(NewFile))!["Future"]!["A"]!);
    }

    [Fact]
    public void AppDataLivesUnderSagaroPlanLensAndStartsFresh()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sagaro", "PlanLens");
        Assert.Equal(expected, AppPaths.DataFolder);
        Assert.Equal(Path.Combine(expected, "connection-profiles.json"), ConnectionProfileStore.DefaultFilePath());
        Assert.Equal(Path.Combine(expected, "recent-connections.json"), RecentConnectionsStore.DefaultFilePath());
    }

    [Fact]
    public void OldConnectionProfilesAreNotCarriedOver()
    {
        // An old profiles file beside the new store's folder is never read.
        var oldProfiles = Path.Combine(_root, "Old", "connection-profiles.json");
        Directory.CreateDirectory(Path.GetDirectoryName(oldProfiles)!);
        const string old = "[{\"Name\":\"prod\",\"Server\":\"sql01\"}]";
        File.WriteAllText(oldProfiles, old);

        var store = new ConnectionProfileStore(Path.Combine(_root, "Sagaro", "PlanLens", "connection-profiles.json"));

        Assert.Empty(store.Load());
        Assert.Equal(old, File.ReadAllText(oldProfiles));
    }
}
