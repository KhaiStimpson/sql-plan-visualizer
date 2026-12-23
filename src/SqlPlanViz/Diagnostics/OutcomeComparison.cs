using System.Globalization;
using System.Text.RegularExpressions;
using SqlPlanViz.Common;
using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

public enum OutcomeDirection
{
    Better,
    Worse,
    Same,
}

/// <summary>One before/after figure on the result card: "Time 4.21 s → 0.03 s, 140× faster".</summary>
public sealed record OutcomeMetric(string Label, string Before, string After, string Change, OutcomeDirection Direction);

/// <summary>
/// The result card shown after a change is applied and re-planned: time (or cost), rows read,
/// spills and findings, measured only when both plans carry runtime stats.
///
/// The card never mixes an actual number with an estimated one in the same row: when either
/// side is estimated-only, every row falls back to estimates for both, and figures that only
/// exist at run time (spills, memory used) are left off rather than shown as "None".
/// </summary>
public sealed record OutcomeComparison
{
    /// <summary>Changes smaller than this fraction read as "no change" — plan noise, not progress.</summary>
    private const double SameThreshold = 0.02;

    /// <summary>True only when both plans are actual plans.</summary>
    public required bool IsMeasured { get; init; }

    /// <summary>Plain verdict, e.g. "140× faster, measured." or "Estimated cost went up 12%."</summary>
    public required string Verdict { get; init; }

    public required OutcomeDirection Direction { get; init; }

    public IReadOnlyList<OutcomeMetric> Metrics { get; init; } = [];

    public static OutcomeComparison? Compare(PlanStatement? before, PlanStatement? after)
    {
        if (before is null || after is null)
        {
            return null;
        }

        bool measured = before.HasRuntimeStats && after.HasRuntimeStats;
        List<OutcomeMetric> metrics = new();

        // Time, or estimated cost when either side has no clock.
        double? beforeMs = measured ? PlainLanguage.Elapsed(before) : null;
        double? afterMs = measured ? PlainLanguage.Elapsed(after) : null;
        bool isTime = beforeMs is not null && afterMs is not null;
        double primaryBefore, primaryAfter;
        OutcomeMetric primary;
        if (isTime)
        {
            primaryBefore = beforeMs!.Value;
            primaryAfter = afterMs!.Value;
            (string change, OutcomeDirection direction) = LowerIsBetter(primaryBefore, primaryAfter, "faster", "slower");
            primary = new OutcomeMetric("Time", Format.Milliseconds(primaryBefore), Format.Milliseconds(primaryAfter), change, direction);
        }
        else
        {
            primaryBefore = Cost(before);
            primaryAfter = Cost(after);
            (string change, OutcomeDirection direction) = LowerIsBetter(primaryBefore, primaryAfter, null, null);
            primary = new OutcomeMetric("Estimated cost", Format.Cost(primaryBefore) + " units", Format.Cost(primaryAfter) + " units", change, direction);
        }

        metrics.Add(primary);

        // Rows read by the operators that touch tables and indexes.
        {
            double b = RowsRead(before, measured);
            double a = RowsRead(after, measured);
            (string change, OutcomeDirection direction) = LowerIsBetter(b, a, "fewer", "more");
            metrics.Add(new OutcomeMetric(measured ? "Rows read" : "Rows read (estimated)", Format.Rows(b), Format.Rows(a), change, direction));
        }

        if (measured)
        {
            (int bCount, double bPages) = Spills(before);
            (int aCount, double aPages) = Spills(after);
            (string change, OutcomeDirection direction) = Counted(bCount, aCount);
            metrics.Add(new OutcomeMetric("Disk spills", SpillText(bCount, bPages), SpillText(aCount, aPages), change, direction));
        }

        // A check that failed on either plan makes the counts say nothing about the change.
        bool fullyChecked = before.UnfinishedChecks.Count == 0 && after.UnfinishedChecks.Count == 0;
        int beforeFindings = fullyChecked ? before.Findings.Count : 0;
        int afterFindings = fullyChecked ? after.Findings.Count : 0;
        (string Change, OutcomeDirection Direction) findings = Counted(beforeFindings, afterFindings);
        if (fullyChecked)
        {
            metrics.Add(new OutcomeMetric("Findings", beforeFindings.ToString(CultureInfo.CurrentCulture),
                afterFindings.ToString(CultureInfo.CurrentCulture), findings.Change, findings.Direction));
        }

        if (measured && MemoryUsed(before) is double bMem && MemoryUsed(after) is double aMem)
        {
            (string change, OutcomeDirection direction) = LowerIsBetter(bMem, aMem, "less", "more");
            metrics.Add(new OutcomeMetric("Memory", PlainLanguage.Memory(bMem), PlainLanguage.Memory(aMem), change, direction));
        }

        OutcomeDirection overall = primary.Direction != OutcomeDirection.Same ? primary.Direction : findings.Direction;

        return new OutcomeComparison
        {
            IsMeasured = measured,
            Direction = overall,
            Metrics = metrics,
            Verdict = BuildVerdict(measured, isTime, primary, primaryBefore, primaryAfter, beforeFindings, afterFindings, overall),
        };
    }

