using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Host;
using HVO.McpHub.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Xunit;

namespace HVO.McpHub.IntegrationTests;

public sealed partial class HubSecurityTests(KeycloakFixture keycloak) : IClassFixture<KeycloakFixture>
{
    private const string MetadataUrl = "https://mcp.hualapaivalleyobservatory.org/.well-known/oauth-protected-resource/mcp";
    private const string ProtocolVersion = "2025-11-25";
    private const string RoofTool = "test_roof";
    private const string UrgentTool = "test_urgent";
    private const string UnregisteredTool = "test_unregistered";

    [Theory]
    [InlineData("/.well-known/oauth-protected-resource")]
    [InlineData("/.well-known/oauth-protected-resource/mcp")]
    public async Task MetadataDescribesConfiguredResourceAndCanonicalScopes(string path)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await AssertMetadata(client, path);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong signature")]
    [InlineData("wrong issuer")]
    [InlineData("expired")]
    [InlineData("wrong audience")]
    [InlineData("audience trailing slash")]
    [InlineData("missing audience")]
    [InlineData("HS256")]
    [InlineData("PS256")]
    [InlineData("none")]
    public async Task InvalidOrMissingTokenGetsMetadataChallenge(string variant)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await AssertChallenge(client, variant == "missing" ? null : keycloak.CreateToken(variant: variant));
    }

    [Fact]
    public async Task ValidTokenCanInitializeListAndCallAcrossStatelessRequests()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var token = keycloak.CreateToken($"{HvoScopes.WeatherRead} {HvoScopes.PowerRead} openid");
        using var initialize = await SendMcp(client, token, "initialize", InitializeParameters());
        Assert.Equal(HttpStatusCode.OK, initialize.StatusCode);
        Assert.False(initialize.Headers.Contains("Mcp-Session-Id"));
        Assert.Equal(ProtocolVersion, (await ReadRpc(initialize)).GetProperty("result").GetProperty("protocolVersion").GetString());

        using var list = await SendMcp(client, token, "tools/list");
        var tools = (await ReadRpc(list)).GetProperty("result").GetProperty("tools").EnumerateArray();
        Assert.Contains(tools, tool => tool.GetProperty("name").GetString() == "hub_get_identity");

        using var call = await SendMcp(client, token, "tools/call", new { name = "hub_get_identity" });
        var payload = (await ReadRpc(call)).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(KeycloakFixture.Caller, payload.GetProperty("clientId").GetString());
        Assert.Equal("HVO.McpHub", payload.GetProperty("service").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("version").GetString()));
        Assert.Equal(new[] { HvoScopes.PowerRead, HvoScopes.WeatherRead }, Strings(payload.GetProperty("scopes")));
        Assert.True(!payload.GetRawText().Contains(token, StringComparison.Ordinal), "The tool included the token.");
    }

    [Theory]
    [InlineData(null, "hub_get_identity", HvoScopes.WeatherRead)]
    [InlineData(HvoScopes.PowerRead, "hub_get_identity", HvoScopes.WeatherRead)]
    [InlineData(HvoScopes.WeatherRead, RoofTool, HvoScopes.RoofControl)]
    [InlineData(HvoScopes.WeatherRead, UrgentTool, HvoScopes.WeatherRead + " " + HvoScopes.NotifyUrgent)]
    [InlineData(HvoScopes.NotifyUrgent, UrgentTool, HvoScopes.WeatherRead + " " + HvoScopes.NotifyUrgent)]
    public async Task ScopeFilterDeniesUnauthorizedToolCallsAndAuditsTheDecision(string? scope, string tool, string required)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var logs = CaptureLogs(factory.Services);
        var token = keycloak.CreateToken(scope);

        await AssertScopeDenied(client, token, tool);
        AssertAudit(logs, "deny", tool, required);
        Assert.All(logs.Lines, line =>
            Assert.True(!line.Contains(token, StringComparison.Ordinal), "An application log included the bearer token."));
    }

    [Fact]
    public async Task HoldingAllRequiredScopesAllowsAMultiScopeTool()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var logs = CaptureLogs(factory.Services);
        var scope = $"{HvoScopes.WeatherRead} {HvoScopes.NotifyUrgent}";
        using var response = await SendMcp(client, keycloak.CreateToken(scope), "tools/call", new { name = UrgentTool });
        var result = (await ReadRpc(response)).GetProperty("result");
        Assert.Equal("test tool ran", result.GetProperty("content")[0].GetProperty("text").GetString());
        AssertAudit(logs, "allow", UrgentTool, scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScpOnlyTokenGrantsExactCanonicalScopes(bool useRepeatedClaims)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var scp = useRepeatedClaims
            ? new[] { HvoScopes.WeatherRead, HvoScopes.PowerRead }
            : new[] { $"{HvoScopes.WeatherRead} {HvoScopes.PowerRead}" };

        using var response = await SendMcp(client, keycloak.CreateToken(scope: null, scp: scp),
            "tools/call", new { name = "hub_get_identity" });
        var identity = (await ReadRpc(response)).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(new[] { HvoScopes.PowerRead, HvoScopes.WeatherRead }, Strings(identity.GetProperty("scopes")));
    }

    [Theory]
    [InlineData("hvo:weather:read-extra", "hub_get_identity")]
    [InlineData("HVO:weather:read", "hub_get_identity")]
    [InlineData(HvoScopes.WeatherRead, RoofTool)]
    [InlineData(HvoScopes.WeatherRead, UrgentTool)]
    public async Task ScpOnlyTokenCannotGrantNearMatchesOrUnlistedPrivileges(string scp, string tool)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await AssertScopeDenied(client, keycloak.CreateToken(scope: null, scp: [scp]), tool);
    }

    [Theory]
    [InlineData(HvoScopes.WeatherRead, HvoScopes.WeatherRead + " " + HvoScopes.NotifyUrgent, UrgentTool)]
    [InlineData(HvoScopes.WeatherRead, HvoScopes.RoofControl, RoofTool)]
    [InlineData("", HvoScopes.WeatherRead, "hub_get_identity")]
    public async Task ScopeClaimTakesPrecedenceOverScp(string scope, string scp, string tool)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await AssertScopeDenied(client, keycloak.CreateToken(scope, scp: [scp]), tool);
    }

    [Theory]
    [InlineData("orca-janus")]
    [InlineData("allow")]
    [InlineData("o")]
    [InlineData(HvoScopes.WeatherRead)]
    public async Task McpHeadersCannotAlterAuthorizationAudit(string apiKeyHeader)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var logs = CaptureLogs(factory.Services);
        using var response = await SendMcp(client, keycloak.CreateToken(), "tools/call",
            new { name = "hub_get_identity" }, ("X-Api-Key", apiKeyHeader));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertAudit(logs, "allow", "hub_get_identity", HvoScopes.WeatherRead);
    }

    [Fact]
    public void StartupRejectsToolWithoutScopeRequirements()
    {
        using var secrets = new TestDirectory("mcp-startup-");
        var error = Assert.Throws<InvalidOperationException>(() =>
            CreateKestrelApp(secrets.FullName, configure: builder => builder.Services.AddMcpServer()
                .WithTools([McpServerTool.Create(() => "test tool ran", new() { Name = UnregisteredTool })])));
        Assert.Contains(UnregisteredTool, error.Message);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://client.example/path")]
    public void InvalidConfiguredOriginFailsStartup(string origin)
    {
        using var secrets = new TestDirectory("mcp-origin-invalid-");
        var error = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            CreateKestrelApp(secrets.FullName, configure: builder => builder.Configuration["Auth:AllowedOrigins:0"] = origin));
        Assert.Contains("Auth:AllowedOrigins", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://client.example")]
    public async Task BothListenersEnforceMcpOriginAllowlist(string? allowedOrigin)
    {
        using var secrets = new TestDirectory("mcp-origin-");
        await using var app = CreateKestrelApp(secrets.FullName, configure: builder =>
        {
            if (allowedOrigin is not null)
            {
                builder.Configuration["Auth:AllowedOrigins:0"] = allowedOrigin;
            }
        });
        await app.StartAsync();
        var (privateUrl, publicUrl) = ListenerUrls(app);
        foreach (var url in new[] { privateUrl, publicUrl })
        {
            using var client = new HttpClient { BaseAddress = url };
            var token = keycloak.CreateToken();
            using var withoutOrigin = await SendMcp(client, token, "initialize", InitializeParameters());
            Assert.Equal(HttpStatusCode.OK, withoutOrigin.StatusCode);

            var origins = new[]
            {
                "https://denied.example", "null", "https://client.example/path",
                "https://client.example:444", "http://client.example", "https://client.example, https://denied.example"
            };
            foreach (var origin in origins)
            {
                // A malformed/disallowed origin is rejected even before the missing-token challenge.
                using var denied = await SendMcp(client, null, "initialize", InitializeParameters(), ("Origin", origin));
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Empty(await denied.Content.ReadAsStringAsync());
            }

            using var candidate = await SendMcp(client, token, "initialize", InitializeParameters(),
                ("Origin", "HTTPS://CLIENT.EXAMPLE:443"));
            Assert.Equal(allowedOrigin is null ? HttpStatusCode.Forbidden : HttpStatusCode.OK, candidate.StatusCode);
            if (allowedOrigin is null)
            {
                Assert.Empty(await candidate.Content.ReadAsStringAsync());
            }

            using var multiple = await SendMcp(client, token, "initialize", InitializeParameters(),
                ("Origin", "https://client.example"), ("Origin", "https://client.example"));
            Assert.Equal(HttpStatusCode.Forbidden, multiple.StatusCode);
            Assert.Empty(await multiple.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public void AppLoggerRedactsBearerAndQualifiedProperties()
    {
        using var factory = CreateFactory();
        var logs = CaptureLogs(factory.Services);
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HVO.McpHub.TestPayload");
        var token = keycloak.CreateToken();
        var clientSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        KeyValuePair<string, object?>[] properties =
            [new("Payload", $"Bearer {token}"), new("Keycloak:ClientSecret", clientSecret), new("Login.Password", password)];
        logger.Log(LogLevel.Information, new EventId(1), properties, null,
            (state, _) => $"Received {state[0].Value} then {state[1].Value} and {state[2].Value}");

        var line = Assert.Single(logs.Lines);
        Assert.True(new[] { token, clientSecret, password }.All(value => !line.Contains(value, StringComparison.Ordinal)),
            "The captured log included an unredacted credential.");
        using var document = JsonDocument.Parse(line);
        var log = document.RootElement;
        Assert.Equal("HVO.McpHub.TestPayload", log.GetProperty("category").GetString());
        Assert.Equal("Received [REDACTED] then [REDACTED] and [REDACTED]", log.GetProperty("message").GetString());
        var fields = log.GetProperty("fields");
        Assert.Equal("[REDACTED]", fields.GetProperty("Payload").GetString());
        Assert.Equal("[REDACTED]", fields.GetProperty("Keycloak:ClientSecret").GetString());
        Assert.Equal("[REDACTED]", fields.GetProperty("Login.Password").GetString());
    }

    [Fact]
    public async Task LoopbackListenersEnforceIsolationAndLoadDiagnosticsKeyFromFiles()
    {
        using var secrets = new TestDirectory("mcp-secrets-");
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var overrideKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var overrideName = "Diagnostics__ApiKeyOverride";
        await File.WriteAllTextAsync(Path.Combine(secrets.FullName, "Diagnostics__ApiKey"), key + "\r\n");
        await File.WriteAllTextAsync(Path.Combine(secrets.FullName, overrideName), overrideKey + "\n");

        await using var app = CreateKestrelApp(secrets.FullName, configure: builder =>
            builder.Services.AddSingleton<IStartupFilter, DiagnosticsLogStartupFilter>());
        await app.StartAsync();
        var logs = CaptureLogs(app.Services);
        var (privateUrl, publicUrl) = ListenerUrls(app);
        using var privateClient = new HttpClient { BaseAddress = privateUrl };
        using var publicClient = new HttpClient { BaseAddress = publicUrl };
        foreach (var client in new[] { publicClient, privateClient })
        {
            await AssertMetadata(client, "/.well-known/oauth-protected-resource");
            await AssertMetadata(client, "/.well-known/oauth-protected-resource/mcp");
            await AssertChallenge(client, null);
            using var authorized = await SendMcp(client, keycloak.CreateToken(), "initialize", InitializeParameters());
            Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        }

        foreach (var path in new[] { "/health", "/health/live", "/health/ready", "/diagnostics",
            "/admin", "/mcp/.well-known/oauth-protected-resource", "/mcp/",
            "/MCP", "/HEALTH", "/DIAGNOSTICS", "/health/", "/diagnostics/" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Api-Key", key);
            request.Headers.Add("X-Forwarded-Port", privateUrl.Port.ToString());
            request.Headers.Host = privateUrl.Authority;
            using var response = await publicClient.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        foreach (var path in new[] { "/health", "/health/live", "/health/ready" })
        {
            using var response = await privateClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await AssertDiagnostics(privateClient, null, HttpStatusCode.Unauthorized);
        await AssertDiagnostics(privateClient, overrideKey, HttpStatusCode.Unauthorized);
        await AssertDiagnostics(privateClient, key, HttpStatusCode.OK);
        await AssertDiagnostics(privateClient, key, HttpStatusCode.OK, bearer: true);
        var diagnosticsLogs = logs.Lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(entry => entry.GetProperty("category").GetString() == "HVO.McpHub.TestDiagnostics").ToArray();
        Assert.Equal(3, diagnosticsLogs.Length);
        foreach (var entry in diagnosticsLogs)
        {
            Assert.Equal("Diagnostics fixture received [REDACTED]", entry.GetProperty("message").GetString());
            Assert.Equal("[REDACTED]", entry.GetProperty("fields").GetProperty("Payload").GetString());
        }
        Assert.All(logs.Lines, line =>
            Assert.True(!line.Contains(key, StringComparison.Ordinal) && !line.Contains(overrideKey, StringComparison.Ordinal),
                "An application log included a diagnostics credential."));

        const string variable = "Diagnostics__ApiKey_FILE";
        var inlineKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var previousPath = Environment.GetEnvironmentVariable(variable);
        WebApplication overrideApp;
        try
        {
            Environment.SetEnvironmentVariable(variable, Path.Combine(secrets.FullName, overrideName));
            overrideApp = CreateKestrelApp(secrets.FullName, builder =>
                builder.Configuration["Diagnostics:ApiKey"] = inlineKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previousPath);
        }

        await using (overrideApp)
        {
            await overrideApp.StartAsync();
            using var overrideClient = new HttpClient { BaseAddress = ListenerUrls(overrideApp).Private };
            await AssertDiagnostics(overrideClient, inlineKey, HttpStatusCode.Unauthorized);
            await AssertDiagnostics(overrideClient, key, HttpStatusCode.Unauthorized);
            await AssertDiagnostics(overrideClient, overrideKey, HttpStatusCode.OK);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(15)]
    public async Task MissingEmptyOrShortDiagnosticsKeyFailsClosed(int? configuredLength)
    {
        using var secrets = new TestDirectory("mcp-empty-secrets-");
        if (configuredLength is int length)
        {
            var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))[..length];
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, "Diagnostics__ApiKey"), value);
        }

        await using var app = CreateKestrelApp(secrets.FullName);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = ListenerUrls(app).Private };
        await AssertDiagnostics(client, null, HttpStatusCode.ServiceUnavailable);
    }

    private WebApplicationFactory<Program> CreateFactory() => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, PrivateListenerStartupFilter>();
            keycloak.ConfigureBackchannel(services);
            services.AddSingleton(new ToolScopeRequirement(RoofTool, HvoScopes.RoofControl));
            services.AddSingleton(new ToolScopeRequirement(UrgentTool, HvoScopes.WeatherRead, HvoScopes.NotifyUrgent));
            services.AddMcpServer().WithTools<TestTools>();
        }));

    private WebApplication CreateKestrelApp(string secretsDirectory, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Listeners:PrivatePort"] = "0",
            ["Listeners:PublicPort"] = "0",
            ["Secrets:Directory"] = secretsDirectory
        });
        keycloak.ConfigureBackchannel(builder.Services);
        configure?.Invoke(builder);
        return HubApplication.Build(builder);
    }

    private static (Uri Private, Uri Public) ListenerUrls(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
            .Select(address => new Uri(address)).ToArray();
        Assert.Equal(2, addresses.Length);
        Assert.NotEqual(addresses[0].Port, addresses[1].Port);
        return (addresses[0], addresses[1]);
    }

    private static async Task AssertMetadata(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(KeycloakFixture.Audience, body.GetProperty("resource").GetString());
        Assert.Equal(new[] { KeycloakFixture.Issuer }, Strings(body.GetProperty("authorization_servers")));
        Assert.Equal(new[] { "header" }, Strings(body.GetProperty("bearer_methods_supported")));
        Assert.Equal(HvoScopes.AllScopes, Strings(body.GetProperty("scopes_supported")));
        Assert.False(body.TryGetProperty("registration_endpoint", out _));
    }

    private static async Task AssertChallenge(HttpClient client, string? token)
    {
        using var response = await SendMcp(client, token, "initialize", InitializeParameters());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Equal($"resource_metadata=\"{MetadataUrl}\"", challenge.Parameter);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertDiagnostics(HttpClient client, string? key, HttpStatusCode expected, bool bearer = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/diagnostics");
        if (key is not null)
        {
            if (bearer)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }
            else
            {
                request.Headers.Add("X-Api-Key", key);
            }
        }

        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("private", body.GetProperty("listener").GetString());
            Assert.Equal(KeycloakFixture.Issuer, body.GetProperty("issuer").GetString());
            Assert.True(!body.GetRawText().Contains(key!, StringComparison.Ordinal), "Diagnostics included its API key.");
        }
    }

    private static async Task AssertScopeDenied(HttpClient client, string token, string tool)
    {
        using var response = await SendMcp(client, token, "tools/call", new { name = tool });
        var result = (await ReadRpc(response)).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal("insufficient_scope", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static async Task<HttpResponseMessage> SendMcp(HttpClient client, string? token, string method,
        object? parameters = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } })
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (method != "initialize")
        {
            request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request);
    }

    private static object InitializeParameters() => new
    {
        protocolVersion = ProtocolVersion,
        capabilities = new { },
        clientInfo = new { name = "integration-test", version = "1.0" }
    };

    private static async Task<JsonElement> ReadRpc(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            content = Assert.Single(content.Split('\n'), line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        }

        using var document = JsonDocument.Parse(content);
        return document.RootElement.Clone();
    }

    private static string[] Strings(JsonElement element) => element.EnumerateArray().Select(value => value.GetString()!).ToArray();

    private static LogCapture CaptureLogs(IServiceProvider services)
    {
        var capture = new LogCapture(new RedactedConsoleFormatter(services.GetRequiredService<SensitiveLogValues>()));
        services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        return capture;
    }

    private static void AssertAudit(LogCapture capture, string decision, string tool, string scopes)
    {
        var audit = Assert.Single(capture.Lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)),
            entry => entry.GetProperty("category").GetString() == typeof(ToolAuthorization).FullName &&
                entry.GetProperty("eventId").GetInt32() == ToolAuthorization.AuditEvent.Id);
        var fields = audit.GetProperty("fields");
        Assert.Equal(decision, fields.GetProperty("Decision").GetString());
        Assert.Equal(KeycloakFixture.Caller, fields.GetProperty("Caller").GetString());
        Assert.Equal(tool, fields.GetProperty("ToolName").GetString());
        Assert.Equal(scopes, fields.GetProperty("RequiredScopes").GetString());
        var traceId = fields.GetProperty("TraceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(traceId));
        Assert.Equal($"MCP tool authorization {decision} for {KeycloakFixture.Caller} on {tool} requiring {scopes} with trace {traceId}",
            audit.GetProperty("message").GetString());
    }

    private sealed class LogCapture(RedactedConsoleFormatter formatter) : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, formatter, Lines);
        public void Dispose() { }

        private sealed class Logger(string category, RedactedConsoleFormatter formatter, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> format)
            {
                using var writer = new StringWriter();
                formatter.Write(new LogEntry<TState>(logLevel, category, eventId, state, exception, format), null, writer);
                lines.Enqueue(writer.ToString());
            }
        }
    }

    private sealed class TestDirectory(string prefix) : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory(prefix);
        public string FullName => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class DiagnosticsLogStartupFilter(ILoggerFactory logging) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var logger = logging.CreateLogger("HVO.McpHub.TestDiagnostics");
            app.Use((context, following) =>
            {
                if (context.Features.Get<ListenerBoundary>() == ListenerBoundary.Private &&
                    context.Request.Path == "/diagnostics")
                {
                    var credential = context.Request.Headers["X-Api-Key"].FirstOrDefault()
                        ?? context.Request.Headers.Authorization.FirstOrDefault();
                    if (credential is not null)
                    {
                        logger.LogInformation("Diagnostics fixture received {Payload}", credential);
                    }
                }

                return following(context);
            });
            next(app);
        };
    }

    private sealed class TestTools
    {
        [McpServerTool(Name = RoofTool), Description("Test fixture")]
        public static string Roof() => "test tool ran";

        [McpServerTool(Name = UrgentTool), Description("Test fixture")]
        public static string Urgent() => "test tool ran";

    }
}
