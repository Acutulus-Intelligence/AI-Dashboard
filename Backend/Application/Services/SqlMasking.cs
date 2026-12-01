using Domain.Enums;

namespace Application.Services;

/// <summary>
/// Masks SQL string literals, quoted identifiers and comments before keyword
/// checks. Masked characters become spaces so token boundaries are preserved.
/// This keeps validation from being fooled by <c>INTO</c> inside a literal and
/// from rejecting harmless words like <c>DROP</c> in a string.
/// </summary>
public static class SqlMasking
{
    public static string MaskLiteralsAndComments(string sql) =>
        MaskLiteralsAndComments(sql, provider: null);

    public static string MaskLiteralsAndComments(
        string sql,
        DbProvider? provider,
        bool maskAllLineComments = false)
    {
        if (string.IsNullOrEmpty(sql))
            return string.Empty;

        if (provider is not null)
        {
            return MaskLiteralsAndCommentsCore(
                sql,
                provider,
                maskAllLineComments,
                forceBackslashEscapes: null);
        }

        // Without a provider, a backslash before a quote has two possible lexical
        // interpretations. Validation must expose text that is executable in either
        // interpretation, while log redaction must hide text that is sensitive in
        // either interpretation.
        var withBackslashEscapes = MaskLiteralsAndCommentsCore(
            sql,
            provider: null,
            maskAllLineComments,
            forceBackslashEscapes: true);
        var withoutBackslashEscapes = MaskLiteralsAndCommentsCore(
            sql,
            provider: null,
            maskAllLineComments,
            forceBackslashEscapes: false);

        return CombineAmbiguousMasks(
            sql,
            withBackslashEscapes,
            withoutBackslashEscapes,
            forRedaction: maskAllLineComments);
    }

    private static string MaskLiteralsAndCommentsCore(
        string sql,
        DbProvider? provider,
        bool maskAllLineComments,
        bool? forceBackslashEscapes)
    {
        var buffer = new char[sql.Length];
        var i = 0;

        while (i < sql.Length)
        {
            var c = sql[i];

            // Line comment. MySQL only treats "--" as a comment when followed by
            // whitespace; PostgreSQL, SQL Server and SQLite treat every "--" as a
            // comment. The no-provider overload keeps the conservative MySQL rule
            // so it never hides a MySQL expression from validation.
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var isComment =
                    maskAllLineComments
                    || provider is DbProvider.PostgreSql or DbProvider.SqlServer or DbProvider.Sqlite
                    || ((provider is null or DbProvider.MySql)
                        && (i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2])));

                if (isComment)
                {
                    while (i < sql.Length && sql[i] != '\n')
                        buffer[i++] = ' ';
                    continue;
                }
            }

            // MySQL supports "#" line comments. In other dialects "#" is an
            // operator (PostgreSQL) or part of a temp-table name (SQL Server).
            // Log redaction masks it regardless of dialect (over-redaction is safe).
            if (c == '#' && (maskAllLineComments || provider is DbProvider.MySql))
            {
                while (i < sql.Length && sql[i] != '\n')
                    buffer[i++] = ' ';
                continue;
            }

            // Block comment. MySQL executable comments (/*! ... */) are rejected
            // separately by the validator, so masking them here is safe.
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                buffer[i++] = ' ';
                buffer[i++] = ' ';
                while (i < sql.Length)
                {
                    if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                    {
                        buffer[i++] = ' ';
                        buffer[i++] = ' ';
                        break;
                    }

                    buffer[i++] = ' ';
                }

                continue;
            }

            // Ordinary PostgreSQL strings (standard_conforming_strings=on), SQL
            // Server strings and SQLite strings do not use backslash escapes.
            // MySQL strings and PostgreSQL E'...' strings do.
            if (c == '\'')
            {
                var useBackslashEscapes = forceBackslashEscapes ??
                    (provider is DbProvider.MySql
                        || (provider is DbProvider.PostgreSql && IsPostgresEscapeString(sql, i)));

                buffer[i++] = ' ';
                while (i < sql.Length)
                {
                    if (useBackslashEscapes && sql[i] == '\\' && i + 1 < sql.Length)
                    {
                        buffer[i++] = ' ';
                        buffer[i++] = ' ';
                        continue;
                    }

                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            buffer[i++] = ' ';
                            buffer[i++] = ' ';
                            continue;
                        }

                        buffer[i++] = ' ';
                        break;
                    }

                    buffer[i++] = ' ';
                }

                continue;
            }

            if (c == '"')
            {
                MaskDelimited(sql, buffer, ref i, '"');
                continue;
            }

            if (c == '`')
            {
                MaskDelimited(sql, buffer, ref i, '`');
                continue;
            }

            // '[' quotes identifiers in SQL Server and SQLite. PostgreSQL uses it
            // for array subscripts, where masking up to the closing ']' would hide
            // function calls (for example ARRAY[pg_read_file(...)]) from the
            // blocked-function scan. Redaction still masks it so bracketed values
            // never reach logs.
            if (c == '[' && (maskAllLineComments || provider is DbProvider.SqlServer or DbProvider.Sqlite))
            {
                MaskDelimited(sql, buffer, ref i, ']');
                continue;
            }

            // PostgreSQL dollar-quoted string ($$...$$ or $tag$...$tag$).
            if (c == '$' && TryReadDollarTag(sql, i, out var tagEnd, out var tag))
            {
                var close = sql.IndexOf(tag, tagEnd, StringComparison.Ordinal);
                var end = close < 0 ? sql.Length : close + tag.Length;
                while (i < end)
                    buffer[i++] = ' ';
                continue;
            }

            buffer[i] = c;
            i++;
        }

        return new string(buffer);
    }

    private static string CombineAmbiguousMasks(
        string sql,
        string withBackslashEscapes,
        string withoutBackslashEscapes,
        bool forRedaction)
    {
        var buffer = new char[sql.Length];

        for (var i = 0; i < buffer.Length; i++)
        {
            var visibleWithBackslashEscapes = withBackslashEscapes[i] == sql[i];
            var visibleWithoutBackslashEscapes = withoutBackslashEscapes[i] == sql[i];
            var keepCharacter = forRedaction
                ? visibleWithBackslashEscapes && visibleWithoutBackslashEscapes
                : visibleWithBackslashEscapes || visibleWithoutBackslashEscapes;

            buffer[i] = keepCharacter ? sql[i] : ' ';
        }

        return new string(buffer);
    }

    private static bool IsPostgresEscapeString(string sql, int quoteIndex)
    {
        if (quoteIndex == 0 || sql[quoteIndex - 1] is not ('e' or 'E'))
            return false;

        return quoteIndex == 1 || !IsIdentifierCharacter(sql[quoteIndex - 2]);
    }

    private static bool IsIdentifierCharacter(char c) =>
        char.IsLetterOrDigit(c) || c is '_' or '$';

    private static void MaskDelimited(string sql, char[] buffer, ref int i, char close)
    {
        buffer[i++] = ' ';
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (i + 1 < sql.Length && sql[i + 1] == close)
                {
                    buffer[i++] = ' ';
                    buffer[i++] = ' ';
                    continue;
                }

                buffer[i++] = ' ';
                break;
            }

            buffer[i++] = ' ';
        }
    }

    private static bool TryReadDollarTag(string sql, int start, out int tagEnd, out string tag)
    {
        tagEnd = start;
        tag = string.Empty;

        var j = start + 1;
        while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_'))
            j++;

        if (j >= sql.Length || sql[j] != '$')
            return false;

        tag = sql[start..(j + 1)];
        tagEnd = j + 1;
        return true;
    }
}
