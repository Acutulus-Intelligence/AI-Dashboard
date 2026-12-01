using Application.DTos.Request;
using Application.DTos.Response;
using Application.Interfaces;
using Domain.Charts;
using Domain.Enums;
using Domain.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Application.Services;

public class GraphGenerationService : IGraphGenerationService
{
    private readonly IApplicationDbContext _db;
    private readonly ISchemaInspector _schemaInspector;
    private readonly IAiService _aiService;
    private readonly ISqlValidator _sqlValidator;
    private readonly IQueryExecutor _queryExecutor;
    private readonly IConnectionAccessService _access;
    private readonly IAuditTrail _audit;

    private static readonly JsonSerializerOptions BaselineJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public GraphGenerationService(
        IApplicationDbContext db,
        ISchemaInspector schemaInspector,
        IAiService aiService,
        ISqlValidator sqlValidator,
        IQueryExecutor queryExecutor,
        IConnectionAccessService access,
        IAuditTrail audit)
    {
        _db = db;
        _schemaInspector = schemaInspector;
        _aiService = aiService;
        _sqlValidator = sqlValidator;
        _queryExecutor = queryExecutor;
        _access = access;
        _audit = audit;
    }

    public async Task<ChartConfigResponse> GenerateAsync(GenerateChartRequest request, Guid userId, CancellationToken ct = default)
    {
        var dbProvider = await GetDbProviderAsync(request.ConnectionId, userId, ct);
        var schema = await _schemaInspector.GetTableSchemaAsync(request.ConnectionId, userId, request.TableName, ct);
        var allowedColors = await ResolveAccountColorsAsync(userId, ct);

        var schemaJson = ChartGenerationSchema.ToJson(schema, allowedColors);

        var description = request.Prompt?.Trim();

        var prompt = request.Mode switch
        {
            "prompt" => string.IsNullOrWhiteSpace(description)
                ? "Show me this data in a chart."
                : description,
            "prefab" => BuildPrefabPrompt(request.PrefabChartType, description),
            "auto" => string.IsNullOrWhiteSpace(description)
                ? "Choose the best visualization for this data."
                : $"Choose the best visualization for this data. {description}",
            _ => "Show me this data in a chart."
        };

        if (request.Mode == "auto")
        {
            var recommendation = ChartRecommender.Recommend(
                "table",
                schema.Columns.Select(c => (c.ColumnName, c.DataType, c.IsNullable)));
            var top = recommendation.Recommendations.FirstOrDefault(r => r.ChartType != "table");
            if (top is not null)
            {
                prompt +=
                    $"\nData profile suggestion: {top.ChartType} ({top.Confidence} confidence). " +
                    $"Reasons: {string.Join(" ", top.Reasons)} " +
                    "Prefer this unless the data clearly contradicts it.";
            }
        }

        // Slim baseline for the prompt — colours plus legend/label params included.
        // SeriesColourSlots documents yAxis index → name for named colours.
        var currentChartJson = request.CurrentChart is null
            ? null
            : JsonSerializer.Serialize(new
            {
                request.CurrentChart.Title,
                request.CurrentChart.ChartType,
                request.CurrentChart.XAxis,
                request.CurrentChart.YAxis,
                SeriesColourSlots = request.CurrentChart.YAxis
                    .Select((name, i) => $"{i}={name}")
                    .ToList(),
                ColourAxis = ChartRefineMerger.ResolveColorAxis(
                    request.CurrentChart.ChartType,
                    request.CurrentChart.StyleConfig,
                    request.CurrentChart.YAxis.Count),
                ExistingColourKeys = request.CurrentChart.StyleConfig?.ColorsByKey?.Keys
                    .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? [],
                request.CurrentChart.Aggregation,
                request.CurrentChart.GroupBy,
                request.CurrentChart.SqlQuery,
                StyleConfig = ChartRefineMerger.SlimStyleForAi(
                    request.CurrentChart.StyleConfig,
                    request.CurrentChart.ChartType),
            }, BaselineJsonOptions);

        var (aiResult, retryNotes) = await AiGenerationRetry.RunAsync(
            (repairHint, token) => _aiService.GenerateChartConfigAsync(
                schemaJson,
                prompt,
                dbProvider,
                request.PrefabChartType,
                currentChartJson,
                allowedColors,
                repairHint,
                token),
            result =>
            {
                var generated = FinalizeGeneratedConfig(result.Config, request.CurrentChart, prompt, allowedColors, notes: null);
                if (string.IsNullOrWhiteSpace(generated.ChartType) || string.IsNullOrWhiteSpace(generated.SqlQuery))
                {
                    return "Chart config is missing required fields (chartType, sqlQuery).";
                }

                if (TryAcceptSql(generated, schema, dbProvider, request.CurrentChart, notes: null, out var retryHint, out _))
                    return null;

                return retryHint ?? "SQL failed schema grounding.";
            },
            ct);

        var notes = new List<string>(retryNotes);
        var config = FinalizeGeneratedConfig(aiResult.Config, request.CurrentChart, prompt, allowedColors, notes);

        if (string.IsNullOrWhiteSpace(config.ChartType) || string.IsNullOrWhiteSpace(config.SqlQuery))
        {
            throw new InvalidOperationException(
                "Chart config is missing required fields (chartType, sqlQuery) after merge. " +
                $"Raw: {Truncate(aiResult.RawJson, 400)}");
        }

        if (!TryAcceptSql(config, schema, dbProvider, request.CurrentChart, notes, out var sqlError, out var accepted))
        {
            throw new InvalidOperationException(
                $"AI generated an invalid query: {sqlError}. " +
                $"chartType={config.ChartType}. SQL: {Truncate(config.SqlQuery, 400)}");
        }

        config = accepted;

        var result = await ExecuteWithSchemaRepairAsync(
            request.ConnectionId,
            userId,
            schemaJson,
            prompt,
            dbProvider,
            request.PrefabChartType,
            currentChartJson,
            allowedColors,
            schema,
            request.CurrentChart,
            config,
            aiResult,
            notes,
            ct);

        // Axes are validated against the schema above; now reconcile them with
        // the columns the query actually returned, then apply readability lint.
        if (result.Truncated)
            notes.Add("The query result was truncated at the configured row limit.");
        ChartResultNormalizer.Normalize(result.Config, result.Rows, notes);
        var allowTypeChange = request.CurrentChart is null
            && request.Mode != "prefab"
            && !ChartTypeIntent.PromptNamesChartType(request.Prompt);
        ChartLint.Apply(result.Config, result.Rows, allowTypeChange, notes);
        var shapedRows = ChartResultShaper.Shape(result.Config, result.Rows, notes);

        _audit.Record(new AuditEntry(
            AuditAction.ChartGenerated,
            userId,
            request.ConnectionId,
            null,
            null,
            result.Config.ChartType,
            result.Config.SqlQuery,
            shapedRows.Count,
            "success"));

        return new ChartConfigResponse(
            result.Config.ChartType,
            result.Config.Title,
            result.Config.XAxis,
            result.Config.YAxis,
            result.Config.Aggregation,
            result.Config.GroupBy,
            result.Config.SqlQuery,
            shapedRows,
            result.Config.StyleConfig,
            AiDebug: BuildDebug(result.AiResult, result.Config, notes),
            Warnings: result.Truncated
                ? ["The query result was truncated at the configured row limit."]
                : null,
            Truncated: result.Truncated
        );
    }

