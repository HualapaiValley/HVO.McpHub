using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HVO.McpHub.Provider.Weather;

internal sealed class WeatherTools
{
    internal const string CurrentName = "weather_get_current";
    internal const string HighsLowsName = "weather_get_highs_lows";
    internal const string HourlyName = "weather_get_hourly";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = CurrentName, ReadOnly = true)]
    [Description("Returns current weather conditions, observation freshness, and today's extremes.")]
    public static Task<CallToolResult> GetCurrent(IWeatherApiClient client, TimeProvider clock, CancellationToken cancellationToken) =>
        RunAsync(async () =>
        {
            var weather = await client.GetCurrentAsync(cancellationToken);
            var observedAt = weather.Current.RecordDateTime;
            var age = observedAt is { } timestamp ? clock.GetUtcNow() - timestamp : (TimeSpan?)null;
            return new
            {
                weather.Timestamp,
                weather.Current,
                weather.TodaysExtremes,
                Observation = new
                {
                    RecordDateTime = observedAt,
                    AgeSeconds = age?.TotalSeconds,
                    Freshness = age switch
                    {
                        null => "unknown",
                        { Ticks: < 0 } => "future",
                        _ => age <= TimeSpan.FromMinutes(10) ? "fresh" : "stale"
                    }
                }
            };
        });

    [McpServerTool(Name = HighsLowsName, ReadOnly = true)]
    [Description("Returns weather highs and lows for a half-open window of up to 24 hours.")]
    public static Task<CallToolResult> GetHighsLows(
        IWeatherApiClient client, CancellationToken cancellationToken,
        [Description("Inclusive ISO 8601 start with Z or a UTC offset.")] string? start = null,
        [Description("Exclusive ISO 8601 end with Z or a UTC offset.")] string? end = null,
        [Description("Optional weather station ID.")] string? stationId = null) =>
        RunAsync(() => client.GetHighsLowsAsync(start, end, stationId, cancellationToken));

    [McpServerTool(Name = HourlyName, ReadOnly = true)]
    [Description("Returns hourly weather summaries, newest first, for a window of up to 24 hours.")]
    public static Task<CallToolResult> GetHourly(
        IWeatherApiClient client, CancellationToken cancellationToken,
        [Description("Inclusive ISO 8601 start with Z or a UTC offset.")] string? start = null,
        [Description("Exclusive ISO 8601 end with Z or a UTC offset.")] string? end = null,
        [Description("Optional weather station ID.")] string? stationId = null,
        [Description("Maximum number of hourly summaries, from 1 to 168.")] int limit = 25) =>
        RunAsync(async () => new { Hours = await client.GetHourlyAsync(start, end, stationId, limit, cancellationToken) });

    private static async Task<CallToolResult> RunAsync<T>(Func<Task<T>> run)
    {
        try
        {
            var result = JsonSerializer.SerializeToElement(await run(), Json);
            return new CallToolResult
            {
                StructuredContent = result,
                Content = [new TextContentBlock { Text = result.GetRawText() }]
            };
        }
        catch (WeatherApiException error)
        {
            return new CallToolResult
            {
                IsError = true,
                StructuredContent = JsonSerializer.SerializeToElement(new { error.Code, error.Message }, Json),
                Content = [new TextContentBlock { Text = error.Message }]
            };
        }
    }
}
