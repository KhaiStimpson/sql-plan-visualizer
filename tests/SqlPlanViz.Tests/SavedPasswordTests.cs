using SqlPlanViz.Capture;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// Saved passwords against a stand-in for Windows Credential Manager: failures are reported,
/// "not found" isn't one, and no failure loses a password.
/// </summary>
public sealed class SavedPasswordTests : IDisposable
{
    private const string Server = "made-up.invalid";
    private const string Login = "made-up-login";

    private readonly StorageTestFolder _folder = new();
    private readonly FakeVault _vault = new();
    private readonly PasswordVaultStore _store;
    private readonly RememberedPassword _form;

    public SavedPasswordTests()
    {
        _store = new PasswordVaultStore(_vault);
        _form = new RememberedPassword(_store);
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void SavesReplacesAndRemoves()
    {
        Assert.Null(_store.Retrieve(Server, Login));
        _store.Save(Server, Login, "first");
        _store.Save(Server, Login, "second");
        Assert.Equal("second", _store.Retrieve(Server, Login));

        _store.Remove(Server, Login);
        _store.Remove(Server, Login);
        Assert.Null(_store.Retrieve(Server, Login));
    }

    [Fact]
    public void EveryFailureOtherThanNotFoundIsReported()
    {
        _vault.FailReads = _vault.FailAdds = _vault.FailRemoves = true;

        Assert.Equal("Could not read the saved password: The vault is broken.", Assert.Throws<PasswordVaultException>(() => _store.Retrieve(Server, Login)).Message);
        Assert.Equal("Could not save the password: The vault is broken.", Assert.Throws<PasswordVaultException>(() => _store.Save(Server, Login, "x")).Message);
        Assert.Equal("Could not delete the saved password: The vault is broken.", Assert.Throws<PasswordVaultException>(() => _store.Remove(Server, Login)).Message);
    }

    [Fact]
    public void AFailedSaveKeepsTheOldPasswordAndSaysSo()
    {
        _store.Save(Server, Login, "old");
        _vault.FailAdds = true;

        Assert.Equal("Could not save the password: The vault is broken.", _form.Apply(Server, Login, "new", remember: true));

        Assert.True(_form.IsStored);
        Assert.Equal("old", _store.Retrieve(Server, Login));
    }

    [Fact]
    public void AFailedFirstSaveDoesNotClaimAPasswordIsStored()
    {
        _vault.FailAdds = true;

        Assert.NotNull(_form.Apply(Server, Login, "new", remember: true));

        Assert.False(_form.IsStored);
    }

    [Fact]
    public void ConnectingAfterAReadErrorKeepsTheStoredPassword()
    {
        _store.Save(Server, Login, "kept");
        _vault.FailReads = true;
        Assert.Null(_form.Read(Server, Login, out string? problem));
        Assert.Equal("Could not read the saved password: The vault is broken.", problem);

        // The vault works again by the time the form is committed, unticked because nothing was read.
        _vault.FailReads = false;
        Assert.Equal(
            "The saved password couldn't be read, so it was left in Windows Credential Manager.",
            _form.Apply(Server, Login, "typed", remember: false));

        Assert.True(_form.IsStored);
        Assert.Equal("kept", _store.Retrieve(Server, Login));
    }

    [Fact]
    public void UntickingRememberDeletesAPasswordThatWasRead()
    {
        _store.Save(Server, Login, "x");
        Assert.Equal("x", _form.Read(Server, Login, out _));

        Assert.Null(_form.Apply(Server, Login, "x", remember: false));

        Assert.False(_form.IsStored);
        Assert.Null(_store.Retrieve(Server, Login));
    }

    [Fact]
    public void RememberWithNoPasswordTypedKeepsWhatIsStored()
    {
        Assert.Null(_form.Apply(Server, Login, "", remember: true));
        Assert.False(_form.IsStored);

        _store.Save(Server, Login, "kept");
        Assert.Null(_form.Apply(Server, Login, "", remember: true));
        Assert.True(_form.IsStored);
        Assert.Equal("kept", _store.Retrieve(Server, Login));
    }

    [Fact]
    public void AFailedForgetSaysSoAndStaysAvailable()
    {
        _store.Save(Server, Login, "x");
        _vault.FailRemoves = true;

        Assert.Equal("Could not delete the saved password: The vault is broken.", _form.Forget(Server, Login));
        Assert.True(_form.IsStored);
    }

    [Fact]
    public void RemovingAProfileRemovesItsPassword()
    {
        ConnectionProfileStore profiles = SaveProfile();

        Assert.Null(ProfileRemoval.Remove(profiles.Load()[0], profiles, _store));

        Assert.Empty(profiles.Load());
        Assert.Null(_store.Retrieve(Server, Login));
    }

    [Fact]
    public void AProfileStaysWhenItsPasswordCannotBeDeleted()
    {
        ConnectionProfileStore profiles = SaveProfile();
        _vault.FailRemoves = true;

        Assert.Equal(
            "Could not delete the saved password: The vault is broken. “Test” was kept, so you can try again.",
            ProfileRemoval.Remove(profiles.Load()[0], profiles, _store));

        Assert.Single(profiles.Load());
    }

    [Fact]
    public void AProfileThatCannotBeRemovedIsReported()
    {
        ConnectionProfileStore profiles = SaveProfile();
        StorageTestFolder.MakeReadOnly(profiles.FilePath);

        string? problem = ProfileRemoval.Remove(profiles.Load()[0], profiles, _store);

        Assert.StartsWith("Could not remove “Test”: ", problem, StringComparison.Ordinal);
        Assert.EndsWith(" Its saved password was deleted.", problem, StringComparison.Ordinal);
        Assert.Single(profiles.Load());
    }

    private ConnectionProfileStore SaveProfile()
    {
        ConnectionProfileStore profiles = new(_folder.PathOf("connection-profiles.json"));
        profiles.Save(new ConnectionProfile
        {
            Name = "Test",
            Server = Server,
            UserId = Login,
            Auth = AuthMode.SqlLogin,
            PasswordIsVaulted = true,
        });
        _store.Save(Server, Login, "x");
        return profiles;
    }

    private sealed class FakeVault : IPasswordVault
    {
        private readonly Dictionary<string, string> _entries = [];

        public bool FailReads { get; set; }

        public bool FailAdds { get; set; }

        public bool FailRemoves { get; set; }

        public string Retrieve(string resource, string account)
        {
            FailIf(FailReads);
            return _entries.TryGetValue(account, out string? password) ? password : throw NotFound();
        }

        public void Add(string resource, string account, string password)
        {
            FailIf(FailAdds);
            _entries[account] = password;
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
    }

    /// <summary>WinRT errors are recognised by their HRESULT, whatever type they arrive as.</summary>
    private sealed class WindowsError : Exception
    {
        public WindowsError(string message, int hresult)
            : base(message) => HResult = hresult;
    }
}
