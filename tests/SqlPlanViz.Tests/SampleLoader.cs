using System.Reflection;

namespace SqlPlanViz.Tests;

/// <summary>
/// Loads the .sqlplan fixtures embedded from Samples/ as resources, keyed by file name.
/// </summary>
public static class SampleLoader
{
    public const string OrdersActual = "orders-actual.sqlplan";
    public const string NestedLoopLookupStorm = "nested-loop-lookup-storm.sqlplan";
    public const string OrdersEstimated = "orders-estimated.sqlplan";

    public static string Load(string sampleFileName)
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        string resourceName = assembly.GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith("." + sampleFileName, StringComparison.Ordinal))
            ?? throw new FileNotFoundException(
                $"No embedded resource found for sample '{sampleFileName}'. " +
                $"Available: {string.Join(", ", assembly.GetManifestResourceNames())}");

        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Embedded resource '{resourceName}' could not be opened.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
