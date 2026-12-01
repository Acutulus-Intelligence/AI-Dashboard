using Application.Interfaces;
using Application.Services;
using Domain.Charts;
using Domain.Enums;
using Domain.Models;
using FluentAssertions;

namespace Application.Tests;

public class GeneratedChartGroundingTests
{
    private static readonly TableSchema SalesSchema = new()
    {
        TableName = "sales",
        Columns =
        [
            new ColumnSchema { ColumnName = "category", DataType = "text", IsNullable = false },
            new ColumnSchema { ColumnName = "amount", DataType = "numeric", IsNullable = false },
        ],
    };

    private static readonly string[] Allowlist = ["var(--chart-1)", "var(--chart-2)"];

    [Fact]
    public void ValidateSqlChart_accepts_schema_grounded_select()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            XAxis = "category",
            YAxis = ["amount"],
            Aggregation = "sum",
            GroupBy = "category",
            SqlQuery = "SELECT category, SUM(amount) AS amount FROM sales GROUP BY category",
        };

        GeneratedChartGrounding.ValidateSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql)
            .Should().BeNull();
    }

    [Fact]
    public void ValidateSqlChart_rejects_invented_column()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            XAxis = "customer_name",
            YAxis = ["revenue"],
            SqlQuery = "SELECT customer_name, SUM(revenue) AS revenue FROM sales GROUP BY customer_name",
        };

        var error = GeneratedChartGrounding.ValidateSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql);

        error.Should().NotBeNull();
        error.Should().Contain("customer_name");
    }

    [Fact]
    public void ValidateSqlChart_rejects_invented_axis_even_when_sql_is_grounded()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            XAxis = "category",
            YAxis = ["revenue"],
            SqlQuery = "SELECT category, SUM(amount) AS amount FROM sales GROUP BY category",
        };

        var error = GeneratedChartGrounding.ValidateSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql);

        error.Should().NotBeNull();
        error.Should().Contain("yAxis");
        error.Should().Contain("revenue");
    }

    [Fact]
    public void ValidateSqlChart_allows_select_alias_as_yAxis()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            XAxis = "category",
            YAxis = ["total"],
            SqlQuery = "SELECT category, SUM(amount) AS total FROM sales GROUP BY category",
        };

        GeneratedChartGrounding.ValidateSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql)
            .Should().BeNull();
    }

    [Fact]
    public void GroundSqlChart_rewrites_axis_typo()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            XAxis = "categroy",
            YAxis = ["amount"],
            SqlQuery = "SELECT category, SUM(amount) AS amount FROM sales GROUP BY category",
        };

        GeneratedChartGrounding.GroundSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql)
            .Should().BeNull();
        config.XAxis.Should().Be("category");
    }

    [Fact]
    public void ValidateSqlChart_rejects_unknown_chart_type()
    {
        var config = new AiChartConfig
        {
            ChartType = "sunburst",
            XAxis = "category",
            YAxis = ["amount"],
            SqlQuery = "SELECT category, amount FROM sales",
        };

        var error = GeneratedChartGrounding.ValidateSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql);

        error.Should().Contain("sunburst");
        error.Should().Contain("map");
    }

    [Fact]
    public void GroundSqlChart_canonicalizes_map_chart_type()
    {
        var config = new AiChartConfig
        {
            ChartType = "Map",
            XAxis = "category",
            YAxis = ["amount"],
            SqlQuery = "SELECT category, amount FROM sales",
            StyleConfig = new ChartStyleConfig { Variant = "choropleth" },
        };

        GeneratedChartGrounding.GroundSqlChart(config, SalesSchema, new SelectOnlyValidator(), DbProvider.PostgreSql)
            .Should().BeNull();
        config.ChartType.Should().Be("map");
        GeneratedChartGrounding.ValidateStyle(config, Allowlist).Should().BeNull();
    }

    [Fact]
    public void ValidateStyle_checks_keyed_category_colours_against_allowlist()
    {
        var config = new AiChartConfig
        {
            ChartType = "funnel",
            StyleConfig = new ChartStyleConfig
            {
                ColorsByKey = new Dictionary<string, string>
                {
                    ["Qualified"] = "var(--chart-1)",
                    ["Proposal"] = "#ff00aa",
                },
            },
        };

        var error = GeneratedChartGrounding.ValidateStyle(config, Allowlist);

        error.Should().Contain("colorsByKey");
        error.Should().Contain("#ff00aa");
    }

    [Fact]
    public void ValidateStyle_rejects_unknown_map_variant()
    {
        var config = new AiChartConfig
        {
            ChartType = "map",
            StyleConfig = new ChartStyleConfig { Variant = "heatmap" },
        };

        GeneratedChartGrounding.ValidateStyle(config, Allowlist)
            .Should().Contain("heatmap");
    }

    [Fact]
    public void ValidateStyle_flags_invented_hex_and_palette()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            StyleConfig = new ChartStyleConfig
            {
                Palette = "rainbow",
                Colors = ["#ff00aa"],
                Variant = "spiral",
            },
        };

        var error = GeneratedChartGrounding.ValidateStyle(config, Allowlist);

        error.Should().NotBeNull();
        error.Should().Match(e =>
            e.Contains("rainbow") || e.Contains("#ff00aa") || e.Contains("spiral"));
    }

    [Fact]
    public void ValidateStyle_accepts_allowlisted_color()
    {
        var config = new AiChartConfig
        {
            ChartType = "bar",
            StyleConfig = new ChartStyleConfig
            {
                Colors = ["var(--chart-1)"],
                Variant = "stacked",
            },
        };

        GeneratedChartGrounding.ValidateStyle(config, Allowlist).Should().BeNull();
    }

    private sealed class SelectOnlyValidator : ISqlValidator
    {
        public bool IsSelectOnly(string sql, out string? errorMessage)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                errorMessage = "empty";
                return false;
            }

            errorMessage = null;
            return true;
        }
    }
}
