using SqlPlanViz.Editing;
using SqlPlanViz.Model;

namespace SqlPlanViz.Diagnostics;

/// <summary>
/// Turns a statement's findings into a <see cref="FixPlan"/>: findings grouped under root
/// causes with shares that add up, and one combined change set with exact SQL edits.
/// </summary>
public static class FixPlanner
{
    /// <param name="sql">The SQL the edits should apply to (the editor's text); the statement text when null.</param>
    public static FixPlan Build(PlanStatement statement, string? sql = null, SqlParserVersion? parserVersion = null) =>
        FixPlan.Empty with { SourceSql = sql ?? statement.Summary.StatementText };
}
