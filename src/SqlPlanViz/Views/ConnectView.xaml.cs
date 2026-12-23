using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SqlPlanViz.Capture;
using SqlPlanViz.Common;
using SqlPlanViz.Themes;

namespace SqlPlanViz.Views;

/// <summary>
/// Connection + query entry for live capture (TDD §6B). Nothing here is persisted —
/// §10 assumes credentials are re-entered per session.
/// </summary>
public sealed partial class ConnectView : UserControl
{
    private readonly ConnectionSettings _settings;
    private readonly PlanCaptureService _capture = new();
    private readonly RecentConnectionsStore _recent = new();
    private readonly PasswordVaultStore _passwords = new();
    private readonly RememberedPassword _password;
    private readonly ConnectionProfileStore _profiles = new();
    private readonly IReadOnlyList<RecentConnection> _recentConnections;

    /// <summary>The connection string that the password beside it was filled in for, or null when the user typed it.</summary>
    private string? _filledInFor;

    public ConnectView(ConnectionSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _password = new RememberedPassword(_passwords);
        _recentConnections = _recent.Load();
        ServerBox.ItemsSource = DistinctServers(string.Empty);

        ServerBox.Text = settings.Server;
        DatabaseBox.Text = settings.Database;
        UserBox.Text = settings.UserId;
        EncryptBox.IsChecked = settings.Encrypt;
        TrustCertBox.IsChecked = settings.TrustServerCertificate;
        AuthIndex = AuthToIndex(settings.Auth);
        ConnectionStringBox.Text = settings.RawConnectionString;
        if (settings.UseConnectionString)
        {
            StringPasswordBox.Password = settings.Password;
            _filledInFor = settings.RawConnectionString;
        }

        EntryModeIndex = settings.UseConnectionString ? 1 : 0;
        ApplyEntryMode();
        PrefillPassword(settings.Server, settings.UserId);
        if (RefreshProfiles() is { } problem)
        {
            ShowProfileResult(problem, failed: true);
        }
    }

    /// <summary>Re-reads the profile names. Returns why they couldn't be read, or null.</summary>
    private string? RefreshProfiles()
    {
        ProfileBox.ItemsSource = _profiles.Load(out string? problem).Select(p => p.Name).ToList();
        return problem;
    }

    /// <summary>What a profile action did, in words; a failure is in crit too. Read out by a screen reader.</summary>
    private void ShowProfileResult(string text, bool failed = false)
    {
        GaugeTokenSet tokens = GaugeTokens.For(ActualTheme);
        ProfileResult.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(failed ? tokens.Crit : tokens.Fg2);
        ProfileResult.Text = text;
        LiveRegion.Announce(ProfileResult);
    }

    /// <summary>
    /// Fills <c>PasswordBox</c> and ticks "Remember password" when Windows Credential Manager
    /// holds a password for this server + login, so a re-commit keeps it stored. Otherwise clears
    /// both: a password already in the form belongs to another server or login.
    /// </summary>
    private void PrefillPassword(string server, string userId)
    {
        string? stored = _password.Read(server, userId, out string? problem);
        PasswordBox.Password = stored ?? string.Empty;
        RememberPasswordBox.IsChecked = stored is not null;
        ShowPasswordProblem(problem is null ? null : $"{problem} Any saved password is kept; type it to connect.");
        ForgetPasswordButton.IsEnabled = _password.IsStored;
    }

    /// <summary>Says what went wrong with the saved password, or clears the message. Read out by a screen reader.</summary>
    private void ShowPasswordProblem(string? problem)
    {
        PasswordProblem.Text = problem ?? string.Empty;
        PasswordProblem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        if (problem is not null)
        {
            LiveRegion.Announce(PasswordProblem);
        }
    }

    /// <summary>
    /// Enables "Forget saved password" only when a vault entry exists for the current key, or may
    /// exist because it can't be read.
    /// </summary>
    private void UpdateForgetPasswordState()
    {
        if (ForgetPasswordButton is null)
        {
            return;
        }

        _ = _password.Read(ServerBox.Text, UserBox.Text, out _);
        ForgetPasswordButton.IsEnabled = _password.IsStored;
    }

    private void OnUserTextChanged(object sender, TextChangedEventArgs e) => UpdateForgetPasswordState();