    public async Task<ChartConfigResponse> ManualAsync(GenerateChartRequest request, Guid userId, CancellationToken ct = default)
    {
        var dbProvider = await GetDbProviderAsync(request.ConnectionId, userId, ct);
        var schema = await _schemaInspector.GetTableSchemaAsync(request.ConnectionId, userId, request.TableName, ct);
        var allowedColors = await ResolveAccountColorsAsync(userId, ct);

        var schemaJson = ChartGenerationSchema.ToJson(schema, allowedColors);

        var prompt = $"Create a {request.PrefabChartType ?? "bar"} chart for this table. Use xAxis={request.Prompt ?? ""} for x-axis.";

        var (aiResult, retryNotes) = await AiGenerationRetry.RunAsync(
            (repairHint, token) => _aiService.GenerateChartConfigAsync(
                schemaJson, prompt, dbProvider, request.PrefabChartType,
                allowedColors: allowedColors, repairHint: repairHint, ct: token),
            result =>
            {
                var generated = FinalizeGeneratedConfig(result.Config, baseline: null, prompt, allowedColors, notes: null);
                if (string.IsNullOrWhiteSpace(generated.ChartType) || string.IsNullOrWhiteSpace(generated.SqlQuery))
                    return "Chart config is missing required fields (chartType, sqlQuery).";

                return TryAcceptSql(generated, schema, dbProvider, baseline: null, notes: null, out var retryHint, out _)
                    ? null
                    : retryHint ?? "SQL failed schema grounding.";
            },
            ct);

        var notes = new List<string>(retryNotes) { "Manual generate path." };
        var config = FinalizeGeneratedConfig(aiResult.Config, baseline: null, prompt, allowedColors, notes);

        if (!TryAcceptSql(config, schema, dbProvider, baseline: null, notes, out var sqlError, out var accepted))
        {
            throw new InvalidOperationException(
                $"AI generated an invalid query: {sqlError}. " +
                $"chartType={config.ChartType}. SQL: {Truncate(config.SqlQuery, 400)}");
        }

        config = accepted;

        var result = await ExecuteWithSchemaRepairAsync(
            request.ConnectionId,
            userId,
            schemaJson,
            prompt,
            dbProvider,
            request.PrefabChartType,
            currentChartJson: null,
            allowedColors,
            schema,
            baseline: null,
            config,
            aiResult,
            notes,
            ct);

        if (result.Truncated)
            notes.Add("The query result was truncated at the configured row limit.");
        ChartResultNormalizer.Normalize(result.Config, result.Rows, notes);
        ChartLint.Apply(result.Config, result.Rows, allowTypeChange: false, notes);
        var shapedRows = ChartResultShaper.Shape(result.Config, result.Rows, notes);

        _audit.Record(new AuditEntry(
            AuditAction.ChartGenerated,
            userId,
            request.ConnectionId,
            null,
            null,
            result.Config.ChartType,
            result.Config.SqlQuery,
            shapedRows.Count,
            "success"));

        return new ChartConfigResponse(
            result.Config.ChartType,
            result.Config.Title,
            result.Config.XAxis,
            result.Config.YAxis,
            result.Config.Aggregation,
            result.Config.GroupBy,
            result.Config.SqlQuery,
            shapedRows,
            result.Config.StyleConfig,
            AiDebug: BuildDebug(result.AiResult, result.Config, notes),
            Warnings: result.Truncated
                ? ["The query result was truncated at the configured row limit."]
                : null,
            Truncated: result.Truncated
        );
    }

