using System.Net;
using System.Security.Cryptography;
using System.Text;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Provider.Cameras;
using HVO.McpHub.Provider.Weather;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using ModelContextProtocol.Server;

namespace HVO.McpHub.Host;

internal static class HubApplication
{
    public const string DiagnosticsPath = "/diagnostics";
    public const string McpPath = "/mcp";
    public const string MetadataRootPath = "/.well-known/oauth-protected-resource";
    public const string MetadataResourcePath = MetadataRootPath + McpPath;

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.Configuration.AddFileSecrets(fileSettings: new Dictionary<string, string>
        {
            [WeatherProviderOptions.SectionName + ":ApiKeyFile"] = "Providers__Weather__ApiKey",
            [CamerasProviderOptions.SectionName + ":UsernameFile"] = "Providers__Cameras__Username",
            [CamerasProviderOptions.SectionName + ":PasswordFile"] = "Providers__Cameras__Password"
        });
        builder.Logging.UseRedactedConsole();

        builder.Services.AddOptions<ListenerOptions>()
            .BindConfiguration("Listeners")
            .Validate(options => options.IsValid(), "Configure a valid IP bind address and distinct listener ports.")
            .ValidateOnStart();
        builder.WebHost.ConfigureKestrel((_, server) =>
        {
            var listeners = server.ApplicationServices.GetRequiredService<IOptions<ListenerOptions>>().Value;
            var address = IPAddress.Parse(listeners.BindAddress);
            // Only the Listeners section configures network endpoints for this host.
            server.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            server.Listen(address, listeners.PrivatePort, endpoint => endpoint.Use(next => connection =>
            {
                connection.Features.Set(ListenerBoundary.Private);
                return next(connection);
            }));
            server.Listen(address, listeners.PublicPort, endpoint => endpoint.Use(next => connection =>
            {
                connection.Features.Set(ListenerBoundary.Public);
                return next(connection);
            }));
        });

        builder.Services.AddHubAuthentication();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(services =>
            new DiagnosticsApiKey(services.GetRequiredService<IConfiguration>()["Diagnostics:ApiKey"]));
        var mcp = builder.Services.AddHubTools();
        WeatherProviderModule.Register(mcp);
        CamerasProviderModule.Register(mcp);
        builder.Services.AddHubHealth();

        var app = builder.Build();
        app.Services.GetRequiredService<ToolAuthorization>()
            .ValidateRegistrations(app.Services.GetServices<McpServerTool>());
        HubHealth.ValidateProviderNames(app.Services.GetServices<IMcpProviderModule>());
        app.Services.GetRequiredService<DiagnosticsApiKey>();
        var originPolicy = app.Services.GetRequiredService<McpOriginPolicy>();

        app.Use(async (context, next) =>
        {
            var listener = context.Features.Get<ListenerBoundary>();
            if (listener == ListenerBoundary.Private ||
                (listener == ListenerBoundary.Public &&
                    context.Request.Path.Value is McpPath or MetadataRootPath or MetadataResourcePath))
            {
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            var isMcp = HubAuthentication.IsMcpEndpoint(context) ||
                string.Equals(context.Request.Path.Value?.TrimEnd('/'), McpPath, StringComparison.OrdinalIgnoreCase);
            if (isMcp && !originPolicy.Allows(context.Request.Headers))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapMcp(McpPath).RequireAuthorization(HubAuthentication.Policy);
        app.MapGet(MetadataRootPath, ProtectedResourceMetadata).AllowAnonymous();
        app.MapGet(MetadataResourcePath, ProtectedResourceMetadata).AllowAnonymous();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", HubHealth.Readiness);
        app.MapGet("/health", HubHealth.Readiness);
        app.MapGet(DiagnosticsPath, Diagnostics);
        return app;
    }

    private static IResult ProtectedResourceMetadata(IOptions<AuthOptions> options) => Results.Ok(new
    {
        resource = options.Value.Audience,
        authorization_servers = new[] { options.Value.Authority },
        bearer_methods_supported = new[] { "header" },
        scopes_supported = HvoScopes.AllScopes
    });

    private static async Task<IResult> Diagnostics(
        HttpContext context, DiagnosticsApiKey apiKey, IOptions<AuthOptions> auth,
        IEnumerable<IMcpProviderModule> modules, HealthCheckService checks, CancellationToken cancellationToken)
    {
        if (!apiKey.IsConfigured)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var apiKeys = context.Request.Headers["X-Api-Key"];
        var authorization = context.Request.Headers.Authorization;
        if (apiKeys.Count > 1 || authorization.Count > 1)
        {
            return Results.Unauthorized();
        }

        var header = authorization.ToString();
        var presentedKey = apiKeys.Count == 1 ? apiKeys[0] : null;
        if (presentedKey is null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            presentedKey = header["Bearer ".Length..];
        }

        if (presentedKey is null || !apiKey.Matches(presentedKey))
        {
            return Results.Unauthorized();
        }

        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        var report = await checks.CheckHealthAsync(cancellationToken);
        return Results.Ok(new
        {
            status = report.Status == HealthStatus.Healthy ? "ready" : report.Status.ToString().ToLowerInvariant(),
            service = HubTools.ServiceName,
            version = HubTools.ServiceVersion,
            runtime = Environment.Version.ToString(),
            listener = "private",
            issuer = auth.Value.Authority,
            providers = modules.Select(module => new
            {
                name = module.Name,
                enabled = module.Configuration.Enabled,
                requiredScopes = module.RequiredScopes,
                hasApiKey = module.Configuration.HasApiKey,
                health = report.Entries[module.Name].Status.ToString(),
                summary = HubHealth.Summary(report.Entries[module.Name])
            })
        });
    }
}

internal sealed class ListenerBoundary
{
    private ListenerBoundary() { }

    public static readonly ListenerBoundary Private = new();
    public static readonly ListenerBoundary Public = new();
}

internal sealed class DiagnosticsApiKey
{
    public const int MinimumLength = 16;

    private readonly byte[]? _digest;

    public DiagnosticsApiKey(string? configuredValue)
    {
        if (configuredValue is { Length: >= MinimumLength } && !string.IsNullOrWhiteSpace(configuredValue))
        {
            ConfiguredValue = configuredValue;
            _digest = Digest(configuredValue);
        }
    }

    public bool IsConfigured => _digest is not null;
    public string? ConfiguredValue { get; }

    public bool Matches(string presentedValue) =>
        _digest is not null && CryptographicOperations.FixedTimeEquals(_digest, Digest(presentedValue));

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

internal sealed class ListenerOptions
{
    public const int DefaultPrivatePort = 8080;

    public string BindAddress { get; set; } = IPAddress.Loopback.ToString();
    public int PrivatePort { get; set; } = DefaultPrivatePort;
    public int PublicPort { get; set; } = 8443;

    public bool IsValid() =>
        IPAddress.TryParse(BindAddress, out _) &&
        PrivatePort is >= 0 and <= IPEndPoint.MaxPort &&
        PublicPort is >= 0 and <= IPEndPoint.MaxPort &&
        (PrivatePort == 0 || PrivatePort != PublicPort);
}
