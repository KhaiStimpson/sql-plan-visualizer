using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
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
public sealed record SqlRewrite(SqlEdit Edit, string Kind, string Column, string Before, string After, string PlainReason)
{
    /// <summary>
    /// True for rewrites that turn an equality on a function into a range on the bare column
    /// (YEAR, DATEPART, CAST/CONVERT to date) — the column then belongs in an index key after
    /// the equality columns, which is how <see cref="FixPlanner"/> shapes its index. Every range
    /// rewrite today is a date filter, which is how the planner words it.
    /// </summary>
    public bool IsRange => Kind is SqlRewriter.YearKind or SqlRewriter.DatePartKind or SqlRewriter.CastDateKind or SqlRewriter.ConvertDateKind;
}

/// <summary>
/// Finds non-sargable predicates in SQL text with the ScriptDom AST and proposes exact,
/// semantics-preserving rewrites. Returns nothing when the text does not parse.
///
/// Only comparisons in WHERE, JOIN … ON and HAVING are considered, because only there does a
/// predicate decide which rows an index has to find. Every span comes from the fragment's own
/// <c>StartOffset</c>/<c>FragmentLength</c> over the original text and every column is copied
/// verbatim, so applying an edit never disturbs the user's spelling, aliases or brackets.
/// A rewrite is only proposed when it returns exactly the same rows — when that depends on
/// something the text can't tell us (a variable's type, a NOT above an ISNULL), it is skipped.
/// </summary>
public static class SqlRewriter
{
    internal const string YearKind = "YEAR() wrapping a column";
    internal const string DatePartKind = "DATEPART(year) wrapping a column";
    internal const string CastDateKind = "CAST() to date wrapping a column";
    internal const string ConvertDateKind = "CONVERT() to date wrapping a column";
    internal const string LeftKind = "LEFT() wrapping a column";
    internal const string IsNullKind = "ISNULL() wrapping a column";

    private static readonly Regex PureDateLiteral = new(@"^\d{4}-?\d{2}-?\d{2}$", RegexOptions.CultureInvariant);

    public static IReadOnlyList<SqlRewrite> FindSargableRewrites(string sql, SqlParserVersion? parserVersion = null)
    {
        TSqlFragment? fragment = TSqlParserFactory.TryParse(sql, out _, parserVersion);
        if (fragment is null)
        {
            return [];
        }

        DeclaredTypeVisitor declared = new();
        fragment.Accept(declared);

        PredicateFinder finder = new(sql, declared.Types);
        fragment.Accept(finder);

        // Comparisons never nest inside one another in the shapes matched here, but an edit
        // list that overlaps would corrupt the text, so it is enforced rather than assumed.
        List<SqlRewrite> result = new();
        int end = -1;
        foreach (SqlRewrite? rewrite in finder.Rewrites.OrderBy(r => r.Edit.Start))
        {
            if (rewrite.Edit.Start < end)
            {
                continue;
            }

            result.Add(rewrite);
            end = rewrite.Edit.Start + rewrite.Edit.Length;
        }

        return result;
    }

    /// <summary>Where a comparison sits in its boolean tree, which decides parentheses and whether NULL handling matters.</summary>
    private readonly record struct Context(bool DirectlyUnderOrOrNot, bool UnderNot);

    /// <summary>
    /// Collects DECLAREd variable and procedure parameter types, so a CAST(col AS date) = @d
    /// rewrite can be refused when @d is a datetime (the original then matches only midnight,
    /// the range would match the whole day).
    /// </summary>
    private sealed class DeclaredTypeVisitor : TSqlFragmentVisitor
    {
        public Dictionary<string, DataTypeReference> Types { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(DeclareVariableElement node)
        {
            if (node.VariableName?.Value is string name && node.DataType is not null)
            {
                Types[name] = node.DataType;
            }
        }
    }

    private sealed class PredicateFinder(string sql, IReadOnlyDictionary<string, DataTypeReference> declaredTypes) : TSqlFragmentVisitor
    {
        public List<SqlRewrite> Rewrites { get; } = [];

        // Visit (not ExplicitVisit) lets the base visitor keep descending, so a subquery's own
        // WHERE is reached as a separate clause; WalkBoolean below never crosses into one.
        public override void Visit(WhereClause node) => WalkBoolean(node.SearchCondition, new Context(false, false));

        public override void Visit(HavingClause node) => WalkBoolean(node.SearchCondition, new Context(false, false));

        public override void Visit(QualifiedJoin node) => WalkBoolean(node.SearchCondition, new Context(false, false));

