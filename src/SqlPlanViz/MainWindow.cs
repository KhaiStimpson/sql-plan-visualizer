using Microsoft.UI.Xaml;
using SqlPlanViz.Common;
using SqlPlanViz.Themes;
using SqlPlanViz.Views;

namespace SqlPlanViz;

/// <summary>
/// Thin host for <see cref="MainPage"/>. The content lives in a Page rather than directly
/// in the Window because compiled bindings that use a converter need a FrameworkElement
/// root, and Window is not one.
/// </summary>
public sealed class MainWindow : Window
{
    public MainWindow()
    {
        Title = AppInfo.ProductName;

        // Reduced motion: the setting combined with Windows' animation setting, re-read whenever
        // the window is activated (the user may have changed it in Windows meanwhile).
        GaugeMotion.Preference = SettingsService.Current.ReducedMotion;
        Activated += (_, _) => GaugeMotion.Refresh();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "PlanLens.ico"));

        // No backdrop material: Gauge paints the root bg-0 and the title bar bg-2 itself
        // (docs/design/gauge/PLATFORMS.md, "Native window chrome").
        string[] args = Environment.GetCommandLineArgs();
        ExtendsContentIntoTitleBar = true;
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        AppWindow.Resize(WindowSizing.OpenSize(hwnd));
        WindowSizing.EnforceMinimum(hwnd);

        // A developer view of every Gauge style, for judging them in both themes.
        if (args.Length > 1 && args[1] == "--gallery")
        {
            GaugeGalleryPage gallery = new();
            Content = gallery;
            ThemeService.Attach(this, gallery);
            SetTitleBar(gallery.TitleBar);
            return;
        }

        MainPage page = new();
        Content = page;

        // The stored theme goes on before the window is first shown, so it never paints in
        // the system theme and then flips.
        ThemeService.Attach(this, page);
        SetTitleBar(page.TitleBar);

        // Keep the palette button in the title bar clickable as the window and the bar resize.
        page.TitleBarLayoutChanged += (_, _) => page.UpdateTitleBarPassthrough(AppWindow);

        // Taskbar and Alt+Tab: "<file> — Sagaro PlanLens", or "Sagaro PlanLens" with no plan.
        page.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModels.MainViewModel.SourceLabel) or nameof(ViewModels.MainViewModel.HasPlan))
            {
                Title = AppInfo.WindowTitle(page.ViewModel.HasPlan ? page.ViewModel.SourceLabel : null);
            }
        };

        // "Open with" / command line: PlanLens.exe some-plan.sqlplan
        // Several paths open in order, each a session plan, so two can be compared at once.
        List<string> paths = args.Skip(1).Where(File.Exists).Select(Path.GetFullPath).ToList();
        if (paths.Count > 0)
        {
            page.Loaded += async (_, _) =>
            {
                foreach (string path in paths)
                {
                    await page.OpenPathAsync(path);
                }
            };
        }
    }
}
