using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SqlPlanViz.Common;
using Windows.ApplicationModel.DataTransfer;

namespace SqlPlanViz.Views;

/// <summary>About Sagaro PlanLens (Sagaro app standard §5).</summary>
public sealed partial class AboutView : UserControl
{
    public AboutView()
    {
        InitializeComponent();
        VersionText.Text = $"{AppInfo.Version} · {AppInfo.Commit}";
        DescriptionText.Text = AppInfo.Description;
        RepoLink.NavigateUri = new Uri(AppInfo.RepositoryUrl);
        WebsiteLink.NavigateUri = new Uri(AppInfo.WebsiteUrl);
        CopiedText.Opacity = 0;
        ActualThemeChanged += (_, _) => UpdateLockup();
        Loaded += (_, _) => UpdateLockup();
    }

    /// <summary>The dark lockup on dark, the light one on light.</summary>
    private void UpdateLockup() =>
        Lockup.Source = new SvgImageSource(new Uri(ActualTheme == ElementTheme.Light
            ? "ms-appx:///Assets/sagaro-lockup.svg"
            : "ms-appx:///Assets/sagaro-lockup-dark.svg"))
        {
            RasterizePixelWidth = 480,
        };

    private void OnCopyVersionInfo(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(AppInfo.VersionInfo());
        Clipboard.SetContent(package);
        CopiedText.Opacity = 1;
    }
}
