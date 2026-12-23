using CommunityToolkit.Mvvm.ComponentModel;
using SqlPlanViz.Capture;
using SqlPlanViz.Model;

namespace SqlPlanViz.ViewModels;

public sealed partial class IndexSuggestionItem : ObservableObject
{
    public IndexSuggestionItem(MissingIndexSuggestion suggestion) => Suggestion = suggestion;

    public MissingIndexSuggestion Suggestion { get; }

    public string DisplayTarget => Suggestion.DisplayTarget;
    public string ImpactText => Suggestion.ImpactText;
    public string ColumnSummary => Suggestion.ColumnSummary;
    public string SuggestedCreateStatement => Suggestion.SuggestedCreateStatement;
    public string Caveat => "A new index adds storage and write-maintenance cost; validate the workload before deployment.";

    [ObservableProperty]
    private string _verificationText = "Waiting for live index verification.";

    [ObservableProperty]
    private bool _canShowScript;

    [ObservableProperty]
    private bool _isChecking;

    /// <summary>Drops the last answer: it may be about another server.</summary>
    public void MarkChecking()
    {
        IsChecking = true;
        CanShowScript = false;
        VerificationText = "Checking table size and existing indexes…";
    }

    public void MarkUnavailable(string message)
    {
        IsChecking = false;
        CanShowScript = false;
        VerificationText = message;
    }

    public void ApplyVerification(DatabaseObjectContext? context)
    {
        IsChecking = false;
        if (context is null)
        {
            MarkUnavailable("The suggested table was not found in the connected database; DDL is hidden.");
            return;
        }

        if (context.RowCount < 1000)
        {
            MarkUnavailable($"Verified table size: only {context.RowCount:N0} rows. A new index is unlikely to beat a scan, so DDL is hidden.");
            return;
        }

        HashSet<string> equality = Suggestion.EqualityColumns.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> inequality = Suggestion.InequalityColumns.Select(Normalize).ToList();
        HashSet<string> proposedIncludes = Suggestion.IncludedColumns.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<DatabaseIndexInfo> matching = context.Indexes.Where(index =>
            equality.Count + inequality.Count > 0
            && HasKeys(index, equality, inequality)
            && proposedIncludes.IsSubsetOf(index.KeyColumns.Concat(index.IncludedColumns).Append(index.PartitionColumn ?? string.Empty).Select(Normalize))).ToList();

        if (matching.Find(index => !index.IsDisabled && index.Filter is null) is { } covering)
        {
            MarkUnavailable($"Existing index {covering.Name} already covers these keys and includes; duplicate DDL is hidden.");
            return;
        }

        CanShowScript = true;
        VerificationText = $"Verified against {context.Indexes.Count} existing indexes on {context.RowCount:N0} rows. No covering equivalent was found."
            + (matching.FirstOrDefault() is { } unusable ? NearMiss(unusable) : string.Empty);
    }

    /// <summary>
    /// True when the index can be searched like the suggested one. Columns compared with = work in any
    /// order as long as nothing comes before or between them. The rest have to follow, in the same order.
    /// </summary>
    private static bool HasKeys(DatabaseIndexInfo index, HashSet<string> equality, List<string> inequality)
    {
        List<string> keys = index.KeyColumns.Select(Normalize).ToList();
        return equality.SetEquals(keys.Take(equality.Count))
            && keys.Skip(equality.Count).Take(inequality.Count).SequenceEqual(inequality, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Says why an index with the right columns doesn't count.</summary>
    private static string NearMiss(DatabaseIndexInfo index) => index.IsDisabled
        ? $" {index.Name} has these columns but is disabled; rebuilding it may be enough."
        : $" {index.Name} has these columns, but only for rows where {index.Filter}.";

    private static string Normalize(string value) => value.Split('.').Last().Trim('[', ']').Trim();
}
