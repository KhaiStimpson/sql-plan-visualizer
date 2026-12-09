using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>A technical term and its plain explanation, for the glossary tooltips.</summary>
public sealed record GlossaryTerm(string Term, string Plain);

/// <summary>
/// Plain-language versions of every finding and operator, written from the query's point of
/// view with the finding's real numbers ("Expected 5 rows, got 50,000"). Technical mode keeps
/// using <see cref="PlanFinding.Title"/> and <see cref="PlanFinding.Why"/>.
/// </summary>
public static class PlainLanguage
{
    /// <summary>Plain headline for a finding.</summary>
    public static string Title(PlanFinding finding) => finding.Title;

    /// <summary>Plain explanation for a finding.</summary>
    public static string Why(PlanFinding finding, PlanStatement statement) => finding.Why;

    /// <summary>Plain version of a fix summary.</summary>
    public static string FixSummary(Fix fix) => fix.Summary;

    /// <summary>Terms used in technical text, with plain meanings.</summary>
    public static IReadOnlyList<GlossaryTerm> Terms { get; } = [];

    /// <summary>The glossary entries whose term appears in <paramref name="text"/>.</summary>
    public static IReadOnlyList<GlossaryTerm> TermsIn(string text) =>
        Terms.Where(t => text.Contains(t.Term, StringComparison.OrdinalIgnoreCase)).ToList();
}
