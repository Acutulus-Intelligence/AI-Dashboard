using System.Text.Json;
using Application.Services;
using Domain.Charts;
using Domain.Models;
using FluentAssertions;

namespace Application.Tests;

public class ChartResultShaperTests
{
    private static AiChartConfig Config(string chartType, int topN, params string[] yAxis)
    {
        var config = new AiChartConfig
        {
            ChartType = chartType,
            XAxis = "category",
            YAxis = yAxis.Length == 0 ? ["amount"] : [.. yAxis],
            Aggregation = "sum",
            SqlQuery = "SELECT 1",
        };

        if (topN > 0)
        {
            config.StyleConfig = new ChartStyleConfig
            {
                Params = new Dictionary<string, JsonElement>
                {
                    ["topN"] = JsonSerializer.SerializeToElement(topN),
                },
            };
        }

        return config;
    }

    private static List<Dictionary<string, object?>> Rows(params (string Category, object? Amount)[] values) =>
        values
            .Select(value => new Dictionary<string, object?>
            {
                ["category"] = value.Category,
                ["amount"] = value.Amount,
            })
            .ToList();

    [Fact]
    public void Keeps_the_largest_categories_and_groups_the_rest_into_other()
    {
        var rows = Rows(("a", 5), ("b", 30), ("c", 10), ("d", 20), ("e", 1));

        var shaped = ChartResultShaper.Shape(Config("bar", 3), rows);

        shaped.Should().HaveCount(4);
        shaped.Take(3).Select(r => r["category"]?.ToString()).Should().Equal("b", "d", "c");
        shaped[3]["category"].Should().Be(ChartResultShaper.OtherLabel);
        shaped[3]["amount"].Should().Be(6d); // 5 + 1
    }

    [Fact]
    public void Other_preserves_the_total()
    {
        var rows = Rows(("a", 5), ("b", 30), ("c", 10), ("d", 20), ("e", 1));

        var shaped = ChartResultShaper.Shape(Config("pie", 2), rows);

        var total = shaped.Sum(row => Convert.ToDouble(row["amount"]));
        total.Should().Be(66d);
    }

    [Fact]
    public void Top_n_of_zero_or_more_than_the_row_count_leaves_rows_untouched()
    {
        var rows = Rows(("a", 5), ("b", 30));

        ChartResultShaper.Shape(Config("bar", 0), rows).Should().HaveCount(2);
        ChartResultShaper.Shape(Config("bar", 10), rows).Should().HaveCount(2);
    }

    [Fact]
    public void Unsupported_chart_types_are_not_shaped()
    {
        var rows = Rows(("a", 5), ("b", 30), ("c", 10), ("d", 20));

        ChartResultShaper.Shape(Config("line", 2), rows).Should().HaveCount(4);
    }

    [Fact]
    public void Non_additive_aggregations_are_not_grouped_into_other()
    {
        var config = Config("bar", 2);
        config.Aggregation = "avg";
        var rows = Rows(("a", 10), ("b", 40), ("c", 20), ("d", 30));
        var notes = new List<string>();

        var shaped = ChartResultShaper.Shape(config, rows, notes);

        shaped.Should().HaveCount(4);
        shaped.Should().NotContain(row => Equals(row["category"], ChartResultShaper.OtherLabel));
        notes.Should().Contain(n => n.Contains("additive"));
    }

    [Fact]
    public void An_existing_other_category_is_folded_into_the_generated_row()
    {
        var rows = Rows(("a", 50), ("b", 40), ("c", 30), (ChartResultShaper.OtherLabel, 20));

        var shaped = ChartResultShaper.Shape(Config("bar", 2), rows);

        shaped.Should().HaveCount(3);
        shaped.Count(row => Equals(row["category"], ChartResultShaper.OtherLabel)).Should().Be(1);
        shaped[2]["amount"].Should().Be(50d); // 30 + 20
    }