    private void OnForgetPassword(object sender, RoutedEventArgs e)
    {
        string? problem = _password.Forget(ServerBox.Text, UserBox.Text);
        ShowPasswordProblem(problem);
        if (problem is null)
        {
            PasswordBox.Password = string.Empty;
            RememberPasswordBox.IsChecked = false;
        }

        ForgetPasswordButton.IsEnabled = _password.IsStored;
    }

    /// <summary>
    /// When true the view is for opening a connection only — the query editor and the
    /// actual/estimated mode picker are hidden. Everything else is unchanged.
    /// </summary>
    public bool ConnectOnly
    {
        get => _connectOnly;
        set
        {
            _connectOnly = value;
            Visibility visibility = value ? Visibility.Collapsed : Visibility.Visible;
            QueryPanel.Visibility = visibility;
            ModePanel.Visibility = visibility;
        }
    }

    private bool _connectOnly;

    public string Query => QueryBox.Text;

    public CaptureMode Mode =>
        EstimatedModeRadio.IsChecked == true ? CaptureMode.EstimatedOnly : CaptureMode.Actual;

    /// <summary>0 = enter details, 1 = paste a connection string (the segmented control).</summary>
    private int EntryModeIndex
    {
        get => RawModeRadio?.IsChecked == true ? 1 : 0;
        set
        {
            DetailsModeRadio.IsChecked = value == 0;
            RawModeRadio.IsChecked = value == 1;
        }
    }

    /// <summary>0 = Windows, 1 = SQL Server, 2 = Microsoft Entra MFA (the segmented control).</summary>
    private int AuthIndex
    {
        get => SqlAuthRadio?.IsChecked == true ? 1 : EntraAuthRadio?.IsChecked == true ? 2 : 0;
        set
        {
            WindowsAuthRadio.IsChecked = value == 0;
            SqlAuthRadio.IsChecked = value == 1;
            EntraAuthRadio.IsChecked = value == 2;
        }
    }

    private void OnEntryModeChanged(object sender, RoutedEventArgs e) => ApplyEntryMode();

    // --- Recent-connection suggestions -------------------------------------------------

