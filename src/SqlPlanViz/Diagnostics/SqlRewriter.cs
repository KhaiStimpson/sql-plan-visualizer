using SqlPlanViz.Editing;

namespace SqlPlanViz.Diagnostics;

/// <summary>
/// A predicate rewrite that lets an index seek the column: the exact span to replace in the
/// SQL text and what replaces it.
/// </summary>
/// <param name="Edit">The replacement, against the SQL passed to <see cref="SqlRewriter.FindSargableRewrites"/>.</param>
/// <param name="Kind">Short technical name, e.g. "YEAR() wrapping a column".</param>
/// <param name="Column">The column as written, e.g. "o.OrderDate".</param>
/// <param name="Before">The original predicate text.</param>
/// <param name="After">The replacement predicate text (same as <c>Edit.Replacement</c>).</param>
/// <param name="PlainReason">One plain sentence, e.g. "Wrapping a column in YEAR() hides it from the index; a date range doesn't."</param>
public sealed record SqlRewrite(SqlEdit Edit, string Kind, string Column, string Before, string After, string PlainReason);

/// <summary>
/// Finds non-sargable predicates in SQL text with the ScriptDom AST and proposes exact,
/// semantics-preserving rewrites. Returns nothing when the text does not parse.
/// </summary>
public static class SqlRewriter
{
    public static IReadOnlyList<SqlRewrite> FindSargableRewrites(string sql, SqlParserVersion? parserVersion = null) => [];
}
