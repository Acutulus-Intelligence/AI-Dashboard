namespace Application.Interfaces;

/// <summary>Runs a validated SELECT against uploaded, in-memory dataset rows.</summary>
public interface IDatasetQueryExecutor
{
    Task<(List<Dictionary<string, object?>> Rows, bool Truncated)> ExecuteAsync(
        IReadOnlyList<string> columnNames,
        IReadOnlyList<string> columnTypes,
        IReadOnlyList<IReadOnlyList<string>> rows,
        string tableName,
        string sql,
        CancellationToken ct = default);
}