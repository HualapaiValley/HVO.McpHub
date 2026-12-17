using System.Net;
using System.Security.Cryptography;
using System.Text;
using HVO.McpHub.Abstractions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace HVO.McpHub.Host;

internal static class HubApplication
{
    public const string McpPath = "/mcp";
    public const string MetadataRootPath = "/.well-known/oauth-protected-resource";
    public const string MetadataResourcePath = MetadataRootPath + McpPath;

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.Configuration.AddFileSecrets();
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
        builder.Services.AddHubTools();

        var app = builder.Build();
        // Validate the tool scope registry before accepting requests.
        app.Services.GetRequiredService<ToolAuthorization>();
        // TestServer has no Kestrel connections and represents the private in-process listener.
        var testServer = app.Services.GetRequiredService<IServer>().GetType().FullName
            is "Microsoft.AspNetCore.TestHost.TestServer";

        app.Use(async (context, next) =>
        {
            var listener = context.Features.Get<ListenerBoundary>();
            if (listener == ListenerBoundary.Private || (listener is null && testServer) ||
                (listener == ListenerBoundary.Public &&
                    context.Request.Path.Value is McpPath or MetadataRootPath or MetadataResourcePath))
            {
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapMcp(McpPath).RequireAuthorization(HubAuthentication.Policy);
        app.MapGet(MetadataRootPath, ProtectedResourceMetadata).AllowAnonymous();
        app.MapGet(MetadataResourcePath, ProtectedResourceMetadata).AllowAnonymous();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));
        app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
        app.MapGet("/diagnostics", Diagnostics);
        return app;
    }

    private static IResult ProtectedResourceMetadata(IOptions<AuthOptions> options) => Results.Ok(new
    {
        resource = options.Value.Audience,
        authorization_servers = new[] { options.Value.Authority },
        bearer_methods_supported = new[] { "header" },
        scopes_supported = HvoScopes.AllScopes
    });

    private static IResult Diagnostics(HttpContext context, IConfiguration configuration, IOptions<AuthOptions> auth)
    {
        var configuredKey = configuration["Diagnostics:ApiKey"];
        if (string.IsNullOrWhiteSpace(configuredKey))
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

        if (presentedKey is null || !CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey)),
            SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey))))
        {
            return Results.Unauthorized();
        }

        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Results.Ok(new
        {
            status = "ready",
            service = HubTools.ServiceName,
            version = HubTools.ServiceVersion,
            runtime = Environment.Version.ToString(),
            listener = "private",
            issuer = auth.Value.Authority
        });
    }

    private sealed class ListenerBoundary
    {
        public static readonly ListenerBoundary Private = new();
        public static readonly ListenerBoundary Public = new();
    }
}

internal sealed class ListenerOptions
{
    public string BindAddress { get; set; } = IPAddress.Loopback.ToString();
    public int PrivatePort { get; set; } = 8080;
    public int PublicPort { get; set; } = 8443;

    public bool IsValid() =>
        IPAddress.TryParse(BindAddress, out _) &&
        PrivatePort is >= 0 and <= IPEndPoint.MaxPort &&
        PublicPort is >= 0 and <= IPEndPoint.MaxPort &&
        (PrivatePort == 0 || PrivatePort != PublicPort);
}
