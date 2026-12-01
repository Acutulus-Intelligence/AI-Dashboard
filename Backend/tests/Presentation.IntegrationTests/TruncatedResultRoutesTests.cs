using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Application.DTos.Request;
using Domain.Enums;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Presentation.IntegrationTests;

[Collection("Api")]
public sealed class TruncatedResultRoutesTests
{
    private readonly ApiFactory _factory;

    public TruncatedResultRoutesTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Ai_and_manual_generation_expose_truncation_metadata()
    {
        using var limitedFactory = CreateLimitedFactory();
        var client = limitedFactory.CreateClient(new() { AllowAutoRedirect = false });
        var email = $"truncgraph_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.SeedActiveSubscriptionAsync(email);
        var connectionId = await CreateConnectionAsync(client);

        var generate = await client.PostAsJsonAsync("/api/graphs/generate",
            new GenerateChartRequest(connectionId, "sales", "Show sales by category", null, "prompt"));
        var manual = await client.PostAsJsonAsync("/api/graphs/manual",
            new GenerateChartRequest(connectionId, "sales", "category", "bar", "prefab"));

        await AssertTruncatedAsync(generate);
        await AssertTruncatedAsync(manual);
    }

    [Fact]
    public async Task Dataset_generation_exposes_truncation_metadata()
    {
        using var limitedFactory = CreateLimitedFactory();
        var client = limitedFactory.CreateClient(new() { AllowAutoRedirect = false });
        var email = $"trunccol_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.SeedActiveSubscriptionAsync(email);

        var createCollection = await client.PostAsJsonAsync("/api/collections", new { Name = "Truncated sales" });
        createCollection.StatusCode.Should().Be(HttpStatusCode.OK);
        using var collectionDoc = JsonDocument.Parse(await createCollection.Content.ReadAsStringAsync());
        var collectionId = collectionDoc.RootElement.GetProperty("id").GetGuid();

        using var uploadContent = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes("category,amount\nA,10\nB,20\nA,5\n"));
        fileContent.Headers.ContentType = new("text/csv");
        uploadContent.Add(fileContent, "file", "sales.csv");
        var upload = await client.PostAsync($"/api/collections/{collectionId}/files", uploadContent);
        upload.StatusCode.Should().Be(HttpStatusCode.OK);
        using var uploadDoc = JsonDocument.Parse(await upload.Content.ReadAsStringAsync());
        var fileId = uploadDoc.RootElement.GetProperty("id").GetGuid();

        var generate = await client.PostAsJsonAsync(
            $"/api/collections/{collectionId}/files/{fileId}/generate",
            new { Prompt = "Show sales by category", PrefabChartType = (string?)null, Mode = "auto" });

        await AssertTruncatedAsync(generate);
    }

    private WebApplicationFactory<Program> CreateLimitedFactory() => _factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ExternalDb:QueryMaxRows"] = "1",
            });
        });
    });

    private async Task<Guid> CreateConnectionAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/connections", new CreateConnectionRequest(
            "Truncation sample",
            DbProvider.PostgreSql,
            _factory.ExternalConnectionString));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task AssertTruncatedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("queryResult").GetArrayLength().Should().Be(1);
        doc.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(warning => warning.GetString())
            .Should().Contain(warning => warning != null && warning.Contains("truncated", StringComparison.OrdinalIgnoreCase));
    }
}
