using System.Text.Json;
using System.Text.Json.Serialization;
using SqlPlanViz.Capture;

namespace SqlPlanViz.Common;

/// <summary>What <see cref="JsonListFile{T}.Load"/> found.</summary>
public enum JsonListState
{
    /// <summary>The list was read, or there is no file yet.</summary>
    Ready,

    /// <summary>The file was read, but its content isn't a valid list.</summary>
    Damaged,

    /// <summary>The file exists but couldn't be read. Its content may be fine.</summary>
    Unreadable,
}

/// <summary>
/// A list kept in one JSON file. Failures to read or write reach the caller, and what is already
/// in the file is never lost: an unreadable file is left alone, and a damaged one is copied
/// before it is replaced, without any passwords in it.
/// </summary>
public sealed class JsonListFile<T>
    where T : class
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath;

    public JsonListFile(string filePath) => _filePath = filePath;

    /// <summary>
    /// The list, empty unless <paramref name="state"/> is <see cref="JsonListState.Ready"/>.
    /// Never throws; <paramref name="error"/> says why an unreadable file couldn't be read.
    /// </summary>
    public IReadOnlyList<T> Load(out JsonListState state, out string? error)
    {
        try
        {
            error = null;
            return Read(out state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state = JsonListState.Unreadable;
            error = ex.Message;
            return [];
        }
    }

    /// <summary>
    /// Reads the list, passes it to <paramref name="change"/> and writes what that returns, or
    /// nothing when it returns null. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>, leaving the file as it was, when it can't be
    /// read or written. Returns the path of the copy kept when the old file was damaged.
    /// </summary>
    public string? Update(Func<IReadOnlyList<T>, IEnumerable<T>?> change)
    {
        IReadOnlyList<T> current = Read(out JsonListState state);
        if (change(current) is not { } updated)
        {
            return null;
        }

        string json = JsonSerializer.Serialize(updated.ToList(), Options);
        string? copy = state == JsonListState.Damaged ? KeepCopy() : null;
        AtomicFile.WriteAllText(_filePath, json);
        return copy;
    }

    private IReadOnlyList<T> Read(out JsonListState state)
    {
        state = JsonListState.Ready;
        string json;
        try
        {
            json = File.ReadAllText(_filePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        try
        {
            if (JsonSerializer.Deserialize<List<T?>>(json, Options) is { } items && !items.Contains(null))
            {
                return items.OfType<T>().ToList();
            }
        }
        catch (JsonException)
        {
            // Reported as damaged, below.
        }

        state = JsonListState.Damaged;
        return [];
    }

    /// <summary>Copies the file to the first free "name.damaged.json", "name.damaged-2.json" and so on.</summary>
    private string KeepCopy()
    {
        string stem = Path.Combine(Path.GetDirectoryName(_filePath)!, Path.GetFileNameWithoutExtension(_filePath));
        string extension = Path.GetExtension(_filePath);
        for (int number = 1; ; number++)
        {
            string copy = number == 1 ? $"{stem}.damaged{extension}" : $"{stem}.damaged-{number}{extension}";
            if (!File.Exists(copy))
            {
                string content = File.ReadAllText(_filePath);
                string safe = ConnectionStringPassword.Redact(content);
                if (safe == content)
                {
                    File.Copy(_filePath, copy);
                }
                else
                {
                    AtomicFile.WriteAllText(copy, safe);
                }

                return copy;
            }
        }
    }
}