    private static string BuildVerdict(
        bool measured, bool isTime, OutcomeMetric primary, double before, double after,
        int beforeFindings, int afterFindings, OutcomeDirection overall)
    {
        string findingsClause = afterFindings == 0 && beforeFindings > 0
            ? beforeFindings == 1 ? ", and the finding cleared" : $", and all {beforeFindings} findings cleared"
            : afterFindings < beforeFindings
                ? $", and {beforeFindings - afterFindings} of {beforeFindings} findings cleared"
                : string.Empty;

        string what = isTime ? "time" : measured ? "estimated cost" : "cost";
        double pct = before > 0 ? Math.Abs(after - before) / before : 0;

        if (overall == OutcomeDirection.Worse)
        {
            string worse = primary.Direction == OutcomeDirection.Worse
                ? isTime && before > 0 && after / before >= 2
                    ? $"{Format.Factor(after / before)} slower, measured"
                    : $"{(isTime ? "measured time" : "estimated cost")} up {PercentText(pct)}"
                : $"{afterFindings - beforeFindings} more finding{(afterFindings - beforeFindings == 1 ? string.Empty : "s")}";
            return $"Worse: {worse}. Revert to go back.";
        }

        string prefix = measured ? "Measured" : "Estimated";
        string suffix = measured ? string.Empty : " Run it for real to measure.";

        if (primary.Direction == OutcomeDirection.Same)
        {
            string tail = overall == OutcomeDirection.Better ? findingsClause : string.Empty;
            return $"{prefix}: no real change in {what}{tail}.{suffix}";
        }

        string gain = isTime
            ? after > 0 && before / after >= 2 ? $"{Format.Factor(before / after)} faster" : $"{PercentText(pct)} faster"
            : $"{what} down {PercentText(pct)}";
        return $"{prefix}: {gain}{findingsClause}.{suffix}";
    }

    /// <summary>
    /// Change text for a figure where less is better. Big wins read as a multiple ("140×
    /// faster") because "−99%" hides the difference between 10× and 1,000×.
    /// </summary>
    private static (string Change, OutcomeDirection Direction) LowerIsBetter(double before, double after, string? betterWord, string? worseWord)
    {
        if (Math.Abs(after - before) <= Math.Max(Math.Abs(before), Math.Abs(after)) * SameThreshold)
        {
            return ("no change", OutcomeDirection.Same);
        }

        if (after < before)
        {
            if (after <= 0)
            {
                return ("fixed", OutcomeDirection.Better);
            }

            double ratio = before / after;
            return betterWord is not null && ratio >= 2
                ? ($"{Format.Factor(ratio)} {betterWord}", OutcomeDirection.Better)
                : ($"−{PercentText((before - after) / before)}", OutcomeDirection.Better);
        }

        if (before > 0 && worseWord is not null && after / before >= 2)
        {
            return ($"{Format.Factor(after / before)} {worseWord}", OutcomeDirection.Worse);
        }

        return before > 0
            ? ($"+{PercentText((after - before) / before)}", OutcomeDirection.Worse)
            : ("new", OutcomeDirection.Worse);
    }

    /// <summary>Counts of discrete problems: going to zero is "fixed", appearing from zero is "new".</summary>
    private static (string Change, OutcomeDirection Direction) Counted(int before, int after) =>
        (before, after) switch
        {
            _ when before == after => ("no change", OutcomeDirection.Same),
            ( > 0, 0) => ("fixed", OutcomeDirection.Better),
            (0, > 0) => ("new", OutcomeDirection.Worse),
            _ when after < before => ($"{before - after} fewer", OutcomeDirection.Better),
            _ => ($"{after - before} more", OutcomeDirection.Worse),
        };

    private static string PercentText(double fraction) =>
        (fraction * 100).ToString(fraction >= 0.1 ? "0" : "0.#", CultureInfo.CurrentCulture) + "%";

    private static double Cost(PlanStatement statement) =>
        statement.Summary.TotalSubtreeCost > 0 ? statement.Summary.TotalSubtreeCost : statement.Root.EstimatedSubtreeCost;

    internal static bool IsDataAccess(PlanNode node) =>
        node.PhysicalOp != "Constant Scan"
        && (node.PhysicalOp.Contains("Seek", StringComparison.OrdinalIgnoreCase)
            || node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase)
            || node.PhysicalOp.Contains("Lookup", StringComparison.OrdinalIgnoreCase));

    private static double RowsRead(PlanStatement statement, bool measured) =>
        statement.AllNodes
            .Where(IsDataAccess)
            .Sum(n => measured ? n.ActualRows ?? 0 : n.EstimatedRowsTotal);

    private static (int Count, double Pages) Spills(PlanStatement statement)
    {
        int count = 0;
        double pages = 0;
        foreach ((PlanNode _, PlanWarning warning) in statement.AllWarnings)
        {
            if (!PlainLanguage.IsSpill(warning))
            {
                continue;
            }

            count++;
            Match writes = Regex.Match(warning.Detail ?? string.Empty, @"([\d.]+) writes to tempdb");
            if (writes.Success)
            {
                pages += double.Parse(writes.Groups[1].Value, CultureInfo.InvariantCulture);
            }
        }

        return (count, pages);
    }

    private static string SpillText(int count, double pages)
    {
        if (count == 0)
        {
            return "None";
        }

        string text = count == 1 ? "1 spill" : $"{count} spills";
        return pages > 0 ? $"{text} ({Format.Rows(pages)} pages)" : text;
    }

    private static double? MemoryUsed(PlanStatement statement) =>
        (statement.Root.MemoryGrant ?? statement.Summary.MemoryGrant)?.MaxUsedMemoryKb;
}
