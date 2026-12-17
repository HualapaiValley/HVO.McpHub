using System.Net;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.McpHub.Provider.Weather;

internal sealed class HvoWebSiteWeatherClient(IHttpClientFactory clients, IOptions<WeatherProviderOptions> options)
    : IWeatherApiClient
{
    internal const string ClientName = "Weather";
    internal const int MaxResponseBytes = 256 * 1024;
    private const string CurrentPath = "api/v1/weather/current";
    private const string HighsLowsPath = "api/v1/weather/highs-lows";
    private const string HourlyPath = "api/v1/weather/hourly/recent";
    private static readonly ProviderHealth InvalidProbeResponse =
        new(ProviderHealthStatus.Degraded, "upstream_invalid_response");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };
    private readonly WeatherProviderOptions _options = options.Value;

    internal static HttpClientHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    };

    public Task<CurrentWeatherResponse> GetCurrentAsync(CancellationToken cancellationToken) =>
        GetAsync<CurrentWeatherResponse>(CurrentPath, cancellationToken);

    public Task<WeatherHighsLowsResponse> GetHighsLowsAsync(
        string? start, string? end, string? stationId, CancellationToken cancellationToken) =>
        GetAsync<WeatherHighsLowsResponse>(WeatherHistoryQuery.Build(HighsLowsPath, start, end, stationId), cancellationToken);

    public async Task<WeatherHourlyResponse[]> GetHourlyAsync(
        string? start, string? end, string? stationId, int limit, CancellationToken cancellationToken)
    {
        var path = WeatherHistoryQuery.Build(HourlyPath, start, end, stationId, limit);
        var hours = await GetAsync<WeatherHourlyResponse[]>(path, cancellationToken);
        // System.Text.Json does not enforce array element nullability and can read numeric overflow as infinity.
        if (hours.Any(hour => hour is null || !hour.HasFiniteSensorValues()))
        {
            throw InvalidResponse();
        }

        return hours;
    }

    public async ValueTask<ProviderHealth> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return new(ProviderHealthStatus.Healthy, "disabled");
        }

        try
        {
            using var client = clients.CreateClient(ClientName);
            using var timeout = CreateDeadline(Math.Min(_options.TimeoutSeconds, 2), cancellationToken);
            using var response = await SendAsync(client, CurrentPath, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new(ProviderHealthStatus.Degraded, "upstream_rejected");
            }

            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotFound))
            {
                return new(ProviderHealthStatus.Degraded, "upstream_unavailable");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
                !(mediaType is not null && mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
                    mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            {
                return InvalidProbeResponse;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                await ReadPayloadAsync<CurrentWeatherResponse>(response.Content, timeout.Token);
            }
            else
            {
                var problem = await ReadPayloadAsync<WeatherProblem>(response.Content, timeout.Token);
                if (problem.Title != "Current Weather Data Not Found")
                {
                    return InvalidProbeResponse;
                }
            }

            return new(ProviderHealthStatus.Healthy, "reachable");
        }
        catch (Exception error) when (error is JsonException or
            HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded })
        {
            return InvalidProbeResponse;
        }
        catch (Exception error) when (error is HttpRequestException or IOException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(ProviderHealthStatus.Degraded, "upstream_unavailable");
        }
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        if (!_options.Enabled)
        {
            throw new WeatherApiException("provider_disabled", "The Weather provider is disabled.");
        }

        try
        {
            using var client = clients.CreateClient(ClientName);
            using var timeout = CreateDeadline(_options.TimeoutSeconds, cancellationToken);
            using var response = await SendAsync(client, path, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw response.StatusCode switch
                {
                    HttpStatusCode.BadRequest => new WeatherApiException("invalid_request", "The weather API rejected the query."),
                    HttpStatusCode.NotFound => new WeatherApiException("not_found", "No weather observations were found."),
                    _ => new WeatherApiException("upstream_error", "The weather API returned an unsuccessful response.")
                };
            }

            return await ReadPayloadAsync<T>(response.Content, timeout.Token);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new WeatherApiException("response_too_large", "The weather API response exceeded the size limit.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new WeatherApiException("upstream_unavailable", "The weather API is unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WeatherApiException("upstream_timeout", "The weather API did not respond in time.");
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static async Task<T> ReadPayloadAsync<T>(HttpContent content, CancellationToken cancellationToken) where T : class
    {
        // This also enforces the limit when Content-Length is missing or a response uses chunks.
        await content.LoadIntoBufferAsync(MaxResponseBytes, cancellationToken);
        await using var body = await content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(body, Json, cancellationToken) ?? throw new JsonException();
    }

    private static WeatherApiException InvalidResponse() =>
        new("invalid_response", "The weather API returned an invalid response.");

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        var uri = new Uri(new Uri(_options.BaseUrl!.TrimEnd('/') + "/"), path);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (_options.HasApiKey)
        {
            request.Headers.Add("X-Api-Key", _options.ApiKey);
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static CancellationTokenSource CreateDeadline(int seconds, CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timeout;
    }

    private sealed record WeatherProblem(string? Title = null);
}
