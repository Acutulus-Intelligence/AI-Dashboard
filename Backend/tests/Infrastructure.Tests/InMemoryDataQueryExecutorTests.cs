using Domain.Models;
using FluentAssertions;
using Infrastructure.Collections;
using Infrastructure.ExternalDb;
using Microsoft.Extensions.Options;

namespace Infrastructure.Tests;

public sealed class InMemoryDataQueryExecutorTests
{
    private static readonly string[] Columns = ["category", "amount"];
    private static readonly string[] Types = ["text", "number"];
    private static readonly IReadOnlyList<IReadOnlyList<string>> Rows =
    [
        new[] { "A", "1" },
        new[] { "B", "2" },
        new[] { "C", "100" },
    ];

    [Fact]
    public async Task Orders_all_groups_before_applying_the_requested_limit()
    {
        var executor = CreateExecutor(maxRows: 2);
        var model = Model();
        model.Limit = 1;

        var (rows, truncated) = await executor.ExecuteAsync(Columns, Types, Rows, model);

        truncated.Should().BeFalse();
        rows.Should().ContainSingle();
        rows[0]["category"].Should().Be("C");
        rows[0]["amount"].Should().Be(100d);
    }

    [Fact]
    public async Task Caps_only_the_final_sorted_result_and_reports_truncation()
    {
        var executor = CreateExecutor(maxRows: 2);

        var (rows, truncated) = await executor.ExecuteAsync(Columns, Types, Rows, Model());

        truncated.Should().BeTrue();
        rows.Should().HaveCount(2);
        rows.Select(row => row["category"]).Should().Equal("C", "B");
        rows.Select(row => row["amount"]).Should().Equal(100d, 2d);
    }

    private static DataQueryModel Model() => new()
    {
        GroupBy = ["category"],
        Aggregations = [new DataAggregation { Column = "amount", Function = "sum" }],
        OrderBy = [new DataOrderBy { Column = "amount", Direction = "desc" }],
    };

    private static InMemoryDataQueryExecutor CreateExecutor(int maxRows) =>
        new(Options.Create(new ExternalDbSettings { QueryMaxRows = maxRows }));
}
