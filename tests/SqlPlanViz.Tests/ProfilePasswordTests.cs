using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using SqlPlanViz.Capture;
using Xunit;

namespace SqlPlanViz.Tests;

/// <summary>
/// A connection string's password is never in a file: not when a profile is saved, not after an
/// old profile is moved, and not in the copy of a damaged file. No failure loses it.
/// </summary>
public sealed class ProfilePasswordTests : IDisposable
{
    private const string Secret = "zq9made-up";
    private const string Text = "Server=made-up.invalid;User ID=made-up-login;Encrypt=False";
    private const string TextWithSecret = Text + ";Password=" + Secret;
    private const string FileName = "connection-profiles.json";

    private static readonly JsonSerializerOptions OldOptions = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly StorageTestFolder _folder = new();
    private readonly FakeVault _vault = new();
    private readonly PasswordVaultStore _passwords;
    private readonly ConnectionProfileStore _profiles;

    public ProfilePasswordTests()
    {
        _passwords = new PasswordVaultStore(_vault);
        _profiles = new ConnectionProfileStore(_folder.PathOf(FileName));
    }

    public void Dispose() => _folder.Dispose();

    // --- Saving ---

    [Fact]
    public void SavingWithConsentKeepsThePasswordInWindowsOnly()
    {
        ProfileSaveResult result = Save("One", TextWithSecret, remember: true);

        Assert.Equal(new ProfileSaveResult("Saved “One”. Its password is kept in Windows Credential Manager.", Failed: false), result);
        ConnectionProfile saved = Assert.Single(_profiles.Load());
        Assert.True(saved.PasswordIsVaulted);
        Assert.Equal(Text + ";", saved.RawConnectionString);
        Assert.Equal(Secret, PasswordOf("One"));
        AssertNoFileHasTheSecret();
    }

    [Fact]
    public void SavingWithoutConsentLeavesThePasswordOutAndSaysSo()
    {
        ProfileSaveResult result = Save("One", TextWithSecret, remember: false);

        Assert.Equal(
            new ProfileSaveResult(
                "Saved “One” without its password, so you type it when you load the profile. To keep the password, tick Remember password with the profile and save again.",
                Failed: false),
            result);
        Assert.False(Assert.Single(_profiles.Load()).PasswordIsVaulted);
        Assert.Empty(_vault.Passwords);
        AssertNoFileHasTheSecret();
    }

    [Fact]
    public void APasswordTypedBesideTheStringIsKeptTheSameWay()
    {
        Save("One", Text, remember: true, typed: Secret);

        Assert.Equal(Text, _profiles.Load()[0].RawConnectionString);
        Assert.Equal(Secret, PasswordOf("One"));
        AssertNoFileHasTheSecret();
    }

    [Theory]
    [InlineData("Server=made-up.invalid;Password=" + Secret + ";x=y")]
    [InlineData("Server=made-up.invalid;Pasword=" + Secret)]
    [InlineData(TextWithSecret + ";Network Library=dbmssocn")]
    [InlineData(TextWithSecret + ";Context Connection=true")]
    public void AStringThatCannotBeReadIsNotSaved(string text)
    {
        ProfileSaveResult result = Save("One", text, remember: true);

        Assert.Equal(
            new ProfileSaveResult(
                "Could not save “One”: PlanLens can't read that connection string, so it can't tell whether there is a password in it. Correct it, then save again.",
                Failed: true),
            result);
        Assert.Empty(_folder.FileNames);
        Assert.Empty(_vault.Passwords);
    }

    [Fact]
    public void WhenWindowsCannotKeepThePasswordNothingIsSaved()
    {
        Save("One", Text + ";Password=old", remember: true);
        _vault.FailAdds = true;

        ProfileSaveResult result = Save("One", TextWithSecret, remember: true);

        Assert.Equal(
            new ProfileSaveResult(
                "Could not save the password: The vault is broken. “One” was not saved. To save it without the password, untick Remember password with the profile.",
                Failed: true),
            result);
        Assert.Equal("old", PasswordOf("One"));
        AssertNoFileHasTheSecret();
    }

