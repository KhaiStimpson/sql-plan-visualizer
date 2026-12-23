using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace SqlPlanViz.Capture;

/// <summary>
/// Finds the password in a connection string and takes it out or puts it back. What counts as a
/// password is decided by the SQL client's own builder, so every spelling and quoting it accepts
/// is covered.
/// </summary>
public static partial class ConnectionStringPassword
{
    private const string PasswordKeyword = "Password";

    /// <summary>
    /// Splits <paramref name="text"/> into the same text without any password, and the password
    /// (null when it has none). False when the SQL client can't read the string: it may still hold
    /// a password then, but nobody can say where.
    /// </summary>
    public static bool TrySplit(string text, out string withoutPassword, out string? password)
    {
        withoutPassword = string.Empty;
        password = null;
        text ??= string.Empty; // A hand-edited profiles file can say null.
        if (TryParse(text) is not { } builder)
        {
            return false;
        }

        password = string.IsNullOrEmpty(builder.Password) ? null : builder.Password;
        builder.Remove(PasswordKeyword);
        string stripped = WithoutPasswordSettings(text);

        // The user's own text is kept only when the SQL client agrees it says the same thing.
        withoutPassword = TryParse(stripped) is { } check && check.EquivalentTo(builder)
            ? stripped
            : builder.ConnectionString;
        return true;
    }

    /// <summary>
    /// True for a string that signs in with a login and a password but doesn't have the password.
    /// </summary>
    public static bool IsMissing(string text) =>
        TryParse(text) is { } builder
        && !string.IsNullOrEmpty(builder.UserID)
        && string.IsNullOrEmpty(builder.Password)
        && UsesPassword(builder);

    /// <summary>
    /// Adds a password kept apart from the string. One in the string wins, and one the string's
    /// kind of sign-in can't use is left out.
    /// </summary>
    public static void AddTo(SqlConnectionStringBuilder builder, string password)
    {
        if (!string.IsNullOrEmpty(password) && string.IsNullOrEmpty(builder.Password) && UsesPassword(builder))
        {
            builder.Password = password;
        }
    }

    /// <summary>
    /// True when both strings name the same server and login, so a password for one fits the
    /// other. False when either can't be read.
    /// </summary>
    public static bool IsSameLogin(string a, string b) =>
        TryParse(a) is { } first
        && TryParse(b) is { } second
        && string.Equals(first.DataSource.Trim(), second.DataSource.Trim(), StringComparison.OrdinalIgnoreCase)
        && string.Equals(first.UserID.Trim(), second.UserID.Trim(), StringComparison.Ordinal);

    /// <summary>
    /// True when text that isn't known to be a readable connection string has a password setting
    /// in it, such as a connection string pasted into the server field.
    /// </summary>
    public static bool MayBeIn(string text) => PasswordSetting().IsMatch(text);

    /// <summary>
    /// <paramref name="text"/> without the rest of any line that has a password setting in it, for
    /// text too damaged to say where the password ends.
    /// </summary>
    public static string Redact(string text) => PasswordSetting().Replace(text, "(password removed)");

    /// <summary>The string as the SQL client reads it, or null when it can't.</summary>
    private static SqlConnectionStringBuilder? TryParse(string text)
    {
        try
        {
            return new SqlConnectionStringBuilder(text);
        }
        catch (Exception ex) when (IsParseError(ex))
        {
            return null;
        }
    }

    /// <summary>What <see cref="SqlConnectionStringBuilder"/> throws for a string it can't read.</summary>
    internal static bool IsParseError(Exception ex) =>
        ex is ArgumentException or FormatException or KeyNotFoundException or OverflowException or InvalidCastException
        || IsUnsupportedSetting(ex);

    /// <summary>
    /// What it throws for a setting it knows but refuses, such as Network Library or Context
    /// Connection. The message names the setting and never quotes the string.
    /// </summary>
    internal static bool IsUnsupportedSetting(Exception ex) => ex is NotSupportedException or InvalidOperationException;

    private static bool UsesPassword(SqlConnectionStringBuilder builder) =>
        !builder.IntegratedSecurity
#pragma warning disable CS0618 // Deprecated by the SQL client, but still a password sign-in a string can ask for.
        && builder.Authentication is SqlAuthenticationMethod.NotSpecified
            or SqlAuthenticationMethod.SqlPassword
            or SqlAuthenticationMethod.ActiveDirectoryPassword
            or SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
#pragma warning restore CS0618

    private static string WithoutPasswordSettings(string text)
    {
        StringBuilder kept = new(text.Length);
        for (int start = 0; start < text.Length;)
        {
            int end = EndOfSetting(text, start);
            string setting = text[start..end];
            if (TryParse(setting)?.ShouldSerialize(PasswordKeyword) != true)
            {
                kept.Append(setting);
            }

            start = end;
        }

        return kept.ToString();
    }

    /// <summary>
    /// Where the "name=value;" starting at <paramref name="start"/> ends, past its semicolon. A
    /// value that starts with a quote runs to the matching one, and a doubled quote is part of it.
    /// </summary>
    private static int EndOfSetting(string text, int start)
    {
        int at = start;
        while (at < text.Length && (text[at] == ';' || char.IsWhiteSpace(text[at])))
        {
            at++;
        }

        // The name: "==" is an equals sign inside it.
        while (at < text.Length && text[at] != '=')
        {
            at++;
        }

        while (at + 1 < text.Length && text[at + 1] == '=')
        {
            at = text.IndexOf('=', at + 2);
            if (at < 0)
            {
                return text.Length;
            }
        }

        at++;
        while (at < text.Length && char.IsWhiteSpace(text[at]))
        {
            at++;
        }

        if (at < text.Length && text[at] is '"' or '\'')
        {
            char quote = text[at++];
            while (at < text.Length)
            {
                if (text[at++] != quote)
                {
                    continue;
                }

                if (at == text.Length || text[at] != quote)
                {
                    break;
                }

                at++;
            }
        }

        int semicolon = at < text.Length ? text.IndexOf(';', at) : -1;
        return semicolon < 0 ? text.Length : semicolon + 1;
    }

    // "Password =" or "Pwd=", with any white space written plainly or as a JSON escape, and
    // everything after it on that line.
    [GeneratedRegex(@"(?:password|pwd)(?:\s|\\[rnt])*=(?:\s|\\[rnt])*[^\r\n]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordSetting();
}
