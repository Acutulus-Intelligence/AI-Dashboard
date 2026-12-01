using Application.Services;
using Domain.Enums;
using FluentAssertions;

namespace Application.Tests;

public sealed class SqlMaskingTests
{
    [Fact]
    public void Postgres_array_subscripts_are_not_masked()
    {
        var masked = SqlMasking.MaskLiteralsAndComments(
            "SELECT ARRAY[pg_read_file('/etc/passwd')]",
            DbProvider.PostgreSql);

        // The blocked-function scan must still see the call; otherwise a chart
        // could hide pg_read_file/pg_terminate_backend inside an array subscript.
        masked.Should().Contain("pg_read_file");
    }

    [Fact]
    public void Sql_server_bracket_identifiers_stay_masked()
    {
        var masked = SqlMasking.MaskLiteralsAndComments(
            "SELECT [into] FROM orders",
            DbProvider.SqlServer);

        masked.Should().NotContain("into");
    }

    [Fact]
    public void Redaction_still_masks_bracketed_values()
    {
        var masked = SqlMasking.MaskLiteralsAndComments(
            "SELECT [customer secret] FROM orders",
            provider: null,
            maskAllLineComments: true);

        masked.Should().NotContain("customer secret");
    }

    [Theory]
    [InlineData(DbProvider.PostgreSql)]
    [InlineData(DbProvider.SqlServer)]
    [InlineData(DbProvider.Sqlite)]
    public void Ordinary_strings_do_not_treat_backslash_as_an_escape(DbProvider provider)
    {
        var masked = SqlMasking.MaskLiteralsAndComments(
            "SELECT '\\' AS note, pg_read_file('/etc/passwd')",
            provider);

        masked.Should().Contain("pg_read_file");
    }

    [Theory]
    [InlineData(DbProvider.MySql, "SELECT 'It\\'s INTO' AS note, load_file('/tmp/x')", "load_file")]
    [InlineData(DbProvider.PostgreSql, "SELECT E'It\\'s INTO' AS note, pg_read_file('/etc/passwd')", "pg_read_file")]
    public void Backslash_escaped_quotes_stay_inside_strings(
        DbProvider provider,
        string sql,
        string followingFunction)
    {
        var masked = SqlMasking.MaskLiteralsAndComments(sql, provider);

        masked.Should().NotContain("INTO");
        masked.Should().Contain(followingFunction);
    }
}
