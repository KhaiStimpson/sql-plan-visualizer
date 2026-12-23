using SqlPlanViz.Capture;

namespace SqlPlanViz.Tests;

/// <summary>A stand-in for Windows Credential Manager that ignores case like the real one and can be made to fail.</summary>
internal sealed class FakeVault : IPasswordVault
{
    private readonly Dictionary<string, string> _entries = new(StringComparer.OrdinalIgnoreCase);

    public bool FailReads { get; set; }

    public bool FailAdds { get; set; }

    public bool FailRemoves { get; set; }

    /// <summary>Adds work this many more times, then fail.</summary>
    public int AddsLeft { get; set; } = int.MaxValue;

    /// <summary>Adds report success but store something else.</summary>
    public bool GarbleAdds { get; set; }

    public IReadOnlyCollection<string> Passwords => _entries.Values;

    public string Retrieve(string resource, string account)
    {
        FailIf(FailReads);
        return _entries.TryGetValue(account, out string? password) ? password : throw NotFound();
    }

    public void Add(string resource, string account, string password)
    {
        FailIf(FailAdds || AddsLeft-- <= 0);
        _entries[account] = GarbleAdds ? "garbled" : password;
    }

    public void Remove(string resource, string account)
    {
        FailIf(FailRemoves);
        if (!_entries.Remove(account))
        {
            throw NotFound();
        }
    }

    private static void FailIf(bool fail)
    {
        if (fail)
        {
            // Windows repeats the text over several lines.
            throw new WindowsError("The vault is broken.\r\n\r\nThe vault is broken.\r\n", unchecked((int)0x80070520));
        }
    }

    private static WindowsError NotFound() => new("Element not found.", unchecked((int)0x80070490));

    /// <summary>WinRT errors are recognised by their HRESULT, whatever type they arrive as.</summary>
    private sealed class WindowsError : Exception
    {
        public WindowsError(string message, int hresult)
            : base(message) => HResult = hresult;
    }
}
