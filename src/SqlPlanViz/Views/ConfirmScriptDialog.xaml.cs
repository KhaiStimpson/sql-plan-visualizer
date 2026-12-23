using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SqlPlanViz.Capture;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Themes;

namespace SqlPlanViz.Views;

/// <summary>
/// Confirms the database half of "Apply and re-plan": the index and statistics scripts the Fix
/// view proposes. Same shape as <see cref="ConfirmRunDialog"/> — the server and database in the
/// header, each script listed in full under its title, and a tick box before the run button
/// enables.
/// </summary>
public sealed partial class ConfirmScriptDialog : UserControl
{
    private readonly string _target;
    private readonly string _login;

    public ConfirmScriptDialog(ConnectionSettings connection, IReadOnlyList<ProposedChange> scripts)
    {
        InitializeComponent();
        _target = connection.DescribeTarget();
        _login = connection.Auth switch
        {
            AuthMode.SqlLogin => connection.UserId,
            AuthMode.EntraMfa => string.IsNullOrWhiteSpace(connection.UserId) ? "your Entra account" : connection.UserId,
            _ => Environment.UserName,
        };

        GaugeTokenSet tokens = GaugeTokens.For(ThemeService.ActualTheme);
        HeadlineText.Text = scripts.Count == 1
            ? "Changes the database: 1 script will run"
            : $"Changes the database: {scripts.Count} scripts will run";

        for (int i = 0; i < scripts.Count; i++)
        {
            ProposedChange change = scripts[i];
            StackPanel block = new()
            {
                Padding = new Thickness(10, 6, 10, 8),
                Spacing = 4,
                BorderBrush = new SolidColorBrush(tokens.Line),
                BorderThickness = new Thickness(0, i == 0 ? 0 : 1, 0, 0),
            };
            block.Children.Add(new TextBlock
            {
                Text = change.Title,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(tokens.Fg0),
            });
            block.Children.Add(new TextBlock
            {
                Text = change.Script?.Trim() ?? string.Empty,
                FontFamily = GaugeFonts.Mono,
                FontSize = 12,
                Foreground = new SolidColorBrush(tokens.Fg0),
                IsTextSelectionEnabled = true,
            });
            if (!string.IsNullOrWhiteSpace(change.Caveat))
            {
                block.Children.Add(new TextBlock
                {
                    Text = change.Caveat,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(tokens.Fg2),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            ScriptsHost.Items.Add(block);
        }

        ConfirmText.Text = $"I understand this will change {_target}.";
    }

    /// <summary>Raised when the tick box changes, so the host can enable or disable its run button.</summary>
    public event EventHandler<bool>? ConfirmationChanged;

    public bool IsConfirmed => ConfirmCheck.IsChecked == true;

    /// <summary>Wording for the dialog's primary button.</summary>
    public string RunButtonText => "Run scripts and re-plan";

    /// <summary>"This will change <c>sql-dev01 · SalesDb</c> as <c>khai@corp</c>." with target and login in mono fg-0.</summary>
    public UIElement Subtitle
    {
        get
        {
            GaugeTokenSet tokens = GaugeTokens.For(ThemeService.ActualTheme);
            TextBlock block = new() { Style = (Style)Application.Current.Resources["GaugeDialogSubtitle"] };
            block.Inlines.Add(new Run { Text = "This will change " });
            block.Inlines.Add(new Run { Text = _target, FontFamily = GaugeFonts.Mono, FontSize = 12, Foreground = new SolidColorBrush(tokens.Fg0) });
            block.Inlines.Add(new Run { Text = " as " });
            block.Inlines.Add(new Run { Text = _login, FontFamily = GaugeFonts.Mono, FontSize = 12, Foreground = new SolidColorBrush(tokens.Fg0) });
            block.Inlines.Add(new Run { Text = "." });
            return block;
        }
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e) =>
        ConfirmationChanged?.Invoke(this, IsConfirmed);
}
