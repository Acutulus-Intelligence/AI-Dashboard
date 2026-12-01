using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.DTos.Request;
using Application.Interfaces;
using Domain.Enums;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Presentation.IntegrationTests;

[Collection("Api")]
public sealed class ChartConcurrencyRoutesTests
{
    private readonly ApiFactory _factory;

    public ChartConcurrencyRoutesTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Query_limit_is_per_user_and_queue_timeout_returns_503()
    {
        var blocking = new BlockingQueryExecutor();
        using var limitedFactory = CreateLimitedFactory(blocking);
        var clientA = limitedFactory.CreateClient(new() { AllowAutoRedirect = false });
        var clientB = limitedFactory.CreateClient(new() { AllowAutoRedirect = false });

        var chartA1 = await CreateUserWithChartsAsync(clientA, "conca", chartCount: 2);
        var chartB1 = await CreateUserWithChartsAsync(clientB, "concb", chartCount: 1);

        try
        {
            var firstA = clientA.PostAsync($"/api/charts/{chartA1[0]}/execute", null);
            await blocking.FirstStarted.WaitAsync(TimeSpan.FromSeconds(5));

            var firstB = clientB.PostAsync($"/api/charts/{chartB1[0]}/execute", null);
            await blocking.SecondStarted.WaitAsync(TimeSpan.FromSeconds(5));

            var queuedA = await clientA.PostAsync($"/api/charts/{chartA1[1]}/execute", null)
                .WaitAsync(TimeSpan.FromSeconds(5));
            queuedA.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            blocking.StartedCount.Should().Be(2);

            blocking.Release();
            (await firstA).StatusCode.Should().Be(HttpStatusCode.OK);
            (await firstB).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            blocking.Release();
        }
    }

    private WebApplicationFactory<Program> CreateLimitedFactory(BlockingQueryExecutor blocking) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Charts:QueryConcurrencyPerUser"] = "1",
                    ["Charts:QueryQueueTimeoutSeconds"] = "1",
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IQueryExecutor>();
                services.AddSingleton<IQueryExecutor>(blocking);
            });
        });

    private async Task<Guid[]> CreateUserWithChartsAsync(
        HttpClient client,
        string emailPrefix,
        int chartCount)
    {
        var email = $"{emailPrefix}_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.SeedActiveSubscriptionAsync(email);

        var createConnection = await client.PostAsJsonAsync("/api/connections", new CreateConnectionRequest(
            "Concurrency sample",
            DbProvider.PostgreSql,
            _factory.ExternalConnectionString));
        createConnection.StatusCode.Should().Be(HttpStatusCode.OK);
        using var connectionDoc = JsonDocument.Parse(await createConnection.Content.ReadAsStringAsync());
        var connectionId = connectionDoc.RootElement.GetProperty("id").GetGuid();

        var charts = new List<Guid>();
        for (var i = 0; i < chartCount; i++)
        {
            var save = await client.PostAsJsonAsync("/api/charts", new SaveChartRequest(
                $"Concurrency chart {i}",
                "bar",
                "category",
                ["amount"],
                "sum",
                null,
                "SELECT category, amount FROM sales",
                connectionId,
                null,
                "sales"));
            save.StatusCode.Should().Be(HttpStatusCode.OK);
            using var chartDoc = JsonDocument.Parse(await save.Content.ReadAsStringAsync());
            charts.Add(chartDoc.RootElement.GetProperty("id").GetGuid());
        }

        return [.. charts];
    }

    private sealed class BlockingQueryExecutor : IQueryExecutor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _startedCount;

        public Task FirstStarted => _firstStarted.Task;
        public Task SecondStarted => _secondStarted.Task;
        public int StartedCount => Volatile.Read(ref _startedCount);

        public async Task<(List<Dictionary<string, object?>> Rows, bool Truncated)> ExecuteAsync(
            Guid connectionId,
            Guid userId,
            string sql,
            CancellationToken ct = default)
        {
            var started = Interlocked.Increment(ref _startedCount);
            if (started == 1) _firstStarted.TrySetResult();
            if (started == 2) _secondStarted.TrySetResult();

            await _release.Task.WaitAsync(ct);
            List<Dictionary<string, object?>> rows =
            [
                new() { ["category"] = "A", ["amount"] = 1 },
            ];
            return (rows, false);
        }

        public void Release() => _release.TrySetResult();
    }
}