    private static AiChartConfig FinalizeGeneratedConfig(
        AiChartConfig config,
        ChartBaseline? baseline,
        string prompt,
        IReadOnlyList<string>? allowedColors,
        List<string>? notes)
    {
        if (config.NamedColorMap is { Count: > 0 })
        {
            // Compatibility path for callers that still populate NamedColorMap.
            // Keys stay intact because they may name categories, not yAxis series.
            config.StyleConfig ??= new ChartStyleConfig();
            config.StyleConfig.Colors = null;
            config.StyleConfig.ColorsByKey = new Dictionary<string, string>(
                config.NamedColorMap,
                StringComparer.OrdinalIgnoreCase);
            config.StyleConfig.Palette = null;
            notes?.Add("Preserved named styleConfig.colors by category/series key.");
        }

        var styleHint = GeneratedChartGrounding.ValidateStyle(config, allowedColors);
        if (styleHint is not null)
            notes?.Add($"Style clamped after AI output: {styleHint}");

        if (baseline is not null)
        {
            if (string.IsNullOrWhiteSpace(config.ChartType) || string.IsNullOrWhiteSpace(config.SqlQuery))
                notes?.Add("AI omitted chartType and/or sqlQuery; filled from baseline.");

            config = ChartRefineMerger.Apply(baseline, config, prompt, allowedColors);
            if (ChartRefineMerger.IsStyleOnlyPrompt(prompt))
            {
                // Deterministic guard: a colour/label/format request must never
                // rewrite the query, even if the model returns new SQL.
                ChartRefineMerger.KeepBaselineData(config, baseline);
                notes?.Add("Style-only refinement: kept the baseline query and axes.");
            }

            config.StyleConfig = ChartStyleSanitizer.Sanitize(config.StyleConfig, config.ChartType);
            notes?.Add(
                ChartRefineMerger.RequestsStyleChange(prompt)
                    ? "Merged AI style fields (user requested a style change); params kept from baseline."
                    : "Preserved baseline style — prompt had no explicit style/colour request.");
            return config;
        }

        config.StyleConfig = ChartStyleSanitizer.Sanitize(
            ChartRefineMerger.TakeAiControlledStyleFields(config.StyleConfig, config.ChartType, allowedColors),
            config.ChartType);
        notes?.Add("First generate: colours clamped to account palette; params stripped.");
        return config;
    }

