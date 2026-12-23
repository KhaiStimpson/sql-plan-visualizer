using System.Reflection;
using System.Runtime.InteropServices;

namespace SqlPlanViz.Common;

/// <summary>The product's names, version and links, in one place (Sagaro app standard §2, §5).</summary>
public static class AppInfo
{
    public const string ProductName = "Sagaro PlanLens";

    public const string ShortName = "PlanLens";

    public const string Description =
        "Ranked findings from SQL Server execution plans, explained in practical terms, with the fix written out.";

    public const string RepositoryUrl = "https://github.com/KhaiStimpson/sql-plan-visualizer";

    public const string WebsiteUrl = "https://sagaro.stimpson.dev/planlens";

    /// <summary>The window title: "&lt;document&gt; — Sagaro PlanLens", or the product name alone.</summary>
    public static string WindowTitle(string? document) =>
        string.IsNullOrWhiteSpace(document) ? ProductName : $"{document} — {ProductName}";

    /// <summary>The version without the commit, for example 1.0.0.</summary>
    public static string Version
    {
        get
        {
            string informational = Informational;
            int plus = informational.IndexOf('+');
            return plus < 0 ? informational : informational[..plus];
        }
    }

    /// <summary>The short commit the build came from (SourceRevisionId), or "unknown".</summary>
    public static string Commit
    {
        get
        {
            string informational = Informational;
            int plus = informational.IndexOf('+');
            return plus < 0 || plus == informational.Length - 1 ? "unknown" : informational[(plus + 1)..];
        }
    }

    private static string Informational =>
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    /// <summary>The four lines "Copy version info" puts on the clipboard.</summary>
    public static string VersionInfo()
    {
        string sdk = typeof(Microsoft.UI.Xaml.Application).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(Microsoft.UI.Xaml.Application).Assembly.GetName().Version?.ToString()
            ?? "unknown";
        return string.Join(Environment.NewLine,
            $"{ProductName} {Version} ({Commit})",
            $"OS: {RuntimeInformation.OSDescription} ({Environment.OSVersion.Version})",
            $"Runtime: {RuntimeInformation.FrameworkDescription}",
            $"Windows App SDK: {sdk}");
    }
}
