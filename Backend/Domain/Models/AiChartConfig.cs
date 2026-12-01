using System.Text.Json.Serialization;
using Domain.Charts;

namespace Domain.Models;

public class AiChartConfig
{
    [JsonPropertyName("chartType")]
    public string ChartType { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("xAxis")]
    public string XAxis { get; set; } = string.Empty;

    [JsonPropertyName("yAxis")]
    public List<string> YAxis { get; set; } = [];

    [JsonPropertyName("aggregation")]
    public string Aggregation { get; set; } = "none";

    [JsonPropertyName("groupBy")]
    public string? GroupBy { get; set; }

    [JsonPropertyName("sqlQuery")]
    public string SqlQuery { get; set; } = string.Empty;

    /// <summary>Structured query returned instead of SQL for uploaded data (collections).</summary>
    [JsonPropertyName("dataModel")]
    public DataQueryModel? DataModel { get; set; }

    /// <summary>Presentation the model picked; sanitized against the catalog before use.</summary>
    [JsonPropertyName("styleConfig")]
    public ChartStyleConfig? StyleConfig { get; set; }

    /// <summary>
    /// Legacy compatibility hook for callers that provide a name→colour map
    /// separately from <c>StyleConfig.ColorsByKey</c>. Parsed AI responses put
    /// object-shaped colours directly in <c>StyleConfig.ColorsByKey</c>.
    /// Not part of the API wire format.
    /// </summary>
    [JsonIgnore]
    public Dictionary<string, string>? NamedColorMap { get; set; }
}
