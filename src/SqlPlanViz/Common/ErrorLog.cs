namespace SqlPlanViz.Common;

/// <summary>
/// The detail behind a problem the app has shown in plain words, for whoever has to fix it.
/// Each problem is written once per run: the same plan is analysed again on every re-plan.
/// </summary>
public sealed class ErrorLog
{
    public const string FileName = "errors.log";

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly HashSet<string> _written = [];

    public ErrorLog(string filePath, TimeProvider timeProvider)
    {
        _filePath = filePath;
        _timeProvider = timeProvider;
    }

    /// <summary>Returns false when the problem couldn't be written. Never throws.</summary>
    public bool Write(string problem, Exception exception)
    {
        string entry = $"{problem}{Environment.NewLine}{exception}";
        if (_written.Contains(entry))
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.AppendAllText(_filePath, $"{_timeProvider.GetLocalNow():O} {entry}{Environment.NewLine}{Environment.NewLine}");
            _written.Add(entry);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
