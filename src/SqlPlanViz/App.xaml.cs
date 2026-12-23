using Microsoft.UI.Xaml;
using SqlPlanViz.Common;

namespace SqlPlanViz;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();

        // A XAML stowed exception (0xc000027b) reaches the event log with no managed stack, so
        // write what we can before the process goes: the only way to diagnose a field crash.
        UnhandledException += (_, e) => WriteCrashLog(e.Exception);
    }

    private static void WriteCrashLog(Exception exception)
    {
        try
        {
            string folder = AppPaths.DataFolder;
            Directory.CreateDirectory(folder);
#pragma warning disable SR5000 // The crash handler needs the real time and must not depend on anything the app set up.
            File.AppendAllText(Path.Combine(folder, "crash.log"), $"{DateTime.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
#pragma warning restore SR5000
        }
#pragma warning disable CA1031 // The app is already crashing, so logging it must not throw, whatever goes wrong.
        catch
#pragma warning restore CA1031
        {
            // Logging a crash must never be the thing that fails.
        }
    }

    /// <summary>
    /// The HWND of the main window. Unpackaged apps have to parent pickers and dialogs to
    /// it explicitly, and only the Window knows it.
    /// </summary>
    public static IntPtr WindowHandle { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        WindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);

        // Anchor the Microsoft Entra MFA popup to the app window (see InteractiveAuthProvider).
        Capture.InteractiveAuthProvider.Register(() => WindowHandle);

        _window.Activate();
    }
}