    [Fact]
    public void WhenTheFileCannotBeWrittenTheOldPasswordStaysAndTheNewOneGoes()
    {
        Save("One", Text + ";Password=old", remember: true);
        StorageTestFolder.MakeReadOnly(_profiles.FilePath);

        ProfileSaveResult result = Save("One", TextWithSecret, remember: true);

        Assert.True(result.Failed);
        Assert.StartsWith("Could not save “One”: ", result.Message, StringComparison.Ordinal);
        Assert.Equal(["old"], _vault.Passwords);
        Assert.Equal("old", PasswordOf("One"));
    }

    [Fact]
    public void SavingAgainReplacesTheOldPassword()
    {
        Save("One", Text + ";Password=old", remember: true);

        Save("One", TextWithSecret, remember: true);
        Assert.Equal([Secret], _vault.Passwords);

        Save("One", TextWithSecret, remember: false);
        Assert.Empty(_vault.Passwords);
    }

    [Fact]
    public void AnOldPasswordThatCannotBeDeletedIsReported()
    {
        Save("One", TextWithSecret, remember: true);
        _vault.FailRemoves = true;

        ProfileSaveResult result = Save("One", Text, remember: false);

        Assert.Equal(
            new ProfileSaveResult(
                "Saved “One”. Could not delete the saved password: The vault is broken. You can delete it yourself in Windows Credential Manager, under Web Credentials.",
                Failed: true),
            result);
    }

    [Fact]
    public void SavingAgainWithNothingTypedKeepsThePasswordForTheSameLoginOnly()
    {
        Save("One", TextWithSecret, remember: true);

        Save("One", Text + ";Database=other", remember: true);
        Assert.Equal(Secret, PasswordOf("One"));

        Save("One", "Server=elsewhere.invalid;User ID=made-up-login", remember: true);
        Assert.Null(PasswordOf("One"));
        Assert.Empty(_vault.Passwords);
    }

    [Fact]
    public void OneLoginWithTwoPasswordsAndNoLoginAtAllEachKeepTheirOwn()
    {
        Save("One", Text + ";Password=first", remember: true);
        Save("Two", Text + ";Password=second", remember: true);
        Save("None", "Server=made-up.invalid;Password=third", remember: true);

        Assert.Equal(("first", "second", "third"), (PasswordOf("One"), PasswordOf("Two"), PasswordOf("None")));

        Assert.Null(ProfileRemoval.Remove(Profile("One"), _profiles, _passwords));
        Assert.Equal(("second", "third"), (PasswordOf("Two"), PasswordOf("None")));
        Assert.Equal(2, _vault.Passwords.Count);
    }

    [Fact]
    public void ARenamedProfileKeepsItsPassword()
    {
        Save("One", TextWithSecret, remember: true);

        _profiles.Rename("One", "Two");

        Assert.Equal(Secret, PasswordOf("Two"));
    }

    [Fact]
    public void AConnectionStringInTheServerFieldIsNotWrittenAnywhere()
    {
        ConnectionProfile profile = new() { Name = "One", Server = TextWithSecret };

        Assert.Equal(
            "Could not save “One”: the server, database or login has a password in it. Use Paste connection string for a connection string.",
            ProfileSaving.Save(profile, string.Empty, remember: false, _profiles, _passwords).Message);
        new RecentConnectionsStore(_folder.PathOf("recent-connections.json")).Record(new RecentConnection(TextWithSecret, "", "", AuthMode.Windows));

        Assert.Empty(_folder.FileNames);
    }

    // --- Loading ---

