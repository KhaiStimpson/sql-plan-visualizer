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
/// back to the defaults. Nothing here throws. A setting changes only once it is saved, so a
/// failed save leaves the previous one in use and says why.
/// </remarks>
public sealed class SettingsService
{
    public const double DefaultInspectorWidth = 360;

    private static SettingsService? _current;

    private readonly string _filePath;
    private readonly string? _legacyFilePath;
    private JsonObject _root = [];

    /// <summary>The file exists but couldn't be read, so it must be read before it is written.</summary>
    private bool _unread;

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

    public ThemePreference Theme => ReadEnum("Theme", ThemePreference.System);

    public ReducedMotionPreference ReducedMotion => ReadEnum("ReducedMotion", ReducedMotionPreference.System);

    public double InspectorWidth
    {
        get
        {
            try
            {
                double value = _root["InspectorWidth"]?.GetValue<double>() ?? DefaultInspectorWidth;
                return double.IsFinite(value) && value > 0 ? value : DefaultInspectorWidth;
            }
            catch (Exception ex) when (IsWrongValue(ex))
            {
                return DefaultInspectorWidth;
            }
        }
    }

    /// <summary>Saves the theme. Returns why it couldn't be saved, or null.</summary>
    public string? SetTheme(ThemePreference value) => Write("Theme", value.ToString());

    /// <summary>Saves the reduced motion choice. Returns why it couldn't be saved, or null.</summary>
    public string? SetReducedMotion(ReducedMotionPreference value) => Write("ReducedMotion", value.ToString());

    /// <summary>Saves the inspector's width. Returns why it couldn't be saved, or null.</summary>
    public string? SetInspectorWidth(double value) => Write("InspectorWidth", Math.Round(value));

    private T ReadEnum<T>(string key, T fallback)
        where T : struct, Enum
    {
        try
        {
            return _root[key]?.GetValue<string>() is { } text && Enum.TryParse<T>(text, ignoreCase: true, out T parsed)
                ? parsed
                : fallback;
        }
        catch (Exception ex) when (IsWrongValue(ex))
        {
            return fallback;
        }
    }

    /// <summary>
    /// What reading a value throws when a hand-edited file has the wrong kind of value. The parser
    /// lets it through, and it fails on first use.
    /// </summary>
    private static bool IsWrongValue(Exception ex) => ex is InvalidOperationException or FormatException;

    private string? Write(string key, JsonNode? value)
    {
        if (_unread)
        {
            // Writing now would replace settings this run has never seen.
            Load();
        }

        if (!_unread && JsonNode.DeepEquals(_root[key], value))
        {
            return null;
        }

        JsonObject updated = _root.DeepClone().AsObject();
        updated[key] = value;
        if ((_unread ? "The settings file can't be read." : Save(updated)) is { } reason)
        {
            return $"Could not save the change, so the previous setting is still in use. {reason}";
        }

        _root = updated;
        Changed?.Invoke(this, key);
        return null;
    }

    private void Load()
    {
        _unread = false;
        if (File.Exists(_filePath))
        {
            try
            {
                _root = Parse(File.ReadAllText(_filePath)) ?? Defaults();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _unread = true;
                _root = Defaults();
            }
            catch (JsonException)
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
                if (Parse(File.ReadAllText(_legacyFilePath)) is { } legacy
                    && legacy["Theme"]?.GetValue<string>() is { } theme
                    && Enum.TryParse<ThemePreference>(theme, ignoreCase: true, out ThemePreference parsed))
                {
                    _root["Theme"] = parsed.ToString();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException || IsWrongValue(ex))
            {
                // An unreadable old file just means the defaults.
            }
        }

        // Nothing was chosen yet, so nothing is lost when this fails: the next run starts the same way.
        _ = Save(_root);
    }

    /// <summary>
    /// The settings in <paramref name="text"/>, or null when it isn't a list of settings. The last of
    /// a repeated key wins, as in the profile files. A setting with half of a surrogate pair in it is
    /// left out: such text can't be read or written back, and the others would fail with it.
    /// </summary>
    private static JsonObject? Parse(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonObject settings = [];
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            try
            {
                JsonNode? value = property.Value.Deserialize<JsonNode>();
                _ = value?.ToJsonString(); // Fails now instead of at the next save.
                settings[property.Name] = value;
            }
            catch (InvalidOperationException)
            {
                // Broken text in the name or the value.
            }
        }

        return settings;
    }

    private static JsonObject Defaults() => new()
    {
        ["Theme"] = nameof(ThemePreference.System),
        ["ReducedMotion"] = nameof(ReducedMotionPreference.System),
        ["InspectorWidth"] = DefaultInspectorWidth,
    };

    /// <summary>Returns why the settings couldn't be written, or null.</summary>
    private string? Save(JsonObject settings)
    {
        try
        {
            AtomicFile.WriteAllText(_filePath, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }
}
