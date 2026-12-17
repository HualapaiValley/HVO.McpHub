using System.ComponentModel;
using System.Diagnostics;
using System.Security.Claims;
using HVO.McpHub.Abstractions;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HVO.McpHub.Host;

internal static class HubTools
{
    private const string IdentityToolName = "hub_get_identity";

    public const string ServiceName = "HVO.McpHub";
    public static string ServiceVersion { get; } = typeof(HubTools).Assembly.GetName().Version!.ToString();

    public static IMcpServerBuilder AddHubTools(this IServiceCollection services)
    {
        services.AddSingleton(new ToolScopeRequirement(IdentityToolName, HvoScopes.WeatherRead));
        services.AddSingleton<ToolAuthorization>();
        return services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = ServiceName, Version = ServiceVersion };
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<IdentityTool>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => (context, cancellationToken) =>
                context.Services!.GetRequiredService<ToolAuthorization>().Authorize(context, next, cancellationToken)));
    }

    private sealed class IdentityTool
    {
        [McpServerTool(Name = IdentityToolName, UseStructuredContent = true, ReadOnly = true)]
        [Description("Returns the authenticated client ID, granted HVO scopes, and Hub version.")]
        public static Identity GetIdentity(IHttpContextAccessor accessor)
        {
            var user = accessor.HttpContext!.User;
            return new Identity(
                CallerClaims.ClientId(user),
                CallerClaims.Scopes(user).Order(StringComparer.Ordinal).ToArray(),
                ServiceName,
                ServiceVersion);
        }
    }

    public sealed record Identity(string? ClientId, string[] Scopes, string Service, string Version);
}

internal sealed class ToolAuthorization(
    IEnumerable<ToolScopeRequirement> requirements,
    ILogger<ToolAuthorization> logger,
    IHttpContextAccessor accessor)
{
    internal static readonly EventId AuditEvent = new(1001, "McpToolAuthorization");

    internal static readonly EventId OutcomeEvent = new(1002, "McpToolOutcome");

    private readonly Dictionary<string, ToolScopeRequirement> _requirements =
        requirements.ToDictionary(requirement => requirement.ToolName, StringComparer.Ordinal);

    public void ValidateRegistrations(IEnumerable<McpServerTool> tools)
    {
        foreach (var tool in tools)
        {
            if (!_requirements.ContainsKey(tool.ProtocolTool.Name))
            {
                throw new InvalidOperationException($"MCP tool '{tool.ProtocolTool.Name}' has no scope requirement.");
            }
        }
    }

    public async ValueTask<CallToolResult> Authorize(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken cancellationToken)
    {
        var user = context.User;
        var toolName = (context.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name;
        _requirements.TryGetValue(toolName ?? "", out var requirement);
        var scopes = user is null ? [] : CallerClaims.Scopes(user);
        var allowed = user?.Identity?.IsAuthenticated == true &&
            requirement is not null && requirement.Scopes.All(scopes.Contains);

        var caller = SensitiveLogValues.Identifier(CallerClaims.ClientId(user) ?? user?.FindFirstValue("sub"));
        var tool = SensitiveLogValues.Identifier(toolName);
        var trace = Activity.Current?.TraceId.ToString() ?? accessor.HttpContext?.TraceIdentifier;
        logger.LogInformation(AuditEvent,
            "MCP tool authorization {Decision} for {Caller} on {ToolName} requiring {RequiredScopes} with trace {TraceId}",
            allowed ? "allow" : "deny",
            caller, tool, requirement is null ? "" : string.Join(' ', requirement.Scopes), trace);

        if (allowed)
        {
            var result = await next(context, cancellationToken);
            logger.LogInformation(OutcomeEvent, "MCP tool outcome {Outcome} for {Caller} on {ToolName} with trace {TraceId}",
                result.IsError == true ? "error" : "success", caller, tool, trace);
            return result;
        }

        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = "insufficient_scope" }]
        };
    }
}

internal static class CallerClaims
{
    public static string? ClientId(ClaimsPrincipal? user) =>
        user?.FindFirstValue("azp") ?? user?.FindFirstValue("client_id");

    public static HashSet<string> Scopes(ClaimsPrincipal user)
    {
        var claimType = user.HasClaim(claim => claim.Type == "scope") ? "scope" : "scp";
        return user.Claims.Where(claim => string.Equals(claim.Type, claimType, StringComparison.Ordinal))
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(scope => HvoScopes.AllScopes.Contains(scope, StringComparer.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
    }
}