    [Fact]
    public void TheSavedPasswordGoesBackIntoTheConnection()
    {
        Save("One", TextWithSecret, remember: true);
        ConnectionSettings settings = new();

        settings.ApplyProfile(Profile("One"), PasswordOf("One"));

        Assert.True(settings.UseConnectionString);
        Assert.Equal(Text + ";", settings.RawConnectionString);
        Assert.Equal(Secret, new SqlConnectionStringBuilder(PlanCaptureService.BuildConnectionString(settings)).Password);
    }

    /// <summary>The profile as version 0.1.0 declares it, read the way it reads the file.</summary>
    [Fact]
    public void AnOlderVersionCanStillReadTheFile()
    {
        Save("One", TextWithSecret, remember: true);

        List<OldProfile>? read = JsonSerializer.Deserialize<List<OldProfile>>(
            File.ReadAllText(_profiles.FilePath),
            OldOptions);

        OldProfile old = Assert.Single(read!);
        Assert.Equal(("One", true, Text + ";", AuthMode.Windows), (old.Name, old.IsRawConnectionString, old.RawConnectionString, old.Auth));
    }

    // --- Moving old profiles ---

    [Fact]
    public void OldPasswordsAreMovedToWindowsOnce()
    {
        WriteOldFile(("One", TextWithSecret), ("Two", Text + ";Pwd='" + Secret + ";2'"), ("Windows", "Server=made-up.invalid;Integrated Security=true"));

        Assert.Equal(
            "The passwords in “One”, “Two” were moved out of connection-profiles.json into Windows Credential Manager. A backup of the old file may still have them.",
            Move());

        Assert.Equal(Secret, PasswordOf("One"));
        Assert.Equal(Secret + ";2", PasswordOf("Two"));
        Assert.Equal(["One", "Two", "Windows"], _profiles.Load().Select(p => p.Name));
        Assert.Equal("Server=made-up.invalid;Integrated Security=true", Profile("Windows").RawConnectionString);
        Assert.Equal([FileName], _folder.FileNames);
        AssertNoFileHasTheSecret();

        Assert.Null(Move());
        Assert.Equal(2, _vault.Passwords.Count);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void AVaultFailureLeavesTheOldFileAsItIs(bool failAdds, bool failReads, bool garble)
    {
        WriteOldFile(("One", TextWithSecret));
        string before = File.ReadAllText(_profiles.FilePath);
        (_vault.FailAdds, _vault.FailReads, _vault.GarbleAdds) = (failAdds, failReads, garble);

        string? message = Move();

        Assert.Contains("The password in “One” is still in connection-profiles.json. PlanLens tries again the next time it starts.", message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(_profiles.FilePath));
        Assert.Empty(_vault.Passwords);

        (_vault.FailAdds, _vault.FailReads, _vault.GarbleAdds) = (false, false, false);
        Assert.StartsWith("The password in “One” was moved", Move(), StringComparison.Ordinal);
        Assert.Equal(Secret, PasswordOf("One"));
    }

    [Fact]
    public void AVaultFailureHalfwayKeepsEveryPasswordSomewhere()
    {
        WriteOldFile(("One", Text + ";Password=first"), ("Two", TextWithSecret));
        _vault.AddsLeft = 1;

        Assert.Equal(
            "The password in “One” was moved out of connection-profiles.json into Windows Credential Manager. A backup of the old file may still have it."
            + " Could not save the password: The vault is broken. The password in “Two” is still in connection-profiles.json. PlanLens tries again the next time it starts.",
            Move());

        Assert.Equal("first", PasswordOf("One"));
        Assert.Equal(TextWithSecret, Profile("Two").RawConnectionString);
    }

    [Fact]
    public void AFileThatCannotBeRewrittenKeepsItsPasswords()
    {
        WriteOldFile(("One", TextWithSecret));
        StorageTestFolder.MakeReadOnly(_profiles.FilePath);

        string? message = Move();

        Assert.StartsWith("Could not update connection-profiles.json: ", message, StringComparison.Ordinal);
        Assert.EndsWith(" The password in “One” is still in connection-profiles.json. PlanLens tries again the next time it starts.", message, StringComparison.Ordinal);
        Assert.Equal(TextWithSecret, Profile("One").RawConnectionString);
        Assert.Empty(_vault.Passwords);
        Assert.Equal([FileName], _folder.FileNames);
    }

    [Theory]
    [InlineData("Server=made-up.invalid;Password=" + Secret + ";x=y")]
    [InlineData(TextWithSecret + ";Network Library=dbmssocn")]
    [InlineData(TextWithSecret + ";Context Connection=true")]
    public void AnOldStringThatCannotBeReadIsLeftAndReported(string text)
    {
        WriteOldFile(("One", text));
        string before = File.ReadAllText(_profiles.FilePath);

        Assert.Equal(
            "PlanLens can't read the connection string in “One”, so any password in it is still in connection-profiles.json. Correct it and save the profile again, or delete the profile.",
            Move());
        Assert.Equal(before, File.ReadAllText(_profiles.FilePath));
        Assert.Empty(_vault.Passwords);

        Assert.Null(ProfileRemoval.Remove(Profile("One"), _profiles, _passwords));
        AssertNoFileHasTheSecret();
    }

    [Fact]
    public void ADamagedOldFileIsNotTouchedByTheMove()
    {
        File.WriteAllText(_profiles.FilePath, "[{\"RawConnectionString\": \"" + TextWithSecret);

        Assert.Null(Move());

        Assert.Equal([FileName], _folder.FileNames);
        Assert.Contains(Secret, File.ReadAllText(_profiles.FilePath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Password=" + Secret)]
    [InlineData("pwd = \\u0022a;" + Secret + "\\u0022;Database=d")]
    [InlineData("PASSWORD=\"a;" + Secret + "\"")]
    [InlineData("Password\\t=\\r\\n" + Secret)]
    public void TheCopyOfADamagedFileHasNoPasswordInIt(string setting)
    {
        File.WriteAllText(_profiles.FilePath, "[\n  {\n    \"Name\": \"Old\",\n    \"RawConnectionString\": \"Server=made-up.invalid;" + setting + "\",\n    \"Encrypt\": true\n  }, damaged");

        ProfileSaveResult result = Save("New", Text, remember: false);

        Assert.Equal("Saved “New”. The old profiles file was damaged, so a copy was kept, without any passwords, as connection-profiles.damaged.json.", result.Message);
        string copy = File.ReadAllText(_folder.PathOf("connection-profiles.damaged.json"));
        Assert.Contains("\"Name\": \"Old\"", copy, StringComparison.Ordinal);
        Assert.Contains("Server=made-up.invalid;(password removed)\n    \"Encrypt\": true", copy, StringComparison.Ordinal);
        AssertNoFileHasTheSecret();
    }

    // --- Deleting ---

    [Fact]
    public void DeletingAConnectionStringProfileDeletesItsPassword()
    {
        Save("One", TextWithSecret, remember: true);

        Assert.Null(ProfileRemoval.Remove(Profile("One"), _profiles, _passwords));

        Assert.Empty(_profiles.Load());
        Assert.Empty(_vault.Passwords);
    }

    [Fact]
    public void AnOlderCopyOfTheProfileStillDeletesTheCurrentPassword()
    {
        Save("One", Text + ";Password=old", remember: true);
        ConnectionProfile shownInSettings = Profile("One");
        Save("One", TextWithSecret, remember: true);

        Assert.Null(ProfileRemoval.Remove(shownInSettings, _profiles, _passwords));

        Assert.Empty(_vault.Passwords);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APasswordAnotherProfileUsesGoesWithTheLastOfThem(bool secondIsMarked)
    {
        // Windows ignores case here, so these are one entry.
        _profiles.Save(SqlLogin("One", "made-up.invalid", vaulted: true));
        _profiles.Save(SqlLogin("Two", "MADE-UP.invalid", vaulted: secondIsMarked));
        _passwords.Save("made-up.invalid", "made-up-login", Secret);

        Assert.True(ProfileRemoval.IsPasswordShared(Profile("One"), _profiles.Load()));
        Assert.Null(ProfileRemoval.Remove(Profile("One"), _profiles, _passwords));
        Assert.Equal(Secret, PasswordOf("Two"));

        Assert.False(ProfileRemoval.IsPasswordShared(Profile("Two"), _profiles.Load()));
        Assert.Null(ProfileRemoval.Remove(Profile("Two"), _profiles, _passwords));
        Assert.Empty(_vault.Passwords);
        Assert.Empty(_profiles.Load());
    }

    [Fact]
    public void AProfileWithAnotherLoginOrKindOfSignInDoesNotKeepThePassword()
    {
        _profiles.Save(SqlLogin("One", "made-up.invalid", vaulted: true));
        _profiles.Save(SqlLogin("Other server", "elsewhere.invalid", vaulted: true));
        ConnectionProfile windows = SqlLogin("Windows", "made-up.invalid", vaulted: false);
        windows.Auth = AuthMode.Windows;
        _profiles.Save(windows);
        _passwords.Save("made-up.invalid", "made-up-login", Secret);

        Assert.Null(ProfileRemoval.Remove(Profile("One"), _profiles, _passwords));

        Assert.Empty(_vault.Passwords);
    }

    [Fact]
    public void NothingIsDeletedWhenTheOtherProfilesCannotBeRead()
    {
        Save("One", TextWithSecret, remember: true);
        ConnectionProfile profile = Profile("One");

        using (StorageTestFolder.DenyReading(_profiles.FilePath))
        {
            Assert.StartsWith("Could not read your saved profiles: ", ProfileRemoval.Remove(profile, _profiles, _passwords), StringComparison.Ordinal);
        }

        Assert.Equal(Secret, PasswordOf("One"));
    }

    private static ConnectionProfile SqlLogin(string name, string server, bool vaulted) =>
        new() { Name = name, Server = server, UserId = "made-up-login", Auth = AuthMode.SqlLogin, PasswordIsVaulted = vaulted };

    private ProfileSaveResult Save(string name, string text, bool remember, string typed = "") =>
        ProfileSaving.Save(
            new ConnectionProfile { Name = name, IsRawConnectionString = true, RawConnectionString = text },
            typed,
            remember,
            _profiles,
            _passwords);

    private string? Move() => ProfilePasswordMove.Run(_profiles, _passwords);

    private ConnectionProfile Profile(string name) => _profiles.Load().Single(p => p.Name == name);

    private string? PasswordOf(string name) => _passwords.Retrieve(Profile(name).PasswordServer, Profile(name).PasswordLogin);

    private void WriteOldFile(params (string Name, string Text)[] profiles) =>
        File.WriteAllText(_profiles.FilePath, JsonSerializer.Serialize(profiles.Select(p => new OldProfile { Name = p.Name, IsRawConnectionString = true, RawConnectionString = p.Text })));

    private void AssertNoFileHasTheSecret() =>
        Assert.All(Directory.GetFiles(_folder.Root), file => Assert.DoesNotContain(Secret, File.ReadAllText(file), StringComparison.Ordinal));

    private sealed class OldProfile
    {
        public string Name { get; set; } = string.Empty;

        public string Server { get; set; } = string.Empty;

        public string Database { get; set; } = string.Empty;

        public AuthMode Auth { get; set; } = AuthMode.Windows;

        public string UserId { get; set; } = string.Empty;

        public bool Encrypt { get; set; } = true;

        public bool TrustServerCertificate { get; set; } = true;

        public bool PasswordIsVaulted { get; set; }

        public bool IsRawConnectionString { get; set; }

        public string RawConnectionString { get; set; } = string.Empty;
    }
}
