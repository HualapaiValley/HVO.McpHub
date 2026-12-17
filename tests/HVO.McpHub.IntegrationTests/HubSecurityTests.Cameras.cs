using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HVO.McpHub.IntegrationTests;

public sealed partial class HubSecurityTests
{
    private const string CameraList = "camera_list";
    private const string CameraSnapshot = "camera_get_snapshot";
    private const string CameraAlerts = "camera_get_alerts";
    private const string CameraAlertImage = "camera_get_alert_image";
    private static readonly string[] CameraToolNames = [CameraList, CameraSnapshot, CameraAlerts, CameraAlertImage];
    private static readonly byte[] FixtureJpeg = [0xff, 0xd8, 0xff, 0xfe, 0x00, 0x03, 0x41, 0xff, 0xd9];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CameraToolsEnforceScopeAndReturnOnlyAllowedData(bool useFiles)
    {
        var iris = new BlueIrisFixture();
        await using var upstream = await StartLoopbackUpstream(iris.HandleAsync);
        using var secrets = new TestDirectory("mcp-cameras-");
        if (useFiles)
        {
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, "camera-user"), iris.Username + "\r\n");
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, "camera-secret"), iris.Password + "\n");
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, "Providers__Cameras__Username"),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, "Providers__Cameras__Password"),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        }

        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureCameras(builder, upstream);
            if (useFiles)
            {
                builder.Configuration["Providers:Cameras:UsernameFile"] = "camera-user";
                builder.Configuration["Providers:Cameras:PasswordFile"] = "camera-secret";
            }
            else
            {
                SetCameraCredentials(builder, iris);
            }
        });
        await app.StartAsync();
        var logs = CaptureLogs(app.Services);
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        var token = keycloak.CreateToken(HvoScopes.CamerasRead);
        var denied = keycloak.CreateToken(HvoScopes.WeatherRead);

        await AssertChallenge(client, null);
        foreach (var tool in CameraToolNames)
        {
            await AssertScopeDenied(client, denied, tool);
        }

        using var list = await SendMcp(client, token, "tools/list");
        var tools = (await ReadRpc(list)).GetProperty("result").GetProperty("tools").EnumerateArray()
            .Where(tool => tool.GetProperty("name").GetString()!.StartsWith("camera_", StringComparison.Ordinal))
            .ToDictionary(tool => tool.GetProperty("name").GetString()!);
        Assert.Equal(CameraToolNames.Order(StringComparer.Ordinal), tools.Keys.Order(StringComparer.Ordinal));
        Assert.All(tools.Values, tool =>
        {
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.False(tool.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("client", out _));
        });
        Assert.Empty(iris.Requests);

        var listResult = await CallTool(client, token, CameraList);
        var camera = Assert.Single(listResult.GetProperty("structuredContent").GetProperty("cameras").EnumerateArray());
        Assert.Equal("front_gate", camera.GetProperty("shortName").GetString());
        Assert.Equal("Front gate", camera.GetProperty("displayName").GetString());
        Assert.Equal(15.5, camera.GetProperty("fps").GetDouble());
        Assert.Equal(JsonValueKind.Null, camera.GetProperty("isNoSignal").ValueKind);

        var snapshot = await CallTool(client, token, CameraSnapshot,
            new { camera = "FRONT_GATE", width = 640, quality = 80, decode = 1, clean = true });
        AssertCameraImage(snapshot, null);
        var alertResult = await CallTool(client, token, CameraAlerts, new { view = "confirmed", search = "person", limit = 1 });
        var alert = Assert.Single(alertResult.GetProperty("structuredContent").GetProperty("alerts").EnumerateArray());
        Assert.Equal("front_gate", alert.GetProperty("camera").GetString());
        Assert.Equal("@123.jpg", alert.GetProperty("path").GetString());
        Assert.Equal("0", alert.GetProperty("newAlertTime").GetString());
        Assert.Equal(5, alert.GetProperty("triggerOffset").GetInt32());

        var image = await CallTool(client, token, CameraAlertImage,
            new { alertPath = "@123.jpg", fullJpeg = true, width = 640, quality = 75 });
        AssertCameraImage(image, "@123.jpg");
        var deniedImage = await CallTool(client, token, CameraAlertImage, new { alertPath = "@124.jpg" });
        AssertCameraError(deniedImage, "not_found");

        Assert.Equal(new[] { "challenge", "login", "camlist", "camlist", "/image/front_gate", "alertlist",
            "clipstats", "/alerts/@123.jpg", "clipstats" }, iris.Requests);
        AssertNoValues(new[] { listResult, snapshot, alertResult, image, deniedImage }.Select(result => result.GetRawText()),
            iris.Username, iris.Password, iris.Session, iris.License, upstream.Urls.Single(), "private_cam");

        var events = logs.Lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var denials = events.Where(entry => entry.GetProperty("eventId").GetInt32() == ToolAuthorization.AuditEvent.Id)
            .Select(entry => entry.GetProperty("fields"))
            .Where(fields => fields.GetProperty("Decision").GetString() == "deny").ToArray();
        var outcomes = events.Where(entry => entry.GetProperty("eventId").GetInt32() == ToolAuthorization.OutcomeEvent.Id)
            .Select(entry => entry.GetProperty("fields")).ToArray();
        Assert.Equal(CameraToolNames, denials.Select(fields => fields.GetProperty("ToolName").GetString()));
        Assert.Equal(CameraToolNames.Append(CameraAlertImage), outcomes.Select(fields => fields.GetProperty("ToolName").GetString()));
        Assert.Equal(new[] { "success", "success", "success", "success", "error" },
            outcomes.Select(fields => fields.GetProperty("Outcome").GetString()));
        Assert.All(denials.Concat(outcomes), fields =>
            Assert.Equal(KeycloakFixture.Caller, fields.GetProperty("Caller").GetString()));
        AssertNoValues(logs.Lines, iris.Username, iris.Password, iris.Session, iris.License, upstream.Urls.Single(), "session=", token, denied);
    }

    [Fact]
    public async Task DisabledCamerasStillRequireScopeAndNeverCallUpstream()
    {
        var iris = new BlueIrisFixture();
        await using var upstream = await StartLoopbackUpstream(iris.HandleAsync);
        using var secrets = new TestDirectory("mcp-cameras-disabled-");
        await using var app = CreateKestrelApp(secrets.FullName, builder =>
            builder.Configuration["Providers:Cameras:BaseUrl"] = upstream.Urls.Single());
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        var denied = keycloak.CreateToken(HvoScopes.WeatherRead);
        var token = keycloak.CreateToken(HvoScopes.CamerasRead);

        foreach (var tool in CameraToolNames)
        {
            await AssertScopeDenied(client, denied, tool);
        }

        AssertCameraError(await CallTool(client, token, CameraList), "provider_disabled");
        AssertCameraError(await CallTool(client, token, CameraSnapshot, new { camera = "front_gate" }), "provider_disabled");
        AssertCameraError(await CallTool(client, token, CameraAlerts), "provider_disabled");
        AssertCameraError(await CallTool(client, token, CameraAlertImage, new { alertPath = "@21.jpg" }), "provider_disabled");
        Assert.Empty(iris.Requests);
    }

    [Fact]
    public async Task CameraHealthAndDiagnosticsArePrivateBoundedAndSanitized()
    {
        var iris = new BlueIrisFixture();
        var diagnosticsKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await using var upstream = await StartLoopbackUpstream(iris.HandleAsync);
        using var secrets = new TestDirectory("mcp-cameras-health-");
        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureCameras(builder, upstream);
            SetCameraCredentials(builder, iris);
            builder.Configuration["Diagnostics:ApiKey"] = diagnosticsKey;
        });
        await app.StartAsync();
        var logs = CaptureLogs(app.Services);
        var (privateUrl, publicUrl) = ListenerUrls(app);
        using var privateClient = new HttpClient { BaseAddress = privateUrl };
        using var publicClient = new HttpClient { BaseAddress = publicUrl };
        publicClient.DefaultRequestHeaders.Add("X-Api-Key", diagnosticsKey);

        foreach (var path in new[] { "/health/live", "/health/ready", "/health", "/diagnostics" })
        {
            using var response = await publicClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var denied = await privateClient.GetAsync("/diagnostics");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var live = await privateClient.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Empty(iris.Requests);

        var sensitiveValues = new[] { iris.Username, iris.Password, iris.Session, iris.License, upstream.Urls.Single(), diagnosticsKey };
        foreach (var path in new[] { "/health/ready", "/health" })
        {
            var health = await privateClient.GetFromJsonAsync<JsonElement>(path);
            AssertCameraHealth(health, "Healthy", "reachable");
            AssertNoValues([health.GetRawText()], sensitiveValues);
        }

        iris.CameraListMode = "malformed";
        var invalid = await privateClient.GetFromJsonAsync<JsonElement>("/health/ready");
        AssertCameraHealth(invalid, "Degraded", "upstream_invalid_response");
        AssertNoValues([invalid.GetRawText()], sensitiveValues);

        iris.CameraListMode = "html";
        foreach (var path in new[] { "/health/ready", "/health" })
        {
            var wrongMediaType = await privateClient.GetFromJsonAsync<JsonElement>(path);
            AssertCameraHealth(wrongMediaType, "Degraded", "upstream_invalid_response");
        }

        using var htmlDiagnosticsRequest = new HttpRequestMessage(HttpMethod.Get, "/diagnostics");
        htmlDiagnosticsRequest.Headers.Add("X-Api-Key", diagnosticsKey);
        using var htmlDiagnosticsResponse = await privateClient.SendAsync(htmlDiagnosticsRequest);
        Assert.Equal(HttpStatusCode.OK, htmlDiagnosticsResponse.StatusCode);
        var htmlDiagnostics = await htmlDiagnosticsResponse.Content.ReadFromJsonAsync<JsonElement>();
        var htmlProvider = GetCamerasDiagnostics(htmlDiagnostics);
        Assert.Equal("Degraded", htmlProvider.GetProperty("health").GetString());
        Assert.Equal("upstream_invalid_response", htmlProvider.GetProperty("summary").GetString());
        AssertNoValues([htmlDiagnostics.GetRawText()], sensitiveValues);

        iris.CameraListMode = "stall";
        var elapsed = Stopwatch.StartNew();
        var unavailable = await privateClient.GetFromJsonAsync<JsonElement>("/health/ready");
        AssertCameraHealth(unavailable, "Degraded", "upstream_unavailable");
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));

        iris.CameraListMode = "normal";
        privateClient.DefaultRequestHeaders.Add("X-Api-Key", diagnosticsKey);
        using var responseWithKey = await privateClient.GetAsync("/diagnostics");
        Assert.Equal(HttpStatusCode.OK, responseWithKey.StatusCode);
        Assert.True(responseWithKey.Headers.CacheControl!.NoStore);
        var diagnostics = await responseWithKey.Content.ReadFromJsonAsync<JsonElement>();
        var provider = GetCamerasDiagnostics(diagnostics);
        Assert.True(provider.GetProperty("enabled").GetBoolean());
        Assert.Equal(new[] { HvoScopes.CamerasRead }, Strings(provider.GetProperty("requiredScopes")));
        Assert.Equal("Healthy", provider.GetProperty("health").GetString());
        AssertNoValues([diagnostics.GetRawText()], sensitiveValues);
        AssertNoValues(logs.Lines, [.. sensitiveValues, "session="]);
    }

    [Theory]
    [InlineData("Providers:Cameras:Username", "config")]
    [InlineData("Providers:Cameras:Username", "_FILE")]
    [InlineData("Providers:Cameras:Username", "__FILE")]
    [InlineData("Providers:Cameras:Username", "convention")]
    [InlineData("Providers:Cameras:Password", "config")]
    [InlineData("Providers:Cameras:Password", "_FILE")]
    [InlineData("Providers:Cameras:Password", "__FILE")]
    [InlineData("Providers:Cameras:Password", "convention")]
    public void InlineCameraCredentialsConflictWithFileBackedValues(string key, string source)
    {
        using var secrets = new TestDirectory("mcp-conflicting-secrets-");
        var stem = key.Replace(":", "__", StringComparison.Ordinal);
        var fileName = source == "convention" ? stem.ToUpperInvariant() : "camera-secret-fixture";
        var selector = Path.Combine(secrets.FullName, fileName);
        var inlineValue = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var fileValue = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        File.WriteAllText(selector, fileValue);

        var variable = source is "_FILE" or "__FILE" ? stem + source : null;
        var previous = variable is null ? null : Environment.GetEnvironmentVariable(variable);
        try
        {
            if (variable is not null)
            {
                Environment.SetEnvironmentVariable(variable, selector);
            }

            var error = Assert.Throws<InvalidOperationException>(() => CreateKestrelApp(secrets.FullName, builder =>
            {
                builder.Configuration[key] = inlineValue;
                if (source == "config")
                {
                    builder.Configuration[key + "File"] = selector;
                }
            }));
            Assert.Contains("either an inline or a file-backed value", error.Message);
            AssertNoValues([error.ToString()], inlineValue, fileValue, selector, secrets.FullName, fileName);
        }
        finally
        {
            if (variable is not null)
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }
    }

    [Fact]
    public async Task CameraImageRedirectDoesNotForwardSession()
    {
        var iris = new BlueIrisFixture();
        var redirected = 0;
        await using var target = await StartLoopbackUpstream(context =>
        {
            Interlocked.Increment(ref redirected);
            return Task.CompletedTask;
        });
        iris.RedirectUrl = target.Urls.Single();
        await using var upstream = await StartLoopbackUpstream(iris.HandleAsync);
        using var secrets = new TestDirectory("mcp-cameras-redirect-");
        await using var app = CreateKestrelApp(secrets.FullName, builder =>
        {
            ConfigureCameras(builder, upstream);
            SetCameraCredentials(builder, iris);
        });
        await app.StartAsync();
        var logs = CaptureLogs(app.Services);
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Public };
        var result = await CallTool(client, keycloak.CreateToken(HvoScopes.CamerasRead), CameraSnapshot, new { camera = "front_gate" });
        AssertCameraError(result, "upstream_unavailable");
        Assert.Equal(0, Volatile.Read(ref redirected));
        AssertNoValues(logs.Lines.Append(result.GetRawText()), iris.Session, iris.Password, iris.License, "session=");
    }

    [Theory]
    [InlineData("Providers__Cameras__Username_FILE")]
    [InlineData("Providers__Cameras__Username__FILE")]
    [InlineData("Providers__Cameras__Password_FILE")]
    [InlineData("Providers__Cameras__Password__FILE")]
    public void CameraFileSelectorsRejectDuplicateEnvironmentOverrides(string variable)
    {
        using var secrets = new TestDirectory("mcp-cameras-secrets-");
        var file = "camera-secret";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, file);
            var setting = variable.Contains("Username", StringComparison.Ordinal) ? "UsernameFile" : "PasswordFile";
            var error = Assert.Throws<InvalidOperationException>(() =>
                CreateKestrelApp(secrets.FullName, builder => builder.Configuration[$"Providers:Cameras:{setting}"] = file));
            Assert.Contains("duplicate configuration keys", error.Message);
            AssertNoValues([error.Message], file, secrets.FullName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CameraFileSelectorsRejectOutsidePathsAndLinks(bool symbolicLink)
    {
        if (symbolicLink && OperatingSystem.IsWindows())
        {
            return;
        }

        using var mount = new TestDirectory("mcp-cameras-mount-");
        using var outside = new TestDirectory("mcp-cameras-outside-");
        var outsideFile = Path.Combine(outside.FullName, "camera-secret");
        File.WriteAllText(outsideFile, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        var configured = outsideFile;
        if (symbolicLink)
        {
            configured = "camera-link";
            File.CreateSymbolicLink(Path.Combine(mount.FullName, configured), outsideFile);
        }

        var error = Assert.Throws<InvalidOperationException>(() => CreateKestrelApp(mount.FullName, builder =>
            builder.Configuration["Providers:Cameras:PasswordFile"] = configured));
        Assert.Contains(symbolicLink ? "Symbolic links" : "direct child", error.Message);
        AssertNoValues([error.Message], outsideFile, configured);
    }

    private static void ConfigureCameras(WebApplicationBuilder builder, WebApplication upstream)
    {
        builder.Configuration["Providers:Cameras:Enabled"] = "true";
        builder.Configuration["Providers:Cameras:BaseUrl"] = upstream.Urls.Single();
        builder.Configuration["Providers:Cameras:AllowedCameras:0"] = "front_gate";
    }

    private static void SetCameraCredentials(WebApplicationBuilder builder, BlueIrisFixture fixture)
    {
        builder.Configuration["Providers:Cameras:Username"] = fixture.Username;
        builder.Configuration["Providers:Cameras:Password"] = fixture.Password;
    }

    private static void AssertCameraImage(JsonElement result, string? alertPath)
    {
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean());
        var content = result.GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        var metadata = JsonSerializer.Deserialize<JsonElement>(content[0].GetProperty("text").GetString()!);
        Assert.Equal("front_gate", metadata.GetProperty("camera").GetString());
        Assert.Equal(alertPath, metadata.GetProperty("alertPath").GetString());
        Assert.Equal("image/jpeg", metadata.GetProperty("contentType").GetString());
        Assert.Equal(FixtureJpeg.Length, metadata.GetProperty("bytes").GetInt32());
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("image/jpeg", content[1].GetProperty("mimeType").GetString());
        Assert.Equal(FixtureJpeg, content[1].GetProperty("data").GetBytesFromBase64());
    }

    private static void AssertCameraError(JsonElement result, string code)
    {
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(code, result.GetProperty("structuredContent").GetProperty("code").GetString());
    }

    private static void AssertCameraHealth(JsonElement payload, string status, string summary)
    {
        Assert.Equal(status, payload.GetProperty("health").GetString());
        var check = Assert.Single(payload.GetProperty("checks").EnumerateArray(),
            entry => entry.GetProperty("name").GetString() == "Cameras");
        Assert.Equal(status, check.GetProperty("health").GetString());
        Assert.Equal(summary, check.GetProperty("summary").GetString());
    }

    private static JsonElement GetCamerasDiagnostics(JsonElement payload) =>
        Assert.Single(payload.GetProperty("providers").EnumerateArray(),
            entry => entry.GetProperty("name").GetString() == "Cameras");

    private sealed class BlueIrisFixture
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public string Username { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        public string Password { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        public string Session { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        public string License { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        public string CameraListMode { get; set; } = "normal";
        public string? RedirectUrl { get; set; }

        public async Task HandleAsync(HttpContext context)
        {
            if (HttpMethods.IsGet(context.Request.Method))
            {
                await WriteImageAsync(context);
                return;
            }

            Assert.Equal("/json", context.Request.Path.Value);
            Assert.True(HttpMethods.IsPost(context.Request.Method));
            if (context.Request.ContentLength is null || context.Request.Headers.GetCommaSeparatedValues("Transfer-Encoding")
                .Contains("chunked", StringComparer.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status501NotImplemented;
                context.Response.ContentLength = 0;
                return;
            }

            var payload = await context.Request.ReadFromJsonAsync<JsonElement>();
            var command = payload.GetProperty("cmd").GetString()!;
            if (command == "login" && !payload.TryGetProperty("response", out _))
            {
                Requests.Enqueue("challenge");
                await context.Response.WriteAsJsonAsync(new { result = "fail", session = Session });
                return;
            }

            Requests.Enqueue(command);
            Assert.True(Session == payload.GetProperty("session").GetString(), "The upstream session was missing or invalid.");
            switch (command)
            {
                case "login":
                    Assert.True(payload.GetProperty("response").GetString() == Convert.ToHexStringLower(MD5.HashData(
                        Encoding.ASCII.GetBytes($"{Username}:{Session}:{Password}"))), "The upstream login digest was invalid.");
                    await context.Response.WriteAsJsonAsync(new { result = "success", session = Session, data = new { admin = false, license = License } });
                    break;
                case "logout":
                    await context.Response.WriteAsJsonAsync(new { result = "success" });
                    break;
                case "camlist" when CameraListMode == "stall":
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{", context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await Task.Delay(TimeSpan.FromSeconds(6), context.RequestAborted);
                    break;
                case "camlist" when CameraListMode == "malformed":
                    await context.Response.WriteAsJsonAsync(new { result = "success", data = new object?[] { null }, license = License });
                    break;
                case "camlist" when CameraListMode == "html":
                    context.Response.ContentType = "text/html";
                    await context.Response.WriteAsync("""{"result":"success","data":[]}""");
                    break;
                case "camlist":
                    await context.Response.WriteAsJsonAsync(new
                    {
                        result = "success",
                        data = JsonSerializer.Deserialize<JsonElement>("""
                            [{"optionValue":"index","group":["front_gate","private_cam"]},{"optionValue":"@index"},
                             {"optionValue":"FRONT_GATE","optionDisplay":"Front gate","FPS":15.5,"isNoSignal":null},
                             {"optionValue":"private_cam","optionDisplay":"Private camera"}]
                            """),
                        license = License
                    });
                    break;
                case "alertlist":
                    Assert.Equal("index", payload.GetProperty("camera").GetString());
                    Assert.Equal("confirmed", payload.GetProperty("view").GetString());
                    Assert.Equal("person", payload.GetProperty("search").GetString());
                    Assert.Equal(86400, payload.GetProperty("enddate").GetInt64() - payload.GetProperty("startdate").GetInt64());
                    Assert.False(payload.TryGetProperty("delete", out _));
                    Assert.False(payload.TryGetProperty("reset", out _));
                    await context.Response.WriteAsJsonAsync(new
                    {
                        result = "success",
                        data = new[]
                        {
                            new { camera = "private_cam", path = "@124.jpg", newalerttime = "0", triggeroffset = 0 },
                            new { camera = "FRONT_GATE", path = "@123.jpg", newalerttime = "0", triggeroffset = 5 }
                        }
                    });
                    break;
                case "clipstats":
                    var locator = payload.GetProperty("path").GetString();
                    Assert.Contains(locator, new[] { "@123", "@124" });
                    var camera = locator == "@123" ? "FRONT_GATE" : "private_cam";
                    await context.Response.WriteAsJsonAsync(new { result = "success", data = new { camera } });
                    break;
                default:
                    throw new InvalidOperationException("Unexpected fixture command.");
            }
        }

        private async Task WriteImageAsync(HttpContext context)
        {
            var path = context.Request.Path.Value!;
            Requests.Enqueue(path);
            Assert.True(context.Request.Query["session"] == Session, "The image session was missing or invalid.");
            if (RedirectUrl is not null)
            {
                context.Response.Redirect(RedirectUrl);
                return;
            }

            Assert.True(path is "/image/front_gate" or "/alerts/@123.jpg", "Unexpected fixture image path.");
            Assert.Equal("640", context.Request.Query["w"].ToString());
            if (path == "/image/front_gate")
            {
                Assert.Equal("80", context.Request.Query["q"].ToString());
                Assert.Equal("1", context.Request.Query["clean"].ToString());
                Assert.Equal("1", context.Request.Query["decode"].ToString());
                Assert.Equal("1", context.Request.Query["cache"].ToString());
            }
            else
            {
                Assert.Equal("75", context.Request.Query["q"].ToString());
                Assert.Equal("1", context.Request.Query["fulljpeg"].ToString());
            }

            context.Response.ContentType = "image/jpeg";
            await context.Response.Body.WriteAsync(FixtureJpeg, context.RequestAborted);
        }
    }
}
