using Application.Interfaces;
using Application.Services;
using Domain.Models;
using FluentAssertions;

namespace Application.Tests;

public sealed class ChartRecommendationServiceTests
{
    [Fact]
    public async Task Table_cache_trims_names_but_preserves_case()
    {
        var connectionId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var inspector = new RecordingSchemaInspector();
        var service = new ChartRecommendationService(
            db: null!,
            schemaInspector: inspector,
            collectionAccess: null!,
            connectionAccess: new AllowConnectionAccess());

        var upper = await service.RecommendForTableAsync(connectionId, "Foo", userId);
        var lower = await service.RecommendForTableAsync(connectionId, "foo", userId);
        var trimmed = await service.RecommendForTableAsync(connectionId, " Foo ", userId);

        inspector.TableNames.Should().Equal("Foo", "foo");
        upper.Profile.Columns[0].Name.Should().Be("Foo_amount");
        lower.Profile.Columns[0].Name.Should().Be("foo_amount");
        trimmed.Should().BeSameAs(upper);
    }

    private sealed class RecordingSchemaInspector : ISchemaInspector
    {
        public List<string> TableNames { get; } = [];

        public Task<TableSchema> GetTableSchemaAsync(
            Guid connectionId,
            Guid userId,
            string tableName,
            CancellationToken ct = default)
        {
            TableNames.Add(tableName);
            return Task.FromResult(new TableSchema
            {
                TableName = tableName,
                Columns =
                [
                    new ColumnSchema
                    {
                        ColumnName = $"{tableName}_amount",
                        DataType = "numeric",
                    },
                ],
            });
        }

        public Task<List<TableSchema>> GetSchemaAsync(
            Guid connectionId,
            Guid userId,
            CancellationToken ct = default) => Task.FromResult(new List<TableSchema>());

        public Task<List<Dictionary<string, object?>>> PreviewTableAsync(
            Guid connectionId,
            Guid userId,
            string tableName,
            int rowLimit = 5,
            CancellationToken ct = default) => Task.FromResult(new List<Dictionary<string, object?>>());
    }

    private sealed class AllowConnectionAccess : IConnectionAccessService
    {
        public Task<bool> CanViewAsync(
            Guid connectionId,
            Guid userId,
            CancellationToken ct = default) => Task.FromResult(true);

        public Task<ExternalConnection?> FindViewableAsync(
            Guid connectionId,
            Guid userId,
            CancellationToken ct = default) => Task.FromResult<ExternalConnection?>(null);

        public Task<bool> CanManageAsync(
            Guid connectionId,
            Guid userId,
            CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> HasConnectionManagePermissionAsync(
            Guid userId,
            CancellationToken ct = default) => Task.FromResult(false);
    }
}
