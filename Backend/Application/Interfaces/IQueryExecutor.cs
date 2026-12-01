namespace Application.Interfaces;

public interface IQueryExecutor
{
    Task<(List<Dictionary<string, object?>> Rows, bool Truncated)> ExecuteAsync(
        Guid connectionId,
        Guid userId,
        string sql,
        CancellationToken ct = default);
}