        private void WalkBoolean(BooleanExpression? expression, Context context)
        {
            switch (expression)
            {
                case BooleanBinaryExpression binary:
                    bool isOr = binary.BinaryExpressionType == BooleanBinaryExpressionType.Or;
                    WalkBoolean(binary.FirstExpression, context with { DirectlyUnderOrOrNot = isOr });
                    WalkBoolean(binary.SecondExpression, context with { DirectlyUnderOrOrNot = isOr });
                    break;
                case BooleanParenthesisExpression parenthesis:
                    WalkBoolean(parenthesis.Expression, context with { DirectlyUnderOrOrNot = false });
                    break;
                case BooleanNotExpression not:
                    WalkBoolean(not.Expression, new Context(true, true));
                    break;
                case BooleanComparisonExpression comparison when comparison.ComparisonType == BooleanComparisonType.Equals:
                    if (TryRewrite(comparison, context) is { } rewrite)
                    {
                        Rewrites.Add(rewrite);
                    }

                    break;
            }
        }

        private SqlRewrite? TryRewrite(BooleanComparisonExpression comparison, Context context)
        {
            // Either operand order: YEAR(col) = 2024 and 2024 = YEAR(col) are the same predicate.
            return TryRewrite(comparison, comparison.FirstExpression, comparison.SecondExpression, context)
                   ?? TryRewrite(comparison, comparison.SecondExpression, comparison.FirstExpression, context);
        }

        private SqlRewrite? TryRewrite(
            BooleanComparisonExpression comparison, ScalarExpression wrapped, ScalarExpression value, Context context)
        {
            switch (Unparen(wrapped))
            {
                case FunctionCall { CallTarget: null } call when Is(call, "YEAR") && call.Parameters.Count == 1
                                                                && Unparen(call.Parameters[0]) is ColumnReferenceExpression column:
                    return YearRange(comparison, column, value, context, YearKind, "YEAR()");

                case FunctionCall { CallTarget: null } call when Is(call, "DATEPART") && call.Parameters.Count == 2
                                                                && IsYearDatePart(call.Parameters[0])
                                                                && Unparen(call.Parameters[1]) is ColumnReferenceExpression column:
                    return YearRange(comparison, column, value, context, DatePartKind, "DATEPART()");

                case CastCall { Parameter: var parameter } cast when IsDate(cast.DataType)
                                                                    && Unparen(parameter) is ColumnReferenceExpression column:
                    return DayRange(comparison, column, value, context, CastDateKind);

                case ConvertCall { Style: null, Parameter: var parameter } convert when IsDate(convert.DataType)
                                                                                       && Unparen(parameter) is ColumnReferenceExpression column:
                    return DayRange(comparison, column, value, context, ConvertDateKind);

                // LEFT is a keyword (LEFT JOIN), so ScriptDom gives it its own node type.
                case LeftFunctionCall { Parameters.Count: 2 } call when Unparen(call.Parameters[0]) is ColumnReferenceExpression column
                                                                        && Unparen(call.Parameters[1]) is IntegerLiteral length:
                    return LeftPrefix(comparison, column, length, value);

                case FunctionCall { CallTarget: null } call when Is(call, "ISNULL") && call.Parameters.Count == 2
                                                                && Unparen(call.Parameters[0]) is ColumnReferenceExpression column:
                    return IsNullEquality(comparison, column, call.Parameters[1], value, context);

                default:
                    return null;
            }
        }

        /// <summary>YEAR(col) = 2024 → col &gt;= '2024-01-01' AND col &lt; '2025-01-01'; YEAR(col) = @y → DATEFROMPARTS bounds.</summary>
        private SqlRewrite? YearRange(
            BooleanComparisonExpression comparison, ColumnReferenceExpression column, ScalarExpression value,
            Context context, string kind, string function)
        {
            string col = Text(column);
            string lower;
            string upper;

            switch (Unparen(value))
            {
                case IntegerLiteral literal when int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year)
                                                 && year is >= 1 and <= 9998:
                    lower = $"'{year:D4}-01-01'";
                    upper = $"'{year + 1:D4}-01-01'";
                    break;
                case VariableReference or GlobalVariableExpression:
                    string parameter = Text(value);
                    lower = $"DATEFROMPARTS({parameter}, 1, 1)";
                    upper = $"DATEFROMPARTS({parameter} + 1, 1, 1)";
                    break;
                default:
                    return null;
            }

            string after = Wrap($"{col} >= {lower} AND {col} < {upper}", context);
            return Build(comparison, kind, col, after,
                $"Wrapping a column in {function} hides it from the index; a date range returns the same rows and lets the index find them directly.");
        }