    [Fact]
    public void Grouped_top_n_keeps_every_series_and_builds_other_per_series()
    {
        var config = Config("bar", 1);
        config.GroupBy = "series";
        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["category"] = "A", ["series"] = "X", ["amount"] = 10 },
            new() { ["category"] = "A", ["series"] = "Y", ["amount"] = 20 },
            new() { ["category"] = "B", ["series"] = "X", ["amount"] = 100 },
            new() { ["category"] = "B", ["series"] = "Y", ["amount"] = 1 },
        };

        var shaped = ChartResultShaper.Shape(config, rows);

        shaped.Should().HaveCount(4);
        shaped.Select(row => row["category"]?.ToString()).Should().Equal("B", "B", "Other", "Other");
        shaped.Select(row => row["series"]?.ToString()).Should().Equal("X", "Y", "X", "Y");
        shaped[0]["amount"].Should().Be(100);
        shaped[1]["amount"].Should().Be(1);
        shaped[2]["amount"].Should().Be(10d);
        shaped[3]["amount"].Should().Be(20d);
    }

    [Fact]
    public void Grouped_top_n_ranks_categories_by_their_combined_score()
    {
        var config = Config("bar", 1);
        config.GroupBy = "series";
        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["category"] = "A", ["series"] = "X", ["amount"] = 60 },
            new() { ["category"] = "A", ["series"] = "Y", ["amount"] = 60 },
            new() { ["category"] = "B", ["series"] = "X", ["amount"] = 100 },
            new() { ["category"] = "B", ["series"] = "Y", ["amount"] = 1 },
        };

        var shaped = ChartResultShaper.Shape(config, rows);

        shaped.Select(row => row["category"]?.ToString()).Should().Equal("A", "A", "Other", "Other");
        shaped.Take(2).Select(row => row["amount"]).Should().Equal(60, 60);
        shaped.Skip(2).Select(row => row["amount"]).Should().Equal(100d, 1d);
    }

    [Fact]
    public void Group_by_matching_x_axis_uses_ungrouped_shaping()
    {
        var config = Config("bar", 3);
        config.GroupBy = "category";
        var rows = Rows(("a", 5), ("b", 30), ("c", 10), ("d", 20), ("e", 1));

        var shaped = ChartResultShaper.Shape(config, rows);

        shaped.Should().HaveCount(4);
        shaped.Take(3).Select(row => row["category"]?.ToString()).Should().Equal("b", "d", "c");
        shaped[3]["category"].Should().Be(ChartResultShaper.OtherLabel);
        shaped[3]["amount"].Should().Be(6d);
    }

    [Fact]
    public void Treemap_is_shaped_like_other_category_charts()
    {
        var rows = Rows(("a", 5), ("b", 30), ("c", 10), ("d", 20));

        var shaped = ChartResultShaper.Shape(Config("treemap", 2), rows);

        shaped.Should().HaveCount(3);
        shaped[2]["category"].Should().Be(ChartResultShaper.OtherLabel);
        shaped[2]["amount"].Should().Be(15d); // 5 + 10
    }

    [Fact]
    public void Null_values_sort_last()
    {
        var rows = Rows(("a", null), ("b", 30), ("c", 10), ("d", null));

        var shaped = ChartResultShaper.Shape(Config("bar", 2), rows);

        shaped.Take(2).Select(r => r["category"]?.ToString()).Should().Equal("b", "c");
        shaped[2]["category"].Should().Be(ChartResultShaper.OtherLabel);
    }

    [Fact]
    public void The_input_list_is_never_mutated()
    {
        var rows = Rows(("a", 5), ("b", 30), ("c", 10), ("d", 20));

        ChartResultShaper.Shape(Config("bar", 2), rows);

        rows.Should().HaveCount(4);
    }

    [Fact]
    public void A_missing_x_axis_or_measure_skips_shaping()
    {
        var rows = Rows(("a", 5), ("b", 30), ("c", 10));
        var missingX = Config("bar", 2);
        missingX.XAxis = "missing";

        ChartResultShaper.Shape(missingX, rows).Should().HaveCount(3);

        var missingY = Config("bar", 2);
        missingY.YAxis = ["missing"];

        ChartResultShaper.Shape(missingY, rows).Should().HaveCount(3);
    }
}
