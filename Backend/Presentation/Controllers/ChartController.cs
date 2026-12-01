using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.DTos.Request;
using Application.DTos.Response;
using Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Presentation.Middleware;

namespace Presentation.Controllers;

[ApiController]
[Route("api/charts")]
[Authorize]
[RequireActiveSubscription]
public class ChartController : ControllerBase
{
    private readonly IChartService _chartService;

    public ChartController(IChartService chartService)
    {
        _chartService = chartService;
    }

    [HttpPost]
    public async Task<IActionResult> Save([FromBody] SaveChartRequest request, CancellationToken ct)
    {
        var userId = GetUserId();
        var response = await _chartService.SaveChartAsync(userId, request, ct);
        return Ok(response);
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var userId = GetUserId();
        var charts = await _chartService.GetChartsAsync(userId, ct);
        return Ok(charts);
    }

    /// <summary>Chart types, variants and adjustable parameters the UI can offer.</summary>
    [HttpGet("catalog")]
    public IActionResult GetCatalog() => Ok(_chartService.GetCatalog());

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        var chart = await _chartService.GetChartAsync(id, userId, ct);
        return Ok(chart);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateChartRequest request, CancellationToken ct)
    {
        var userId = GetUserId();
        var chart = await _chartService.UpdateChartAsync(id, userId, request, ct);
        return Ok(chart);
    }

    /// <summary>Updates presentation only; query and axes stay untouched.</summary>
    [HttpPut("{id:guid}/style")]
    public async Task<IActionResult> UpdateStyle(
        Guid id,
        [FromBody] UpdateChartStyleRequest request,
        CancellationToken ct)
    {
        var userId = GetUserId();
        var chart = await _chartService.UpdateChartStyleAsync(id, userId, request, ct);
        return Ok(chart);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        await _chartService.DeleteChartAsync(id, userId, ct);
        return NoContent();
    }

    /// <summary>Moves a chart into a folder, or unfiles it when folderId is null.</summary>
    [HttpPut("{id:guid}/folder")]
    public async Task<IActionResult> MoveToFolder(Guid id, [FromBody] MoveChartRequest request, CancellationToken ct)
    {
        var userId = GetUserId();
        await _chartService.MoveChartAsync(id, userId, request.FolderId, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/execute")]
    [EnableRateLimiting("chart-refresh")]
    public async Task<IActionResult> Execute(
        Guid id,
        [FromQuery] bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _chartService.ExecuteChartAsync(id, userId, forceRefresh, ct);

        Response.Headers.CacheControl = "private, no-cache";
        if (result.DataUpdatedAt is { } updatedAt)
        {
            var etag = CreateETag(result, updatedAt);
            Response.Headers.ETag = etag;

            var ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
            if (ifNoneMatch
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains(etag, StringComparer.Ordinal))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }

        return Ok(result);
    }

    private static string CreateETag(ChartConfigResponse result, DateTimeOffset updatedAt)
    {
        // DataUpdatedAt versions the cached rows. The response also depends on
        // presentation and shaping configuration, which can change without
        // rerunning SQL, so both parts must participate in the validator.
        var configuration = JsonSerializer.Serialize(new
        {
            result.ChartType,
            result.Title,
            result.XAxis,
            result.YAxis,
            result.Aggregation,
            result.GroupBy,
            result.SqlQuery,
            result.StyleConfig,
            result.DataModel,
        });
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{updatedAt.UtcTicks}:{configuration}"));
        return $"\"{Convert.ToHexString(hash).ToLowerInvariant()}\"";
    }

    private Guid GetUserId()
    {
        var userId = User.FindFirst("userId")?.Value;
        if (userId is null || !Guid.TryParse(userId, out var parsed))
            throw new UnauthorizedAccessException("User ID not found in token.");
        return parsed;
    }
}
