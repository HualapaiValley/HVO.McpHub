using HVO.McpHub.Abstractions;

namespace HVO.McpHub.Provider.Weather;

public interface IWeatherApiClient
{
    Task<CurrentWeatherResponse> GetCurrentAsync(CancellationToken cancellationToken);

    Task<WeatherHighsLowsResponse> GetHighsLowsAsync(
        string? start, string? end, string? stationId, CancellationToken cancellationToken);

    Task<WeatherHourlyResponse[]> GetHourlyAsync(
        string? start, string? end, string? stationId, int limit, CancellationToken cancellationToken);

    ValueTask<ProviderHealth> ProbeAsync(CancellationToken cancellationToken);
}

internal sealed class WeatherApiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
