using FluentAssertions;
using Domain.Enums;
using Infrastructure.ExternalDb.Services;

namespace Infrastructure.Tests;

public sealed class SqlValidatorTests
{
    private readonly SqlValidator _validator = new();

    [Theory]
    [InlineData("SELECT * INTO backup FROM orders")]
    [InlineData("SELECT * INTO #temp FROM orders")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x', 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENQUERY(linked, 'SELECT 1')")]
    [InlineData("SELECT * FROM orders FOR UPDATE")]
    [InlineData("SELECT * FROM orders LOCK IN SHARE MODE")]
    [InlineData("SELECT * FROM orders; DELETE FROM orders")]
    [InlineData("SELECT pg_sleep(1) FROM orders")]
    [InlineData("SELECT 1 /*! INTO OUTFILE '/tmp/x' */")]
    [InlineData("INSERT INTO orders VALUES (1)")]
    [InlineData("UPDATE orders SET amount = 0")]
    public void Rejects_unsafe_sql(string sql)
    {
        _validator.IsSelectOnly(sql, out var error).Should().BeFalse(error);
    }

    [Theory]
    [InlineData("SELECT * FROM orders")]
    [InlineData("SELECT category, SUM(amount) AS amount FROM orders GROUP BY category")]
    [InlineData("SELECT 'INTO' AS note FROM orders")]
    [InlineData("SELECT \"into\" FROM orders")]
    [InlineData("SELECT * FROM orders WHERE note = 'DROP TABLE orders'")]
    [InlineData("SELECT * FROM orders WHERE id IN (SELECT id FROM orders)")]
    [InlineData("WITH x AS (SELECT 1 AS n) SELECT * FROM x")]
    [InlineData("SELECT * FROM orders -- trailing comment")]
    [InlineData("SELECT * FROM orders WHERE note = 'pg_sleep(1)'")]
    [InlineData("SELECT $$INTO$$ AS note")]
    public void Allows_safe_sql(string sql)
    {
        _validator.IsSelectOnly(sql, out var error).Should().BeTrue(error);
    }

    [Fact]
    public void Postgres_treats_double_dash_without_space_as_comment()
    {
        _validator.IsSelectOnly(
            "SELECT * FROM orders --INTO",
            DbProvider.PostgreSql,
            out var error).Should().BeTrue(error);
    }

    [Fact]
    public void Mysql_does_not_treat_double_dash_without_space_as_comment()
    {
        _validator.IsSelectOnly(
            "SELECT 1 --x INTO OUTFILE '/tmp/x'",
            DbProvider.MySql,
            out _).Should().BeFalse();
    }

    [Fact]
    public void Mysql_treats_hash_as_comment()
    {
        _validator.IsSelectOnly(
            "SELECT * FROM orders # INTO OUTFILE '/tmp/x'",
            DbProvider.MySql,
            out var error).Should().BeTrue(error);
    }

    [Fact]
    public void Postgres_does_not_treat_hash_as_comment()
    {
        _validator.IsSelectOnly(
            "SELECT * FROM orders # INTO",
            DbProvider.PostgreSql,
            out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("SELECT ARRAY[pg_read_file('/etc/passwd')] AS x")]
    [InlineData("SELECT ARRAY[pg_terminate_backend(123)] AS x")]
    [InlineData("SELECT ARRAY[dblink('host=evil dbname=postgres')] AS x")]
    public void Rejects_blocked_functions_hidden_in_postgres_array_subscripts(string sql)
    {
        _validator.IsSelectOnly(sql, DbProvider.PostgreSql, out var error).Should().BeFalse(error);
    }

    [Fact]
    public void Allows_postgres_array_subscript_of_a_column()
    {
        _validator.IsSelectOnly(
            "SELECT ARRAY[amount] FROM orders",
            DbProvider.PostgreSql,
            out var error).Should().BeTrue(error);
    }

    [Fact]
    public void Rejects_postgres_blocked_function_after_an_ordinary_backslash_string()
    {
        _validator.IsSelectOnly(
            "SELECT '\\' AS note, pg_read_file('/etc/passwd')",
            DbProvider.PostgreSql,
            out var error).Should().BeFalse(error);

        error.Should().Be("Query contains a blocked function.");
    }

    [Fact]
    public void Rejects_sql_server_into_after_an_ordinary_backslash_string()
    {
        _validator.IsSelectOnly(
            "SELECT '\\' AS note INTO #temp FROM orders",
            DbProvider.SqlServer,
            out var error).Should().BeFalse(error);

        error.Should().Be("Query contains a forbidden INTO clause.");
    }

    [Fact]
    public void Rejects_sqlite_multiple_statements_after_an_ordinary_backslash_string()
    {
        _validator.IsSelectOnly(
            "SELECT '\\' AS note; DELETE FROM orders",
            DbProvider.Sqlite,
            out var error).Should().BeFalse(error);
    }

    [Theory]
    [InlineData(DbProvider.MySql, "SELECT 'It\\'s INTO' AS note")]
    [InlineData(DbProvider.PostgreSql, "SELECT E'It\\'s INTO' AS note")]
    public void Allows_backslash_escaped_quotes_in_applicable_strings(DbProvider provider, string sql)
    {
        _validator.IsSelectOnly(sql, provider, out var error).Should().BeTrue(error);
    }

    [Theory]
    [InlineData(DbProvider.PostgreSql, "SELECT * FROM orders FOR SHARE")]
    [InlineData(DbProvider.PostgreSql, "SELECT * FROM orders FOR KEY SHARE")]
    [InlineData(DbProvider.PostgreSql, "SELECT * FROM orders FOR UPDATE")]
    [InlineData(DbProvider.PostgreSql, "SELECT * FROM orders FOR NO KEY UPDATE")]
    [InlineData(DbProvider.MySql, "SELECT * FROM orders FOR SHARE")]
    [InlineData(DbProvider.MySql, "SELECT * FROM orders FOR UPDATE")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders WITH (TABLOCKX)")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders WITH (HOLDLOCK)")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders WITH (UPDLOCK)")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders WITH (XLOCK)")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders WITH (PAGLOCK)")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders WITH (ROWLOCK, UPDLOCK, HOLDLOCK)")]
    public void Rejects_locking_clauses_and_table_lock_hints(DbProvider provider, string sql)
    {
        _validator.IsSelectOnly(sql, provider, out var error).Should().BeFalse(error);

        error.Should().Be("Query contains a forbidden locking clause.");
    }

    [Theory]
    [InlineData(DbProvider.PostgreSql, "SELECT 'FOR SHARE, FOR KEY SHARE, FOR NO KEY UPDATE' AS note")]
    [InlineData(DbProvider.MySql, "SELECT 'FOR SHARE' AS note # FOR UPDATE")]
    [InlineData(DbProvider.SqlServer, "SELECT 'WITH (TABLOCKX, HOLDLOCK, UPDLOCK, XLOCK, PAGLOCK)' AS note")]
    [InlineData(DbProvider.SqlServer, "SELECT * FROM orders -- WITH (TABLOCKX, HOLDLOCK)")]
    public void Allows_locking_words_in_literals_and_comments(DbProvider provider, string sql)
    {
        _validator.IsSelectOnly(sql, provider, out var error).Should().BeTrue(error);
    }

    [Fact]
    public void Allows_sql_server_table_hints_that_are_not_forbidden_locks()
    {
        _validator.IsSelectOnly(
            "SELECT * FROM orders WITH (NOLOCK)",
            DbProvider.SqlServer,
            out var error).Should().BeTrue(error);
    }
}
