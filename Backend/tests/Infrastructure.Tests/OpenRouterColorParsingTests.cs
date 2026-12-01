using FluentAssertions;
using Infrastructure.Ai.Services;

namespace Infrastructure.Tests;

public sealed class OpenRouterColorParsingTests
{
    [Fact]
    public void Object_shaped_colors_are_preserved_as_category_keys()
    {
        const string json =
            """
            {
              "chartType": "funnel",
              "title": "Pipeline",
              "xAxis": "stage",
              "yAxis": ["users"],
              "aggregation": "sum",
              "sqlQuery": "SELECT stage, users FROM pipeline",
              "styleConfig": {
                "colors": {
                  "Qualified": "var(--chart-3)",
                  "Proposal": "var(--chart-6)"
                }
              }
            }
            """;

        var config = OpenRouterService.ParseAiChartConfig(json);

        config.StyleConfig.Should().NotBeNull();
        config.StyleConfig!.Colors.Should().BeNull();
        config.StyleConfig.ColorsByKey.Should().HaveCount(2);
        config.StyleConfig.ColorsByKey!["Qualified"].Should().Be("var(--chart-3)");
        config.StyleConfig.ColorsByKey["Proposal"].Should().Be("var(--chart-6)");
    }

    [Fact]
    public void Array_shaped_colors_remain_positional()
    {
        const string json =
            """
            {
              "chartType": "bar",
              "title": "Sales",
              "xAxis": "category",
              "yAxis": ["amount"],
              "aggregation": "sum",
              "sqlQuery": "SELECT category, amount FROM sales",
              "styleConfig": {
                "colors": ["var(--chart-1)", "var(--chart-2)"]
              }
            }
            """;

        var config = OpenRouterService.ParseAiChartConfig(json);

        config.StyleConfig!.Colors.Should().Equal("var(--chart-1)", "var(--chart-2)");
        config.StyleConfig.ColorsByKey.Should().BeNull();
    }
}
