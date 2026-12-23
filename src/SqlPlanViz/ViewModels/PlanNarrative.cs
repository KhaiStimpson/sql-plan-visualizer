using System.Globalization;
using System.Text;
using SqlPlanViz.Common;
using SqlPlanViz.Diagnostics;
using SqlPlanViz.Model;

namespace SqlPlanViz.ViewModels;

/// <summary>Builds a short, paste-ready overview from the statement's ranked diagnostics.</summary>
public static class PlanNarrative
{
    public static string Generate(PlanStatement? statement, ExplanationVerbosity verbosity = ExplanationVerbosity.Expansive)
    {
        if (statement is null)
        {
            return string.Empty;
        }

        string opening = statement.Summary.QueryElapsedMs is double elapsed
            ? $"This query completed in {Format.Milliseconds(elapsed)}"
            : $"This estimated plan contains {statement.AllNodes.Count} operators";

        if (statement.Findings.Count == 0)
        {
            return $"{opening}. {NoFindings(statement)}";
        }

        PlanFinding primary = statement.Findings[0];
        if (verbosity == ExplanationVerbosity.Terse)
        {
            return $"{opening}. {TrimSentence(primary.Title)}.";
        }
        string impact = primary.ImpactFraction > 0
            ? $" It represents about {Format.Percent(primary.ImpactFraction)} of the plan's measured impact."
            : string.Empty;
        string nextStep = primary.Fixes.FirstOrDefault() is { } fix
            ? $" Suggested next step: {TrimSentence(fix.Summary)}."
            : string.Empty;

        PlanFinding? supporting = statement.Findings.Skip(1).FirstOrDefault();
        string context = supporting is null
            ? string.Empty
            : $" The next strongest signal is {LowercaseFirst(TrimSentence(supporting.Title))}.";

        return $"{opening}. {TrimSentence(primary.Title)}.{impact}{context}{nextStep}";
    }

    /// <summary>The sentence for a plan with no findings, which is only clean when every check finished.</summary>
    internal static string NoFindings(PlanStatement statement) => statement.UnfinishedChecks.Count == 0
        ? "The diagnostic rules found no specific tuning problem in the available plan data."
        : "The checks that finished found no specific tuning problem in the available plan data.";

    public static string GenerateMarkdown(PlanStatement statement, ExplanationVerbosity verbosity = ExplanationVerbosity.Expansive)
    {
        StringBuilder markdown = new();
        markdown.AppendLine("## SQL plan diagnosis");
        markdown.AppendLine();
        markdown.AppendLine(Generate(statement, verbosity));
        markdown.AppendLine();
        markdown.AppendLine(CultureInfo.CurrentCulture, $"- Operators: {statement.AllNodes.Count}");
        markdown.AppendLine(CultureInfo.CurrentCulture, $"- Estimated subtree cost: {Format.Cost(statement.Summary.TotalSubtreeCost)}");
        if (statement.Summary.QueryElapsedMs is double elapsed)
        {
            markdown.AppendLine(CultureInfo.CurrentCulture, $"- Elapsed: {Format.Milliseconds(elapsed)}");
        }

        if (statement.Summary.QueryCpuMs is double cpu)
        {
            markdown.AppendLine(CultureInfo.CurrentCulture, $"- CPU: {Format.Milliseconds(cpu)}");
        }

        if (statement.UnfinishedChecks.Count > 0)
        {
            markdown.AppendLine(CultureInfo.CurrentCulture, $"- Could not check for: {string.Join(", ", statement.UnfinishedChecks.Select(c => c.LooksFor))}");
        }

        foreach (PlanFinding finding in statement.Findings)
        {
            markdown.AppendLine();
            markdown.AppendLine(CultureInfo.CurrentCulture, $"### {finding.Title}");
            markdown.AppendLine();
            markdown.AppendLine(CultureInfo.CurrentCulture, $"**{finding.Severity} · {finding.Confidence} confidence · {Format.Percent(finding.ImpactFraction)} impact**");
            markdown.AppendLine();
            markdown.AppendLine(verbosity == ExplanationVerbosity.Terse ? FirstSentence(finding.Why) : finding.Why);

            foreach (Fix fix in finding.Fixes)
            {
                markdown.AppendLine();
                markdown.AppendLine(CultureInfo.CurrentCulture, $"- **{fix.Kind}:** {fix.Summary}");
                if (!string.IsNullOrWhiteSpace(fix.Caveat))
                {
                    markdown.AppendLine(CultureInfo.CurrentCulture, $"  - Caveat: {fix.Caveat}");
                }

                if (!string.IsNullOrWhiteSpace(fix.Snippet))
                {
                    markdown.AppendLine();
                    markdown.AppendLine("```sql");
                    markdown.AppendLine(fix.Snippet.Trim());
                    markdown.AppendLine("```");
                }
            }
        }

        return markdown.ToString().TrimEnd();
    }

    private static string TrimSentence(string value) => value.Trim().TrimEnd('.', '!', '?');

    private static string LowercaseFirst(string value) => string.IsNullOrEmpty(value)
        ? value
        : char.ToLowerInvariant(value[0]) + value[1..];

    internal static string FirstSentence(string value)
    {
        int end = value.IndexOfAny(['.', '!', '?']);
        return end < 0 ? value : value[..(end + 1)];
    }
}
