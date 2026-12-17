using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HVO.McpHub.IntegrationTests;

public sealed partial class HubSecurityTests
{
    private const string CurrentTool = "weather_get_current";
    private const string HighsLowsTool = "weather_get_highs_lows";
    private const string HourlyTool = "weather_get_hourly";
    private const string CurrentWeatherPath = "/api/v1/weather/current";
    private const string HighsLowsPath = "/api/v1/weather/highs-lows";
    private const string HourlyWeatherPath = "/api/v1/weather/hourly/recent";

    [Theory]
    [InlineData("omitted")]
    [InlineData("inline")]
    [InlineData("file")]
    public async Task WeatherToolsAuthenticateAndAuthorizeBeforeCallingUpstream(string keySource)
    {
        var key = keySource == "omitted" ? null : Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var inlineKey = keySource == "file" ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : key;
        var requests = new ConcurrentQueue<(string Path, string Query, string? Key)>();
        await using var upstream = await StartLoopbackUpstream(async context =>
        {
            requests.Enqueue((context.Request.Path.Value!, context.Request.QueryString.Value!,
                context.Request.Headers["X-Api-Key"].FirstOrDefault()));
            var body = context.Request.Path.Value switch
            {
                CurrentWeatherPath => """
                    {"timestamp":"2026-01-02T03:04:06Z","machineName":"upstream-fixture",
                     "current":{"recordDateTime":"2026-01-02T03:04:05Z","outsideTemperature":null,
                                "outsideHumidity":null,"windSpeed":null,"barometer":30.03},
                     "todaysExtremes":{"barometer":{"high":30.05}}}
                    """,
                HighsLowsPath => """
                    {"timestamp":"2026-01-03T03:00:00Z",
                     "dateRange":{"start":"2026-01-02T03:00:00Z","end":"2026-01-03T03:00:00Z"},
                     "data":{"startRecordDateTime":"2026-01-02T03:04:05Z","endRecordDateTime":"2026-01-03T02:58:00Z",
                             "outsideTemperatureHigh":null,"barometerHigh":30.05}}
                    """,
                HourlyWeatherPath => """
                    [{"id":542,"stationId":"station+a","periodStart":"2026-01-02T03:00:00Z","avgTemperatureF":null,
                      "avgBarometricPressureInHg":30.02}]
                    """,
                _ => throw new InvalidOperationException("Unexpected fixture route.")
            };
            await context.Response.WriteAsync(body);
        });

        using var secrets = new TestDirectory("mcp-weather-");
        const string fileName = "weather-key";
        if (keySource == "file")
        {
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, fileName), key + "\r\n");
        }

        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureWeather(builder, upstream);
            builder.Configuration["Providers:Weather:ApiKey"] = inlineKey;
            if (keySource == "file")
            {
                builder.Configuration["Providers:Weather:ApiKeyFile"] = fileName;
            }
        });
        await app.StartAsync();
        var logs = CaptureLogs(app.Services);
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        var token = keycloak.CreateToken();
        var deniedToken = keycloak.CreateToken(HvoScopes.CamerasRead);

        await AssertChallenge(client, null);
        foreach (var name in new[] { CurrentTool, HighsLowsTool, HourlyTool })
        {
            await AssertScopeDenied(client, deniedToken, name);
        }

        using var list = await SendMcp(client, token, "tools/list");
        var tools = (await ReadRpc(list)).GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!);
        Assert.Contains(CurrentTool, tools.Keys);
        Assert.Contains(HighsLowsTool, tools.Keys);
        var hourlyParameters = tools[HourlyTool].GetProperty("inputSchema").GetProperty("properties");
        Assert.Equal(25, hourlyParameters.GetProperty("limit").GetProperty("default").GetInt32());
        Assert.False(hourlyParameters.TryGetProperty("client", out _));
        Assert.Empty(requests);

        var current = SuccessfulWeather(await CallTool(client, token, CurrentTool));
        Assert.Equal(30.03m, current.GetProperty("current").GetProperty("barometer").GetDecimal());
        Assert.Equal(JsonValueKind.Null, current.GetProperty("current").GetProperty("outsideTemperature").ValueKind);
        Assert.Equal(JsonValueKind.Null, current.GetProperty("current").GetProperty("windSpeed").ValueKind);
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:04:05Z"),
            current.GetProperty("observation").GetProperty("recordDateTime").GetDateTimeOffset());
        Assert.Equal(30.05m, current.GetProperty("todaysExtremes").GetProperty("barometer").GetProperty("high").GetDecimal());
        var highsLows = SuccessfulWeather(await CallTool(client, token, HighsLowsTool,
            new { start = "2026-01-02T08:30:00+05:30", end = "2026-01-03T03:00:00Z" }));
        Assert.Equal(30.05m, highsLows.GetProperty("data").GetProperty("barometerHigh").GetDecimal());
        Assert.Equal(JsonValueKind.Null, highsLows.GetProperty("data").GetProperty("outsideTemperatureHigh").ValueKind);
        var hours = SuccessfulWeather(await CallTool(client, token, HourlyTool, new { stationId = "station+a" }));
        Assert.Equal(542, hours.GetProperty("hours")[0].GetProperty("id").GetInt64());
        Assert.Equal(JsonValueKind.Null, hours.GetProperty("hours")[0].GetProperty("avgTemperatureF").ValueKind);

        Assert.Equal(new[] { CurrentWeatherPath, HighsLowsPath, HourlyWeatherPath }, requests.Select(request => request.Path));
        Assert.Contains("%2B05%3A30", requests.ElementAt(1).Query);
        Assert.Equal("?stationId=station%2Ba&limit=25", requests.Last().Query);
        Assert.All(requests, request => Assert.True(request.Key == key, "The upstream key did not match its configuration."));

        var events = logs.Lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var denied = events.Where(entry => entry.GetProperty("eventId").GetInt32() == ToolAuthorization.AuditEvent.Id)
            .Select(entry => entry.GetProperty("fields"))
            .Where(fields => fields.GetProperty("Decision").GetString() == "deny")
            .ToArray();
        var outcomes = events.Where(entry => entry.GetProperty("eventId").GetInt32() == ToolAuthorization.OutcomeEvent.Id)
            .Select(entry => entry.GetProperty("fields")).ToArray();
        Assert.Equal(new[] { CurrentTool, HighsLowsTool, HourlyTool }, denied.Select(fields => fields.GetProperty("ToolName").GetString()));
        Assert.Equal(new[] { CurrentTool, HighsLowsTool, HourlyTool }, outcomes.Select(fields => fields.GetProperty("ToolName").GetString()));
        Assert.All(denied.Concat(outcomes), fields =>
            Assert.Equal(KeycloakFixture.Caller, fields.GetProperty("Caller").GetString()));
        Assert.All(outcomes, fields => Assert.Equal("success", fields.GetProperty("Outcome").GetString()));
        AssertNoValues(logs.Lines, key, inlineKey, token, deniedToken);
    }

    [Fact]
    public async Task DisabledWeatherStillRequiresScopeAndMakesNoUpstreamRequests()
    {
        var requestCount = 0;
        await using var upstream = await StartLoopbackUpstream(context =>
        {
            Interlocked.Increment(ref requestCount);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        });
        using var secrets = new TestDirectory("mcp-weather-disabled-");
        await using var app = CreateKestrelApp(secrets.FullName, builder =>
            builder.Configuration["Providers:Weather:BaseUrl"] = upstream.Urls.Single());
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        var deniedToken = keycloak.CreateToken(HvoScopes.CamerasRead);
        var authorizedToken = keycloak.CreateToken();

        foreach (var tool in new[] { CurrentTool, HighsLowsTool, HourlyTool })
        {
            await AssertScopeDenied(client, deniedToken, tool);
            WeatherError(await CallTool(client, authorizedToken, tool), "provider_disabled");
        }

        Assert.Equal(0, Volatile.Read(ref requestCount));
    }

    [Fact]
    public async Task WeatherToolErrorsAreStructuredAndEmptyHourlySucceeds()
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        using var secrets = new TestDirectory("mcp-weather-errors-");
        var requests = new ConcurrentQueue<string>();
        await using var upstream = await StartLoopbackUpstream(async context =>
        {
            requests.Enqueue(context.Request.Path.Value!);
            switch (context.Request.Path.Value)
            {
                case CurrentWeatherPath:
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    break;
                case HighsLowsPath:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                case HourlyWeatherPath when context.Request.Query["stationId"] == "timeout":
                    await context.Response.WriteAsync("[");
                    await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                    return;
                case HourlyWeatherPath when context.Request.Query["stationId"] == "invalid":
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                case HourlyWeatherPath:
                    await context.Response.WriteAsync("[]");
                    return;
                default:
                    throw new InvalidOperationException("Unexpected fixture route.");
            }

            await context.Response.WriteAsync(key);
        });

        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureWeather(builder, upstream);
            builder.Configuration["Providers:Weather:ApiKey"] = key;
            builder.Configuration["Providers:Weather:TimeoutSeconds"] = "1";
        });
        await app.StartAsync();
        var logs = CaptureLogs(app.Services);
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        var token = keycloak.CreateToken();
        WeatherError(await CallTool(client, token, CurrentTool), "upstream_error", key);
        WeatherError(await CallTool(client, token, HighsLowsTool), "not_found", key);
        WeatherError(await CallTool(client, token, HourlyTool, new { stationId = "invalid" }), "invalid_request", key);
        WeatherError(await CallTool(client, token, HourlyTool, new { stationId = "timeout" }), "upstream_timeout", key);
        Assert.Empty(SuccessfulWeather(await CallTool(client, token, HourlyTool)).GetProperty("hours").EnumerateArray());
        Assert.Equal(5, requests.Count);
        WeatherError(await CallTool(client, token, HourlyTool, new { limit = 169 }), "invalid_request", key);
        Assert.Equal(5, requests.Count);
        await upstream.StopAsync();
        WeatherError(await CallTool(client, token, CurrentTool), "upstream_unavailable", key);
        AssertNoValues(logs.Lines, key, token);
        Assert.Contains(logs.Lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)),
            entry => entry.GetProperty("eventId").GetInt32() == ToolAuthorization.OutcomeEvent.Id &&
                entry.GetProperty("fields").GetProperty("Outcome").GetString() == "error");
    }

    [Fact]
    public async Task WeatherReadinessAndDiagnosticsStayPrivateAndLivenessSkipsUpstream()
    {
        var downstreamKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var diagnosticsKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var probeCount = 0;
        await using var upstream = await StartLoopbackUpstream(context =>
        {
            Interlocked.Increment(ref probeCount);
            Assert.Equal(CurrentWeatherPath, context.Request.Path);
            return context.Response.WriteAsJsonAsync(new
            {
                timestamp = DateTimeOffset.UtcNow,
                current = new { recordDateTime = DateTimeOffset.UtcNow, barometer = 30.03m }
            });
        });
        using var secrets = new TestDirectory("mcp-weather-health-");
        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureWeather(builder, upstream);
            builder.Configuration["Diagnostics:ApiKey"] = diagnosticsKey;
            builder.Configuration["Providers:Weather:ApiKey"] = downstreamKey;
        });
        await app.StartAsync();
        var (privateUrl, publicUrl) = ListenerUrls(app);
        using var privateClient = new HttpClient { BaseAddress = privateUrl };
        using var publicClient = new HttpClient { BaseAddress = publicUrl };
        privateClient.DefaultRequestHeaders.Add("X-Api-Key", diagnosticsKey);
        publicClient.DefaultRequestHeaders.Add("X-Api-Key", diagnosticsKey);

        foreach (var path in new[] { "/health/live", "/health/ready", "/health", "/diagnostics" })
        {
            using var response = await publicClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var unauthorizedClient = new HttpClient { BaseAddress = privateUrl };
        using var unauthorized = await unauthorizedClient.GetAsync("/diagnostics");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var live = await privateClient.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(0, Volatile.Read(ref probeCount));

        foreach (var path in new[] { "/health/ready", "/health" })
        {
            var payload = await privateClient.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("Healthy", payload.GetProperty("health").GetString());
            var checks = payload.GetProperty("checks").EnumerateArray().ToDictionary(entry => entry.GetProperty("name").GetString()!);
            Assert.Equal("Healthy", checks["hub"].GetProperty("health").GetString());
            Assert.Equal("reachable", checks["Weather"].GetProperty("summary").GetString());
        }

        await upstream.StopAsync();
        using var liveWhileDown = await privateClient.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveWhileDown.StatusCode);
        Assert.Equal(2, Volatile.Read(ref probeCount));
        foreach (var path in new[] { "/health/ready", "/health" })
        {
            var ready = await privateClient.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("Degraded", ready.GetProperty("health").GetString());
            AssertNoValues([ready.GetRawText()], diagnosticsKey, downstreamKey, upstream.Urls.Single());
        }

        using var diagnostics = await privateClient.GetAsync("/diagnostics");
        Assert.Equal(HttpStatusCode.OK, diagnostics.StatusCode);
        Assert.True(diagnostics.Headers.CacheControl!.NoStore);
        var body = await diagnostics.Content.ReadFromJsonAsync<JsonElement>();
        var provider = Assert.Single(body.GetProperty("providers").EnumerateArray(),
            entry => entry.GetProperty("enabled").GetBoolean());
        Assert.Equal("Weather", provider.GetProperty("name").GetString());
        Assert.True(provider.GetProperty("enabled").GetBoolean());
        Assert.True(provider.GetProperty("hasApiKey").GetBoolean());
        Assert.Equal(new[] { HvoScopes.WeatherRead }, Strings(provider.GetProperty("requiredScopes")));
        Assert.Equal("Degraded", provider.GetProperty("health").GetString());
        Assert.Equal("upstream_unavailable", provider.GetProperty("summary").GetString());
        AssertNoValues([body.GetRawText()], diagnosticsKey, downstreamKey, upstream.Urls.Single());
    }

    [Fact]
    public async Task WeatherDoesNotFollowRedirects()
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var redirectedRequests = 0;
        await using var redirectTarget = await StartLoopbackUpstream(context =>
        {
            Interlocked.Increment(ref redirectedRequests);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        await using var upstream = await StartLoopbackUpstream(context =>
        {
            context.Response.Redirect(redirectTarget.Urls.Single());
            return Task.CompletedTask;
        });
        using var secrets = new TestDirectory("mcp-weather-redirect-");
        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureWeather(builder, upstream);
            builder.Configuration["Providers:Weather:ApiKey"] = key;
        });
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        WeatherError(await CallTool(client, keycloak.CreateToken(), CurrentTool), "upstream_error", key);
        Assert.Equal(0, Volatile.Read(ref redirectedRequests));
    }

    [Fact]
    public void WeatherApiKeyFileRejectsAnOutsidePath()
    {
        using var mount = new TestDirectory("mcp-weather-secret-mount-");
        using var outside = new TestDirectory("mcp-weather-outside-");
        var path = Path.Combine(outside.FullName, "weather-key");
        File.WriteAllText(path, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        var error = Assert.Throws<InvalidOperationException>(() => CreateKestrelApp(mount.FullName, builder =>
            builder.Configuration["Providers:Weather:ApiKeyFile"] = path));
        Assert.Contains("direct child", error.Message);
        AssertNoValues([error.Message], path);
    }

    private static void ConfigureWeather(WebApplicationBuilder builder, WebApplication upstream)
    {
        builder.Configuration["Providers:Weather:Enabled"] = "true";
        builder.Configuration["Providers:Weather:BaseUrl"] = upstream.Urls.Single();
    }

    private static async Task<WebApplication> StartLoopbackUpstream(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(handler);
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> CallTool(HttpClient client, string token, string name, object? arguments = null)
    {
        using var response = await SendMcp(client, token, "tools/call", new { name, arguments = arguments ?? new { } });
        return (await ReadRpc(response)).GetProperty("result");
    }

    private static JsonElement SuccessfulWeather(JsonElement result)
    {
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean());
        return result.GetProperty("structuredContent");
    }

    private static void WeatherError(JsonElement result, string code, string? key = null)
    {
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(code, result.GetProperty("structuredContent").GetProperty("code").GetString());
        AssertNoValues([result.GetRawText()], key);
    }

    private static void AssertNoValues(IEnumerable<string> lines, params string?[] values)
    {
        Assert.All(lines, line => Assert.True(
            values.All(value => value is null || !line.Contains(value, StringComparison.Ordinal)),
            "An application response or log contained a sensitive value."));
    }
}
