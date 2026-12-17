using System.Collections;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Host;
using HVO.McpHub.Provider.Weather;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace HVO.McpHub.UnitTests;

public sealed class WeatherProviderTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("weather.example", false)]
    [InlineData("https://weather.example", true)]
    [InlineData("http://weather.example/base/", true)]
    [InlineData("https://@weather.example", false)]
    [InlineData("https://name:password@weather.example", false)]
    [InlineData("ftp://weather.example", false)]
    [InlineData("https://weather.example?key=value", false)]
    [InlineData("https://weather.example/#fragment", false)]
    public void BaseUrlRequiresAnAbsoluteHttpOriginWithoutCredentials(string? url, bool valid) =>
        Assert.Equal(valid, new WeatherProviderOptions { BaseUrl = url }.HasValidBaseUrl());

    [Theory]
    [InlineData(false, null, 10, null, true)]
    [InlineData(true, null, 10, null, false)]
    [InlineData(true, "https://weather.example", 0, null, false)]
    [InlineData(true, "https://weather.example", 1, null, true)]
    [InlineData(true, "https://weather.example", 60, null, true)]
    [InlineData(true, "https://weather.example", 61, null, false)]
    [InlineData(true, "https://weather.example", 10, "invalid\r\nheader", false)]
    public void RegistrationBindsAndValidatesWeatherOptions(bool enabled, string? url, int timeout, string? key, bool valid)
    {
        var options = new ConfigurationManager
        {
            ["Providers:Weather:Enabled"] = enabled.ToString(),
            ["Providers:Weather:BaseUrl"] = url,
            ["Providers:Weather:TimeoutSeconds"] = timeout.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Providers:Weather:ApiKey"] = key
        };
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(options);
        WeatherProviderModule.Register(services.AddMcpServer());
        using var provider = services.BuildServiceProvider();
        var configured = provider.GetRequiredService<IOptions<WeatherProviderOptions>>();
        if (valid)
        {
            Assert.Equal(timeout, configured.Value.TimeoutSeconds);
        }
        else
        {
            var error = Assert.Throws<OptionsValidationException>(() => configured.Value);
            Assert.True(key is null || !error.Message.Contains(key, StringComparison.Ordinal),
                "Options validation exposed the configured key.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApiKeyHeaderUsesResolvedFileSecretWhenConfigured(bool useFile)
    {
        var directory = Directory.CreateTempSubdirectory("mcp-weather-unit-");
        try
        {
            var configuration = new ConfigurationManager { ["Secrets:Directory"] = directory.FullName };
            var key = useFile ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : null;
            if (useFile)
            {
                const string fileName = "weather-key";
                configuration["Providers:Weather:ApiKeyFile"] = Path.Combine(directory.FullName, fileName);
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, fileName), key + "\r\n");
            }

            configuration.AddFileSecrets(new Hashtable(), new Dictionary<string, string>
            {
                ["Providers:Weather:ApiKeyFile"] = "Providers__Weather__ApiKey"
            });
            var options = configuration.GetSection(WeatherProviderOptions.SectionName).Get<WeatherProviderOptions>() ?? new();
            options.BaseUrl = "https://weather.example";
            options.Enabled = true;
            using var handler = new StubHandler(request =>
            {
                var resolved = request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null;
                Assert.True(resolved == key, "The request did not use the expected API key configuration.");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            });
            var client = new HvoWebSiteWeatherClient(new StubFactory(handler), Options.Create(options));
            Assert.Empty(await client.GetHourlyAsync(null, null, null, 25, CancellationToken.None));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CurrentWeatherPreservesNullsAndKeepsMachineNameOutOfToolOutput()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"timestamp":"2026-01-02T03:04:06Z","machineName":"upstream-fixture",
                 "current":{"recordDateTime":"2026-01-02T03:04:05Z","outsideTemperature":null,
                  "outsideHumidity":null,"windSpeed":null,"barometer":29.98,"sunriseTime":"06:40:30"},
                 "todaysExtremes":{"barometer":{"high":30.01,"highTime":"2026-01-02T02:00:00Z"}}}
                """)
        });
        var result = await WeatherTools.GetCurrent(Client(handler), new FixedClock(), CancellationToken.None);
        Assert.NotEqual(true, result.IsError);
        using var json = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(
            Assert.Single(result.Content)).Text);
        var current = json.RootElement.GetProperty("current");
        foreach (var field in new[] { "outsideTemperature", "outsideHumidity", "windSpeed", "insideTemperature" })
        {
            Assert.Equal(JsonValueKind.Null, current.GetProperty(field).ValueKind);
        }

        Assert.Equal(29.98m, current.GetProperty("barometer").GetDecimal());
        Assert.Equal("06:40:30", current.GetProperty("sunriseTime").GetString());
        Assert.Equal(30.01m, json.RootElement.GetProperty("todaysExtremes").GetProperty("barometer").GetProperty("high").GetDecimal());
        var observation = json.RootElement.GetProperty("observation");
        Assert.Equal(60, observation.GetProperty("ageSeconds").GetDouble());
        Assert.Equal("fresh", observation.GetProperty("freshness").GetString());
        Assert.False(json.RootElement.TryGetProperty("machineName", out _));
    }

    [Fact]
    public async Task HistoryEscapesOffsetStationAndPreservesSingleBound()
    {
        using var handler = new StubHandler(request =>
        {
            Assert.Equal("/base/api/v1/weather/hourly/recent?start=2026-01-02T03%3A04%3A05%2B05%3A30&stationId=A%26B%2BC%20%2F&limit=168",
                request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        });
        Assert.Empty(await Client(handler).GetHourlyAsync("2026-01-02T03:04:05+05:30", null, "A&B+C /", 168,
            CancellationToken.None));
    }

    [Theory]
    [InlineData("2026-01-02T03:00:00", null, 25)]
    [InlineData("2026-01-02", null, 25)]
    [InlineData("invalid", null, 25)]
    [InlineData("2026-01-02T03:00:00Z", "2026-01-02T04:00:00+02:00", 25)]
    [InlineData("2026-01-02T03:00:00Z", "2026-01-02T04:00:00+01:00", 25)]
    [InlineData("2026-01-02T03:00:00Z", "2026-01-03T03:00:01Z", 25)]
    [InlineData("9999-12-31T08:00:00Z", null, 25)]
    [InlineData(null, "0001-01-01T08:00:00Z", 25)]
    [InlineData(null, null, 0)]
    [InlineData(null, null, 169)]
    public async Task InvalidHistoryInputsFailBeforeSending(string? start, string? end, int limit)
    {
        using var handler = new StubHandler(_ => throw new InvalidOperationException("Unexpected upstream request."));
        var result = await WeatherTools.GetHourly(Client(handler), CancellationToken.None, start, end, limit: limit);
        Assert.True(result.IsError);
        Assert.Contains("invalid_request", JsonSerializer.Serialize(result.StructuredContent));
    }

    [Fact]
    public void ExactlyTwentyFourElapsedHoursAreAllowedAcrossOffsets()
    {
        var result = WeatherHistoryQuery.Build("history", "2026-01-02T04:00:00+01:00", "2026-01-03T04:30:00+01:30", null, 1);
        Assert.Contains("limit=1", result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulResponseSizeIsCappedWithOrWithoutContentLength(bool chunked)
    {
        using var handler = new StubHandler(_ =>
        {
            var bytes = new byte[HvoWebSiteWeatherClient.MaxResponseBytes + 1];
            HttpContent content = chunked ? new StreamContent(new UnseekableStream(bytes)) : new ByteArrayContent(bytes);
            content.Headers.ContentType = new("application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var client = Client(handler);
        var error = await Assert.ThrowsAsync<WeatherApiException>(() => client.GetCurrentAsync(CancellationToken.None));
        Assert.Equal("response_too_large", error.Code);
        Assert.Equal(new(ProviderHealthStatus.Degraded, "upstream_invalid_response"), await client.ProbeAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request")]
    [InlineData(HttpStatusCode.NotFound, "not_found")]
    [InlineData(HttpStatusCode.InternalServerError, "upstream_error")]
    [InlineData(HttpStatusCode.OK, "invalid_response")]
    public async Task StatusAndMalformedJsonErrorsDiscardUntrustedContents(HttpStatusCode status, string code)
    {
        const string detail = "untrusted diagnostic payload";
        using var handler = new StubHandler(_ => new HttpResponseMessage(status)
        {
            ReasonPhrase = detail,
            Content = new StringContent(detail)
        });
        var error = await Assert.ThrowsAsync<WeatherApiException>(() => Client(handler).GetCurrentAsync(CancellationToken.None));
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain(detail, error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task UnreachableClientReturnsSanitizedErrorAndDegradesProvider()
    {
        const string detail = "untrusted connection details";
        using var handler = new StubHandler(_ => throw new HttpRequestException(detail));
        var client = Client(handler);
        var error = await Assert.ThrowsAsync<WeatherApiException>(() => client.GetCurrentAsync(CancellationToken.None));
        Assert.Equal("upstream_unavailable", error.Code);
        Assert.DoesNotContain(detail, error.Message);
        Assert.Equal(new(ProviderHealthStatus.Degraded, "upstream_unavailable"), await client.ProbeAsync(CancellationToken.None));
    }

    private const string CurrentPayload =
        """{"timestamp":"2026-01-02T03:04:06Z","current":{"recordDateTime":"2026-01-02T03:04:05Z","outsideTemperature":null,"barometer":29.98}}""";
    private const string NoObservationsProblem =
        """{"title":"Current Weather Data Not Found","status":404,"detail":"Ignored upstream detail"}""";

    [Theory]
    [InlineData(HttpStatusCode.OK, "application/json", CurrentPayload, ProviderHealthStatus.Healthy, "reachable")]
    [InlineData(HttpStatusCode.NotFound, "application/problem+json", NoObservationsProblem, ProviderHealthStatus.Healthy, "reachable")]
    [InlineData(HttpStatusCode.NotFound, "application/json", NoObservationsProblem, ProviderHealthStatus.Healthy, "reachable")]
    [InlineData(HttpStatusCode.OK, "text/html", "<html>Fallback</html>", ProviderHealthStatus.Degraded, "upstream_invalid_response")]
    [InlineData(HttpStatusCode.OK, "text/plain", CurrentPayload, ProviderHealthStatus.Degraded, "upstream_invalid_response")]
    [InlineData(HttpStatusCode.OK, "application/json", """{"status":"ok"}""", ProviderHealthStatus.Degraded, "upstream_invalid_response")]
    [InlineData(HttpStatusCode.OK, "application/json", """{"timestamp":"2026-01-02T03:04:06Z","current":null}""",
        ProviderHealthStatus.Degraded, "upstream_invalid_response")]
    [InlineData(HttpStatusCode.NotFound, "text/html", "<html>Not found</html>", ProviderHealthStatus.Degraded, "upstream_invalid_response")]
    [InlineData(HttpStatusCode.NotFound, "application/problem+json", """{"title":"Not Found","status":404}""",
        ProviderHealthStatus.Degraded, "upstream_invalid_response")]
    [InlineData(HttpStatusCode.Unauthorized, "text/html", "Untrusted response", ProviderHealthStatus.Degraded, "upstream_rejected")]
    [InlineData(HttpStatusCode.Forbidden, "text/html", "Untrusted response", ProviderHealthStatus.Degraded, "upstream_rejected")]
    [InlineData(HttpStatusCode.NoContent, "application/json", "", ProviderHealthStatus.Degraded, "upstream_unavailable")]
    [InlineData(HttpStatusCode.InternalServerError, "text/html", "Untrusted response", ProviderHealthStatus.Degraded, "upstream_unavailable")]
    public async Task ProbeValidatesCurrentWeatherHttpResponses(
        HttpStatusCode status, string mediaType, string body, ProviderHealthStatus health, string summary)
    {
        using var handler = new StubHandler(request =>
        {
            Assert.Equal("/base/api/v1/weather/current", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        });
        Assert.Equal(new(health, summary), await Client(handler).ProbeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DisabledProbeMakesNoRequests()
    {
        using var handler = new StubHandler(_ => throw new InvalidOperationException("Unexpected upstream request."));
        Assert.Equal(new(ProviderHealthStatus.Healthy, "disabled"), await Client(handler, enabled: false).ProbeAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"id":1,"periodStart":"2026-01-02T03:00:00Z","avgTemperatureF":1e309,"stationId":"untrusted detail"}]""")]
    [InlineData("""[{"id":1,"periodStart":"2026-01-02T03:00:00Z","maxUvIndex":-1e309}]""")]
    public async Task InvalidHourlyRowsReturnSanitizedToolErrors(string body)
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });

        var result = await WeatherTools.GetHourly(Client(handler), CancellationToken.None);

        Assert.True(result.IsError);
        var structured = JsonSerializer.SerializeToElement(result.StructuredContent);
        Assert.Equal("invalid_response", structured.GetProperty("code").GetString());
        var text = Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("The weather API returned an invalid response.", text);
        Assert.Equal(text, structured.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CallerCancellationIsPropagated()
    {
        using var handler = new StubHandler(_ => throw new OperationCanceledException());
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).GetCurrentAsync(caller.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).ProbeAsync(caller.Token).AsTask());
    }

    private static HvoWebSiteWeatherClient Client(HttpMessageHandler handler, bool enabled = true) =>
        new(new StubFactory(handler), Options.Create(new WeatherProviderOptions
        {
            BaseUrl = "https://weather.example/base",
            Enabled = enabled
        }));

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 2, 3, 5, 5, TimeSpan.Zero);
    }

    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
