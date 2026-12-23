using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace SqlPlanViz.Editing;

/// <summary>
/// Turns typed text into a literal of a SQL Server number type, or says why it can't.
///
/// The digits are never rounded, truncated or passed through a type that can't hold them:
/// <c>double</c> loses digits above 2^53 and <c>System.Decimal</c> stops at 28, where a
/// <c>decimal(38, s)</c> doesn't. A number the type can't hold as typed is an error.
///
/// A full stop is the only decimal separator, whatever the PC's region. <c>1,234</c> is one
/// thing in London and another in Berlin, so a comma is refused rather than guessed at.
/// </summary>
internal static partial class SqlNumber
{
    [GeneratedRegex(@"^(?:(?<sign>[+-])?(?<currency>\$)?|(?<currency>\$)(?<sign>[+-]))(?=\.?[0-9])(?<whole>[0-9]*)(?:\.(?<fraction>[0-9]+))?(?:[eE](?<exponent>[+-]?[0-9]+))?$")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\(\s*(?<first>[0-9]{1,3})\s*(?:,\s*(?<second>[0-9]{1,3})\s*)?\)\s*$")]
    private static partial Regex SizePattern();

    public static LiteralResult Format(string text, string dataType)
    {
        string typed = text.Trim();
        if (typed.Length == 0)
        {
            return LiteralResult.Invalid("Enter a number, or tick NULL.");
        }

        string baseType = SqlLiteral.BaseType(dataType);
        Match match = NumberPattern().Match(typed);

        // A plan writes money as $19.9900 and $-19.9900, so a money box takes the dollar sign.
        if (!match.Success || (match.Groups["currency"].Success && baseType is not ("money" or "smallmoney")))
        {
            return LiteralResult.Invalid(typed.Contains(',')
                ? $"'{typed}' has a comma in it. Use a full stop for decimals and leave out thousands separators, such as 1234.5."
                : $"'{typed}' is not a valid {baseType}. Enter a number, such as 42.");
        }

        Digits number = Digits.From(match);
        return baseType switch
        {
            "tinyint" => Whole(typed, baseType, number, byte.MinValue, byte.MaxValue),
            "smallint" => Whole(typed, baseType, number, short.MinValue, short.MaxValue),
            "int" => Whole(typed, baseType, number, int.MinValue, int.MaxValue),
            "bigint" => Whole(typed, baseType, number, long.MinValue, long.MaxValue),

            // Both are whole ten-thousandths underneath.
            "money" => Fixed(typed, baseType, number, scale: 4, long.MinValue, long.MaxValue),
            "smallmoney" => Fixed(typed, baseType, number, scale: 4, int.MinValue, int.MaxValue),
            "decimal" or "numeric" => Decimal(typed, dataType.Trim(), number),
            _ => Approximate(typed, dataType.Trim(), baseType, number),
        };
    }

    private static LiteralResult Whole(string typed, string type, Digits number, BigInteger min, BigInteger max)
    {
        if (number.Decimals > 0)
        {
            return LiteralResult.Invalid($"'{typed}' has decimals. {type} takes whole numbers only.");
        }

        return number.TryScale(0, out BigInteger value) && value >= min && value <= max
            ? LiteralResult.Ok(number.ToLiteral())
            : LiteralResult.Invalid($"'{typed}' is out of range. {type} takes {min} to {max}.");
    }

    private static LiteralResult Fixed(string typed, string type, Digits number, int scale, long min, long max)
    {
        if (number.Decimals > scale)
        {
            return TooManyDecimals(typed, type, scale);
        }

        return number.TryScale(scale, out BigInteger value) && value >= min && value <= max
            ? LiteralResult.Ok(number.ToLiteral())
            : LiteralResult.Invalid(string.Create(
                CultureInfo.InvariantCulture,
                $"'{typed}' is out of range. {type} takes {min / 10000m} to {max / 10000m}."));
    }

    private static LiteralResult Decimal(string typed, string type, Digits number)
    {
        // SQL Server's defaults for a bare decimal, which are what the DECLARE would get.
        (int precision, int scale) = (18, 0);
        if (type.Contains('('))
        {
            Match size = SizePattern().Match(type);
            if (!size.Success
                || (precision = Size(size, "first")) is < 1 or > 38
                || (scale = Size(size, "second")) > precision)
            {
                return UnusableType(type, "decimal(18, 2)");
            }
        }

        if (number.Decimals > scale)
        {
            return TooManyDecimals(typed, type, scale);
        }

        return number.WholeDigits <= precision - scale
            ? LiteralResult.Ok(number.ToLiteral())
            : LiteralResult.Invalid(
                $"'{typed}' is out of range. {type} takes up to {precision - scale} digits before the decimal point.");
    }

    /// <summary>
    /// float and real. Neither holds most decimals exactly, so the test is whether the stored
    /// number still reads back as every digit typed.
    /// </summary>
    private static LiteralResult Approximate(string typed, string type, string baseType, Digits number)
    {
        int bits = baseType == "real" ? 24 : 53;
        if (baseType == "float" && type.Contains('('))
        {
            Match size = SizePattern().Match(type);
            if (!size.Success || size.Groups["second"].Success || (bits = Size(size, "first")) is < 1 or > 53)
            {
                return UnusableType(type, "float");
            }
        }

        if (number.IsZero)
        {
            return LiteralResult.Ok("0E0");
        }

        bool single = bits <= 24;
        string text = number.ToScientific();
        double value = single
            ? float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

        // SQL Server has no infinities and none of the denormal numbers below these limits.
        if (double.IsInfinity(value) || Math.Abs(value) < (single ? 1.17549435E-38f : 2.2250738585072014E-308))
        {
            return LiteralResult.Invalid(single
                ? $"'{typed}' is out of range. {type} takes 0, and sizes from 1.18E-38 to 3.4E+38."
                : $"'{typed}' is out of range. {type} takes 0, and sizes from 2.23E-308 to 1.79E+308.");
        }

        if (!number.IsWrittenAs(value))
        {
            string nearest = single
                ? ((float)value).ToString("R", CultureInfo.InvariantCulture)
                : value.ToString("R", CultureInfo.InvariantCulture);
            return LiteralResult.Invalid(
                $"'{typed}' has more digits than {type} can hold. The nearest it can hold is {nearest}.");
        }

        // The exponent is what makes a T-SQL literal a float; without one it is a decimal. All 17
        // digits, one before the point: SQL Server reads some shorter spellings as the float next door.
        return LiteralResult.Ok(value.ToString("E16", CultureInfo.InvariantCulture));
    }

    private static int Size(Match match, string group) =>
        match.Groups[group].Success ? int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 0;

    private static LiteralResult TooManyDecimals(string typed, string type, int scale) => LiteralResult.Invalid(
        scale == 0
            ? $"'{typed}' has decimals. {type} takes whole numbers only."
            : $"'{typed}' has too many decimals. {type} keeps {scale}.");

    private static LiteralResult UnusableType(string type, string example) =>
        LiteralResult.Invalid($"'{type}' is not a complete type. Use a type such as {example}.");

    /// <summary>
    /// A number as its significant digits and where the decimal point goes: 0.<c>Significant</c>
    /// times ten to the <c>Point</c>. Zero has no digits.
    /// </summary>
    private readonly record struct Digits(bool Negative, string Significant, BigInteger Point)
    {
        public bool IsZero => Significant.Length == 0;

        public BigInteger WholeDigits => BigInteger.Max(Point, 0);

        public BigInteger Decimals => BigInteger.Max(Significant.Length - Point, 0);

        public static Digits From(Match match)
        {
            string whole = match.Groups["whole"].Value;
            string all = whole + match.Groups["fraction"].Value;
            string significant = all.TrimStart('0');
            BigInteger point = whole.Length - (all.Length - significant.Length)
                        + (match.Groups["exponent"].Success
                            ? BigInteger.Parse(match.Groups["exponent"].Value, CultureInfo.InvariantCulture)
                            : BigInteger.Zero);
            significant = significant.TrimEnd('0');

            return significant.Length == 0
                ? new Digits(false, string.Empty, 0)
                : new Digits(match.Groups["sign"].Value == "-", significant, point);
        }

        /// <summary>The number times ten to the <paramref name="scale"/>. False when it is far too big for any type.</summary>
        public bool TryScale(int scale, out BigInteger value)
        {
            value = BigInteger.Zero;
            if (IsZero)
            {
                return true;
            }

            if (Point > 38)
            {
                return false;
            }

            value = BigInteger.Parse(Significant, CultureInfo.InvariantCulture)
                    * BigInteger.Pow(10, (int)Point + scale - Significant.Length);
            value = Negative ? -value : value;
            return true;
        }

        /// <summary>Plain digits, with no exponent. Only for a number already known to fit its type.</summary>
        public string ToLiteral()
        {
            if (IsZero)
            {
                return "0";
            }

            int point = (int)Point;
            string text = point <= 0
                ? "0." + new string('0', -point) + Significant
                : Significant.Length <= point
                    ? Significant.PadRight(point, '0')
                    : Significant[..point] + "." + Significant[point..];
            return Negative ? "-" + text : text;
        }

        public string ToScientific() => $"{(Negative ? "-" : string.Empty)}0.{Significant}E{Point}";

        /// <summary>True when <paramref name="value"/>, written to as many digits as were typed, has the same ones.</summary>
        public bool IsWrittenAs(double value)
        {
            string written = value.ToString("E" + (Significant.Length - 1), CultureInfo.InvariantCulture);
            int exponent = written.IndexOf('E');
            return written[..exponent].Replace("-", string.Empty).Replace(".", string.Empty) == Significant
                   && int.Parse(written.AsSpan(exponent + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) + 1 == Point;
        }
    }
}
