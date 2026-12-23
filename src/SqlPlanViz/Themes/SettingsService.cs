using System.Text.Json;
using System.Text.Json.Nodes;
using SqlPlanViz.Common;

namespace SqlPlanViz.Themes;

/// <summary>
/// The app's one settings file, %LOCALAPPDATA%\Sagaro\PlanLens\settings.json (Sagaro app
/// standard §6). Common keys are PascalCase — Theme, ReducedMotion, InspectorWidth — and keys
/// this version doesn't know are kept when the file is written.
/// </summary>
/// <remarks>
/// On first run, when settings.json is missing, Theme is read once from the old
/// %LOCALAPPDATA%\SqlPlanViz\ui-settings.json, which is left in place. A corrupt file falls
/// back to the defaults. Nothing here throws: not being able to remember a setting is not
/// worth interrupting the user for.
/// </remarks>
public sealed class SettingsService
{
    public const double DefaultInspectorWidth = 360;

    private static SettingsService? _current;

    private readonly string _filePath;
    private readonly string? _legacyFilePath;
    private JsonObject _root = [];

    public SettingsService(string filePath, string? legacyFilePath)
    {
        _filePath = filePath;
        _legacyFilePath = legacyFilePath;
        Load();
    }

    /// <summary>The settings for this run of the app, loaded on first use.</summary>
    public static SettingsService Current => _current ??= new SettingsService(
        AppPaths.In("settings.json"),
        Path.Combine(AppPaths.LegacyDataFolder, "ui-settings.json"));

    public string FilePath => _filePath;

    /// <summary>Raised after a setting is changed through this service.</summary>
    public event EventHandler<string>? Changed;

    public ThemePreference Theme
    {
        get => ReadEnum("Theme", ThemePreference.System);
        set => Write("Theme", value.ToString());
    }

    public ReducedMotionPreference ReducedMotion
    {
        get => ReadEnum("ReducedMotion", ReducedMotionPreference.System);
        set => Write("ReducedMotion", value.ToString());
    }

    public double InspectorWidth
    {
        get
        {
            try
            {
                double value = _root["InspectorWidth"]?.GetValue<double>() ?? DefaultInspectorWidth;
                return double.IsFinite(value) && value > 0 ? value : DefaultInspectorWidth;
            }
            catch (Exception)
            {
                return DefaultInspectorWidth;
            }
        }
        set => Write("InspectorWidth", Math.Round(value));
    }

    private T ReadEnum<T>(string key, T fallback)
        where T : struct, Enum
    {
        try
        {
            return _root[key]?.GetValue<string>() is { } text && Enum.TryParse<T>(text, ignoreCase: true, out T parsed)
                ? parsed
                : fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private void Write(string key, JsonNode? value)
    {
        if (JsonNode.DeepEquals(_root[key], value))
        {
            return;
        }

        _root[key] = value;
        Save();
        Changed?.Invoke(this, key);
    }

    private void Load()
    {
        if (File.Exists(_filePath))
        {
            try
            {
                _root = JsonNode.Parse(File.ReadAllText(_filePath)) as JsonObject ?? Defaults();
            }
            catch (Exception)
            {
                // A corrupt file falls back to the defaults; the next change rewrites it.
                _root = Defaults();
            }

            return;
        }

        _root = Defaults();
        if (_legacyFilePath is not null && File.Exists(_legacyFilePath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(_legacyFilePath)) is JsonObject legacy
                    && legacy["Theme"]?.GetValue<string>() is { } theme
                    && Enum.TryParse<ThemePreference>(theme, ignoreCase: true, out ThemePreference parsed))
                {
                    _root["Theme"] = parsed.ToString();
                }
            }
            catch (Exception)
            {
                // An unreadable old file just means the defaults.
            }
        }

        Save();
    }

    private static JsonObject Defaults() => new()
    {
        ["Theme"] = nameof(ThemePreference.System),
        ["ReducedMotion"] = nameof(ReducedMotionPreference.System),
        ["InspectorWidth"] = DefaultInspectorWidth,
    };

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.WriteAllText(_filePath, _root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // Not being able to remember a setting is not worth interrupting the user for.
        }
    }
}
