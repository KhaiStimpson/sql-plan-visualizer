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
        SettingsService settings = new(NewFile, LegacyFile);

        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal(ReducedMotionPreference.System, settings.ReducedMotion);
        Assert.Equal(360, settings.InspectorWidth);
        JsonObject json = JsonNode.Parse(File.ReadAllText(NewFile))!.AsObject();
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

        SettingsService settings = new(NewFile, LegacyFile);

        Assert.Equal(ThemePreference.Dark, settings.Theme);
        Assert.True(File.Exists(NewFile));
        Assert.Equal(old, File.ReadAllText(LegacyFile));

        // Migration happens once: the new file wins from then on.
        Assert.Null(settings.SetTheme(ThemePreference.Light));
        Assert.Equal(ThemePreference.Light, new SettingsService(NewFile, LegacyFile).Theme);
    }

    [Fact]
    public void CorruptFileFallsBackToDefaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        File.WriteAllText(NewFile, "{ not json");

        SettingsService settings = new(NewFile, LegacyFile);

        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal(360, settings.InspectorWidth);
    }

    // The first four parse, and fail only when a value is read.
    [Theory]
    [InlineData("{\"Theme\":5,\"ReducedMotion\":{},\"InspectorWidth\":\"wide\"}")]
    [InlineData("{\"Theme\":[\"Dark\"],\"ReducedMotion\":true,\"InspectorWidth\":{}}")]
    [InlineData("{\"Theme\":null,\"ReducedMotion\":null,\"InspectorWidth\":1e999}")]
    [InlineData("{\"Theme\":\"\\ud800\",\"ReducedMotion\":\"\\ud800\",\"InspectorWidth\":\"\\ud800\"}")]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{\"Theme\":\"Dark\"")]
    [InlineData("\0\0\0\0")]
    public void AFileWithUnusableValuesFallsBackToDefaults(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyFile)!);
        File.WriteAllText(NewFile, json);
        File.WriteAllText(LegacyFile, json);

        AssertDefaults(new SettingsService(NewFile, LegacyFile));

        // The same content in the old file, which is only read when there is no new one.
        File.Delete(NewFile);
        AssertDefaults(new SettingsService(NewFile, LegacyFile));

        static void AssertDefaults(SettingsService settings)
        {
            Assert.Equal(ThemePreference.System, settings.Theme);
            Assert.Equal(ReducedMotionPreference.System, settings.ReducedMotion);
            Assert.Equal(SettingsService.DefaultInspectorWidth, settings.InspectorWidth);
        }
    }

    [Fact]
    public void TheLastOfARepeatedKeyWinsAndTheOtherSettingsAreKept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        File.WriteAllText(NewFile, "{\"Theme\":\"Dark\",\"InspectorWidth\":412,\"Theme\":\"Light\",\"Future\":{\"A\":1,\"A\":2}}");

        SettingsService settings = new(NewFile, LegacyFile);
        Assert.Equal(ThemePreference.Light, settings.Theme);
        Assert.Equal(412, settings.InspectorWidth);

        Assert.Null(settings.SetTheme(ThemePreference.Dark));
        Assert.Null(settings.SetReducedMotion(ReducedMotionPreference.On));

        SettingsService reread = new(NewFile, LegacyFile);
        Assert.Equal(ThemePreference.Dark, reread.Theme);
        Assert.Equal(ReducedMotionPreference.On, reread.ReducedMotion);
        Assert.Equal(412, reread.InspectorWidth);
        Assert.Contains("\"Future\"", File.ReadAllText(NewFile), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"Theme\":\"\\ud800\"")]
    [InlineData("\"Future\":\"\\udc00x\"")]
    [InlineData("\"Future\":{\"A\":[\"\\ud800\"]}")]
    [InlineData("\"Future\":{\"\\ud800\":1}")]
    [InlineData("\"\\ud800\":1")]
    public void ASettingWithHalfASurrogatePairCostsOnlyItself(string broken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        File.WriteAllText(NewFile, "{\"InspectorWidth\":412," + broken + ",\"Kept\":\"\\ud83d\\ude00\"}");

        SettingsService settings = new(NewFile, LegacyFile);
        Assert.Equal(412, settings.InspectorWidth);
        Assert.Null(settings.SetTheme(ThemePreference.Dark));

        SettingsService reread = new(NewFile, LegacyFile);
        Assert.Equal(ThemePreference.Dark, reread.Theme);
        Assert.Equal(412, reread.InspectorWidth);
        Assert.Equal("\U0001F600", (string?)JsonNode.Parse(File.ReadAllText(NewFile))!["Kept"]);
    }

    [Fact]
    public void AnOldFileThatCannotBeReadFallsBackToDefaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyFile)!);
        File.WriteAllText(LegacyFile, "{\"Theme\":\"Dark\"}");

        using (StorageTestFolder.DenyReading(LegacyFile))
        {
            Assert.Equal(ThemePreference.System, new SettingsService(NewFile, LegacyFile).Theme);
        }
    }

    [Fact]
    public void KeepsUnknownKeysAndRoundTripsValues()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NewFile)!);
        File.WriteAllText(NewFile, "{\"Theme\":\"Light\",\"Future\":{\"A\":1}}");

        SettingsService settings = new(NewFile, LegacyFile);
        Assert.Null(settings.SetReducedMotion(ReducedMotionPreference.On));
        Assert.Null(settings.SetInspectorWidth(412.4));

        SettingsService reread = new(NewFile, LegacyFile);
        Assert.Equal(ThemePreference.Light, reread.Theme);
        Assert.Equal(ReducedMotionPreference.On, reread.ReducedMotion);
        Assert.Equal(412, reread.InspectorWidth);
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(NewFile))!["Future"]!["A"]!);
    }

    [Fact]
    public void AFailedSaveKeepsThePreviousSettingAndSaysWhy()
    {
        SettingsService settings = new(NewFile, LegacyFile);
        Assert.Null(settings.SetTheme(ThemePreference.Light));
        StorageTestFolder.MakeReadOnly(NewFile);
        List<string> changed = [];
        settings.Changed += (_, key) => changed.Add(key);

        string? problem = settings.SetTheme(ThemePreference.Dark);
        File.SetAttributes(NewFile, FileAttributes.Normal);

        Assert.StartsWith("Could not save the change, so the previous setting is still in use. ", problem, StringComparison.Ordinal);
        Assert.Equal(ThemePreference.Light, settings.Theme);
        Assert.Equal(ThemePreference.Light, new SettingsService(NewFile, LegacyFile).Theme);
        Assert.Empty(changed);

        // The same choice works once the file can be written.
        Assert.Null(settings.SetTheme(ThemePreference.Dark));
        Assert.Equal(ThemePreference.Dark, new SettingsService(NewFile, LegacyFile).Theme);
    }

    [Fact]
    public void AFileThatCouldNotBeReadIsNotReplacedWithDefaults()
    {
        Assert.Null(new SettingsService(NewFile, LegacyFile).SetInspectorWidth(500));

        SettingsService settings;
        using (StorageTestFolder.DenyReading(NewFile))
        {
            settings = new SettingsService(NewFile, LegacyFile);
            Assert.NotNull(settings.SetTheme(ThemePreference.Dark));
        }

        Assert.Null(settings.SetTheme(ThemePreference.Dark));
        SettingsService reread = new(NewFile, LegacyFile);
        Assert.Equal(ThemePreference.Dark, reread.Theme);
        Assert.Equal(500, reread.InspectorWidth);
    }

    [Fact]
    public void AppDataLivesUnderSagaroPlanLensAndStartsFresh()
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sagaro", "PlanLens");
        Assert.Equal(expected, AppPaths.DataFolder);
        Assert.Equal(Path.Combine(expected, "connection-profiles.json"), ConnectionProfileStore.DefaultFilePath());
        Assert.Equal(Path.Combine(expected, "recent-connections.json"), RecentConnectionsStore.DefaultFilePath());
    }

    [Fact]
    public void OldConnectionProfilesAreNotCarriedOver()
    {
        // An old profiles file beside the new store's folder is never read.
        string oldProfiles = Path.Combine(_root, "Old", "connection-profiles.json");
        Directory.CreateDirectory(Path.GetDirectoryName(oldProfiles)!);
        const string old = "[{\"Name\":\"prod\",\"Server\":\"sql01\"}]";
        File.WriteAllText(oldProfiles, old);

        ConnectionProfileStore store = new(Path.Combine(_root, "Sagaro", "PlanLens", "connection-profiles.json"));

        Assert.Empty(store.Load());
        Assert.Equal(old, File.ReadAllText(oldProfiles));
    }
}