    private void OnServerTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            sender.ItemsSource = DistinctServers(sender.Text);
        }

        UpdateForgetPasswordState();
    }

    private void OnDatabaseTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            sender.ItemsSource = DistinctDatabases(ServerBox.Text, sender.Text);
        }
    }

    private void OnServerSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is not string server)
        {
            return;
        }

        RecentConnection? match = _recentConnections.FirstOrDefault(
            c => string.Equals(c.Server, server, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }

        DatabaseBox.Text = match.Database;
        UserBox.Text = match.UserId;
        AuthIndex = AuthToIndex(match.Auth);
        PrefillPassword(match.Server, match.UserId);
    }

    private List<string> DistinctServers(string? term)
    {
        string needle = term?.Trim() ?? string.Empty;
        return _recentConnections
            .Select(c => c.Server)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(s => needle.Length == 0 || s.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private List<string> DistinctDatabases(string? server, string? term)
    {
        string host = server?.Trim() ?? string.Empty;
        string needle = term?.Trim() ?? string.Empty;
        return _recentConnections
            .Where(c => host.Length == 0 || string.Equals(c.Server, host, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Database)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => needle.Length == 0 || d.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void ApplyEntryMode()
    {
        if (DetailsPanel is null || ConnectionStringPanel is null)
        {
            return;
        }

        bool useRaw = EntryModeIndex == 1;
        DetailsPanel.Visibility = useRaw ? Visibility.Collapsed : Visibility.Visible;
        ConnectionStringPanel.Visibility = useRaw ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAuthChanged(object sender, RoutedEventArgs e)
    {
        if (SqlAuthPanel is null)
        {
            return;
        }

        SqlAuthPanel.Visibility = AuthIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Authentication order: 0 = Windows, 1 = SQL Server, 2 = Microsoft Entra MFA.
    private static int AuthToIndex(AuthMode auth) => auth switch
    {
        AuthMode.SqlLogin => 1,
        AuthMode.EntraMfa => 2,
        _ => 0,
    };

    private static AuthMode IndexToAuth(int index) => index switch
    {
        1 => AuthMode.SqlLogin,
        2 => AuthMode.EntraMfa,
        _ => AuthMode.Windows,
    };

    /// <summary>
    /// Pushes the form back into the shared settings object. Returns what went wrong with the
    /// saved password, or null; the settings are good either way.
    /// </summary>
    public string? Commit()
    {
        if (EntryModeIndex == 1)
        {
            // Connection-string mode is authoritative: record only the pasted string and
            // leave the form fields cleared so nothing stale feeds the connection.
            _settings.Reset();
            _settings.UseConnectionString = true;
            _settings.RawConnectionString = ConnectionStringBox.Text.Trim();
            _settings.Password = StringPasswordBox.Password;
            // Connection-string mode: skip the recent list — the pasted string may embed a
            // password, and it is not a form target worth suggesting back.
            return null;
        }

        _settings.Server = ServerBox.Text.Trim();
        _settings.Database = DatabaseBox.Text.Trim();
        _settings.Auth = IndexToAuth(AuthIndex);
        _settings.UserId = UserBox.Text.Trim();
        _settings.Password = PasswordBox.Password;
        _settings.Encrypt = EncryptBox.IsChecked == true;
        _settings.TrustServerCertificate = TrustCertBox.IsChecked == true;
        _settings.RawConnectionString = string.Empty;
        _settings.UseConnectionString = false;

        // Remember this target (server / database / login / auth — never the password).
        // Record() no-ops on a blank server and caps the list at 10.
        _recent.Record(new RecentConnection(
            _settings.Server, _settings.Database, _settings.UserId, _settings.Auth));

        // Opt-in password storage (Phase 5): only for SQL login, only when the box is checked.
        // Unchecked (or any other auth) removes any previously stored entry for this key.
        string? problem = _password.Apply(
            _settings.Server,
            _settings.UserId,
            _settings.Password,
            remember: _settings.Auth == AuthMode.SqlLogin && RememberPasswordBox.IsChecked == true);
        ShowPasswordProblem(problem);
        ForgetPasswordButton.IsEnabled = _password.IsStored;
        return problem;
    }

    // --- Named connection profiles (Phase 6) ------------------------------------------

    private void OnSaveProfile(object sender, RoutedEventArgs e)
    {
        string name = ProfileNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowProfileResult("Enter a profile name.");
            return;
        }

        Commit();
        ProfileSaveResult result = ProfileSaving.Save(
            BuildProfile(name),
            _settings.Password,
            RememberStringPasswordBox.IsChecked == true,
            _profiles,
            _passwords);
        RefreshProfiles();
        ShowProfileResult(result.Message, result.Failed);
    }

    private void OnRenameProfile(object sender, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not string current)
        {
            ShowProfileResult("Select a profile to rename.");
            return;
        }

        string newName = ProfileNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            ShowProfileResult("Type the new name in the profile-name box first.");
            return;
        }

        ProfileRenameResult result;
        try
        {
            result = _profiles.Rename(current, newName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowProfileResult($"Could not rename “{current}”: {ex.Message}", failed: true);
            return;
        }

        RefreshProfiles();
        switch (result)
        {
            case ProfileRenameResult.Renamed:
                ShowProfileResult($"Renamed “{current}” to “{newName}”.");
                break;
            case ProfileRenameResult.NameInUse:
                ShowProfileResult("Rename failed — that name is already in use.", failed: true);
                break;
            default:
                ShowProfileResult($"Rename failed — “{current}” is no longer saved.", failed: true);
                break;
        }
    }

    private void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not string current)
        {
            ShowProfileResult("Select a profile to delete.");
            return;
        }

        IReadOnlyList<ConnectionProfile> saved = _profiles.Load(out string? unread);
        ConnectionProfile? profile = saved.FirstOrDefault(p => string.Equals(p.Name, current, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            ShowProfileResult(unread ?? $"“{current}” is no longer saved.", failed: true);
            return;
        }

        bool shared = ProfileRemoval.IsPasswordShared(profile, saved);
        string? problem = ProfileRemoval.Remove(profile, _profiles, _passwords);
        UpdateForgetPasswordState();
        if (problem is not null)
        {
            ShowProfileResult(problem, failed: true);
            return;
        }

        RefreshProfiles();
        if (!profile.PasswordIsVaulted)
        {
            ShowProfileResult($"Deleted “{current}”.");
            return;
        }

        if (shared)
        {
            ShowProfileResult($"Deleted “{current}”. Its saved password was kept, because another saved profile uses it.");
            return;
        }

        // Left ticked, connecting would save the deleted password again.
        CheckBox remember = profile.IsRawConnectionString ? RememberStringPasswordBox : RememberPasswordBox;
        remember.IsChecked = false;
        ShowProfileResult($"Deleted “{current}” and its saved password.");
    }

    private void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not string name)
        {
            return;
        }

        ConnectionProfile? profile = _profiles.Load(out string? problem)
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            ShowProfileResult(problem ?? $"“{name}” is no longer saved.", failed: true);
            return;
        }

        if (profile.IsRawConnectionString)
        {
            LoadConnectionString(profile);
            return;
        }

        EntryModeIndex = 0;
        ServerBox.Text = profile.Server;
        DatabaseBox.Text = profile.Database;
        UserBox.Text = profile.UserId;
        EncryptBox.IsChecked = profile.Encrypt;
        TrustCertBox.IsChecked = profile.TrustServerCertificate;
        AuthIndex = AuthToIndex(profile.Auth);
        ApplyEntryMode();

        PrefillPassword(profile.Server, profile.UserId);
    }

    /// <summary>
    /// Shows a connection string profile, with its saved password in the field beside the string
    /// rather than in plain sight inside it. Asks for the password when there should be one.
    /// </summary>
    private void LoadConnectionString(ConnectionProfile profile)
    {
        string text = profile.RawConnectionString;
        string? password = null;
        string? problem = null;

        // A password still in the string is one that couldn't be moved to Windows at startup.
        if (ConnectionStringPassword.TrySplit(text, out string withoutPassword, out string? inText))
        {
            text = withoutPassword;
            password = inText;
        }

        if (password is null)
        {
            try
            {
                password = _passwords.Retrieve(profile.PasswordServer, profile.PasswordLogin);
            }
            catch (PasswordVaultException ex)
            {
                problem = $"{ex.Message} Any saved password is kept; type it to connect.";
            }
        }

        // Still ticked when the password couldn't be read, so saving again doesn't delete it.
        RememberStringPasswordBox.IsChecked = password is not null || problem is not null;
        if (problem is null && password is null && ConnectionStringPassword.IsMissing(text))
        {
            problem = $"No password is saved for “{profile.Name}”. Type it to connect.";
        }

        _filledInFor = text;
        StringPasswordBox.Password = password ?? string.Empty;
        ConnectionStringBox.Text = text;
        EntryModeIndex = 1;
        ApplyEntryMode();
        ShowPasswordProblem(problem);
    }

    /// <summary>Clears a filled-in password once the string names another server or login: it isn't for that one.</summary>
    private void OnConnectionStringChanged(object sender, TextChangedEventArgs e)
    {
        if (_filledInFor is not null
            && ConnectionStringPassword.TrySplit(ConnectionStringBox.Text, out _, out _)
            && !ConnectionStringPassword.IsSameLogin(_filledInFor, ConnectionStringBox.Text))
        {
            _filledInFor = null;
            StringPasswordBox.Password = string.Empty;
            RememberStringPasswordBox.IsChecked = false;
        }
    }

    /// <summary>Snapshots the just-committed <see cref="_settings"/> as a named profile (no password).</summary>
    private ConnectionProfile BuildProfile(string name) => new(
        name,
        _settings.Server,
        _settings.Database,
        _settings.Auth,
        _settings.UserId,
        _settings.Encrypt,
        _settings.TrustServerCertificate,
        _settings.Auth == AuthMode.SqlLogin && _password.IsStored,
        _settings.UseConnectionString,
        _settings.RawConnectionString);

    /// <summary>
    /// Tests the form's connection; the dialog's footer button calls this. The result is a
    /// word first ("Connected in 0.4 s" in ok, or the error in crit), never colour alone.
    /// </summary>
    public async Task TestConnectionAsync()
    {
        Commit();
        GaugeTokenSet tokens = Themes.GaugeTokens.For(ActualTheme);
        TestResult.Visibility = Visibility.Visible;
        TestResult.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(tokens.Fg2);
        TestResult.Text = "Connecting…";

        Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string banner = await _capture.TestConnectionAsync(_settings);
            TestResult.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(tokens.Fg1);
            TestResult.Text = $"Connected in {stopwatch.Elapsed.TotalSeconds:0.0} s";
            ToolTipService.SetToolTip(TestResult, banner);
        }
        catch (PlanCaptureException ex)
        {
            TestResult.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(tokens.Crit);
            TestResult.Text = $"Could not connect: {ex.Message}";
        }
    }
}