    /// <summary>
    /// Accepts SQL that is SELECT-only and grounded in the connected table schema.
    /// On refine with an unchanged chart type, falls back to baseline SQL when the
    /// model invented identifiers or mangled the query during a style-only edit.
    /// </summary>
    private bool TryAcceptSql(
        AiChartConfig config,
        TableSchema schema,
        DbProvider dbProvider,
        ChartBaseline? baseline,
        List<string>? notes,
        out string? retryHint,
        out AiChartConfig accepted)
    {
        accepted = config;
        retryHint = GeneratedChartGrounding.ValidateSqlChart(config, schema, _sqlValidator, dbProvider);
        if (retryHint is null)
            return true;

        var typeChanged = baseline is not null
            && !string.Equals(config.ChartType, baseline.ChartType, StringComparison.OrdinalIgnoreCase);

        if (baseline is not null && !typeChanged)
        {
            var baselineConfig = new AiChartConfig
            {
                ChartType = baseline.ChartType,
                Title = baseline.Title,
                XAxis = baseline.XAxis,
                YAxis = [.. baseline.YAxis],
                Aggregation = baseline.Aggregation,
                GroupBy = baseline.GroupBy,
                SqlQuery = baseline.SqlQuery,
            };

            if (GeneratedChartGrounding.ValidateSqlChart(baselineConfig, schema, _sqlValidator, dbProvider) is null)
            {
                notes?.Add(
                    $"AI SQL failed schema grounding ({retryHint}); kept baseline query fields. Rejected SQL: {Truncate(config.SqlQuery, 240)}");
                config.SqlQuery = baseline.SqlQuery;
                config.XAxis = baseline.XAxis;
                config.YAxis = [.. baseline.YAxis];
                config.Aggregation = baseline.Aggregation;
                config.GroupBy = baseline.GroupBy;
                accepted = config;
                retryHint = null;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Company palette when the user belongs to a company; otherwise theme defaults.
    /// </summary>
    private async Task<IReadOnlyList<string>> ResolveAccountColorsAsync(Guid userId, CancellationToken ct)
    {
        var companyStyle = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.Company != null ? u.Company.StyleConfig : null)
            .FirstOrDefaultAsync(ct);

        return companyStyle is null
            ? CompanyStyleSanitizer.DefaultColors
            : CompanyStyleSanitizer.ResolveColors(companyStyle);
    }

    private static AiGenerationDebug BuildDebug(
        AiChartResult aiResult,
        AiChartConfig finalConfig,
        List<string> notes) =>
        new(
            Truncate(aiResult.RawJson, 6000),
            finalConfig.ChartType,
            finalConfig.SqlQuery,
            finalConfig.StyleConfig,
            aiResult.FinishReason,
            notes);

    private static string BuildPrefabPrompt(string? chartType, string? description)
    {
        var basePrompt = $"Create a {chartType} chart for this table.";
        return string.IsNullOrWhiteSpace(description) ? basePrompt : $"{basePrompt} {description}";
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return value ?? "";
        return value.Length <= max ? value : value[..max] + "…";
    }

    private async Task<DbProvider> GetDbProviderAsync(Guid connectionId, Guid userId, CancellationToken ct)
    {
        var connection = await _access.FindViewableAsync(connectionId, userId, ct)
            ?? throw new KeyNotFoundException("Connection not found.");

        return connection.DbProvider;
    }

    private async Task<(AiChartConfig Config, AiChartResult AiResult, List<Dictionary<string, object?>> Rows, bool Truncated)> ExecuteWithSchemaRepairAsync(
        Guid connectionId,
        Guid userId,
        string schemaJson,
        string prompt,
        DbProvider dbProvider,
        string? prefabChartType,
        string? currentChartJson,
        IReadOnlyList<string>? allowedColors,
        TableSchema schema,
        ChartBaseline? baseline,
        AiChartConfig config,
        AiChartResult aiResult,
        List<string> notes,
        CancellationToken ct)
    {
        try
        {
            var (rows, truncated) = await _queryExecutor.ExecuteAsync(connectionId, userId, config.SqlQuery, ct);
            return (config, aiResult, rows, truncated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && AiGenerationRetry.IsLikelySchemaError(ex.Message))
        {
            notes.Add($"Query execution failed with a schema error; requesting one repair. {ex.Message}");
            var repaired = await _aiService.GenerateChartConfigAsync(
                schemaJson,
                prompt,
                dbProvider,
                prefabChartType,
                currentChartJson,
                allowedColors,
                repairHint: ex.Message,
                ct);

            config = FinalizeGeneratedConfig(repaired.Config, baseline, prompt, allowedColors, notes);
            if (!TryAcceptSql(config, schema, dbProvider, baseline, notes, out var sqlError, out var accepted))
            {
                throw new InvalidOperationException(
                    $"AI generated an invalid query after execution repair: {sqlError}. " +
                    $"Original execution error: {ex.Message}. SQL: {Truncate(config.SqlQuery, 400)}");
            }

            var (rows, truncated) = await _queryExecutor.ExecuteAsync(connectionId, userId, accepted.SqlQuery, ct);
            return (accepted, repaired, rows, truncated);
        }
    }
}