        /// <summary>CAST(col AS date) = X → col &gt;= X AND col &lt; DATEADD(day, 1, X).</summary>
        private SqlRewrite? DayRange(
            BooleanComparisonExpression comparison, ColumnReferenceExpression column, ScalarExpression value,
            Context context, string kind)
        {
            // The comparison is only a whole-day match when X is itself a date: a datetime X
            // with a time part matches nothing in the original but a whole day in the range.
            switch (Unparen(value))
            {
                case StringLiteral literal when PureDateLiteral.IsMatch(literal.Value):
                    break;
                case VariableReference variable when !declaredTypes.TryGetValue(variable.Name, out DataTypeReference? type) || IsDate(type):
                    break;
                default:
                    return null;
            }

            string col = Text(column);
            string x = Text(value);
            string after = Wrap($"{col} >= {x} AND {col} < DATEADD(day, 1, {x})", context);
            return Build(comparison, kind, col, after,
                "Converting the column to a date hides it from the index; a one-day range returns the same rows and lets the index find them directly.");
        }

        /// <summary>LEFT(col, 3) = 'abc' → col LIKE 'abc%'.</summary>
        private SqlRewrite? LeftPrefix(
            BooleanComparisonExpression comparison, ColumnReferenceExpression column, IntegerLiteral length, ScalarExpression value)
        {
            if (Unparen(value) is not StringLiteral literal
                || !int.TryParse(length.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                || n <= 0
                || literal.Value.Length != n
                || literal.Value.IndexOfAny(['%', '_', '[']) >= 0
                // '=' pads trailing spaces, LIKE does not, so a trailing space changes the match.
                || literal.Value.EndsWith(' '))
            {
                return null;
            }

            string literalText = Text(literal);
            if (!literalText.EndsWith('\''))
            {
                return null;
            }

            string col = Text(column);
            string after = $"{col} LIKE {literalText[..^1]}%'";
            return Build(comparison, LeftKind, col, after,
                "Cutting the column with LEFT() hides it from the index; LIKE with a trailing % matches the same rows and can still use the index.");
        }

        /// <summary>ISNULL(col, a) = b, a ≠ b → col = b: a NULL column becomes a, which can never equal b.</summary>
        private SqlRewrite? IsNullEquality(
            BooleanComparisonExpression comparison, ColumnReferenceExpression column, ScalarExpression fallback,
            ScalarExpression value, Context context)
        {
            // FALSE and UNKNOWN only differ under NOT: NOT (ISNULL(col,0) = 5) is true for a NULL
            // col, NOT (col = 5) is unknown. Anywhere else they filter identically.
            if (context.UnderNot || !LiteralsDiffer(Unparen(fallback), Unparen(value)))
            {
                return null;
            }

            string col = Text(column);
            string after = $"{col} = {Text(value)}";
            return Build(comparison, IsNullKind, col, after,
                "Wrapping the column in ISNULL() hides it from the index; the fallback value can never match, so comparing the column directly returns the same rows.");
        }

        private SqlRewrite Build(BooleanComparisonExpression comparison, string kind, string column, string after, string reason)
        {
            string before = Text(comparison);
            return new SqlRewrite(
                new SqlEdit(comparison.StartOffset, comparison.FragmentLength, after),
                kind, column, before, after, reason);
        }

        private string Text(TSqlFragment fragment) => sql.Substring(fragment.StartOffset, fragment.FragmentLength);

        /// <summary>A replacement with its own AND must keep its meaning under OR/NOT.</summary>
        private static string Wrap(string replacement, Context context) =>
            context.DirectlyUnderOrOrNot ? $"({replacement})" : replacement;

        private static bool Is(FunctionCall call, string name) =>
            string.Equals(call.FunctionName?.Value, name, StringComparison.OrdinalIgnoreCase);

        /// <summary>DATEPART's first argument parses as an identifier literal (older parsers: a bare column name).</summary>
        private static bool IsYearDatePart(ScalarExpression part)
        {
            string? name = Unparen(part) switch
            {
                IdentifierLiteral literal => literal.Value,
                ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [var identifier] } => identifier.Value,
                _ => null,
            };

            return name?.ToUpperInvariant() is "YEAR" or "YY" or "YYYY";
        }

        private static bool IsDate(DataTypeReference? type) =>
            type is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Date };

        private static ScalarExpression Unparen(ScalarExpression expression)
        {
            while (expression is ParenthesisExpression parenthesis)
            {
                expression = parenthesis.Expression;
            }

            return expression;
        }

        /// <summary>
        /// Two literals of the same kind that can never compare equal. Strings are compared
        /// case-insensitively and without trailing spaces, so a case-insensitive collation can't
        /// make 'A' and 'a' collide.
        /// </summary>
        private static bool LiteralsDiffer(ScalarExpression a, ScalarExpression b)
        {
            switch (a, b)
            {
                case (StringLiteral x, StringLiteral y):
                    return !string.Equals(x.Value.TrimEnd(' '), y.Value.TrimEnd(' '), StringComparison.OrdinalIgnoreCase);
                case (IntegerLiteral or NumericLiteral, IntegerLiteral or NumericLiteral):
                    return decimal.TryParse(((Literal)a).Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal m)
                           && decimal.TryParse(((Literal)b).Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal n)
                           && m != n;
                default:
                    return false;
            }
        }
    }
}
