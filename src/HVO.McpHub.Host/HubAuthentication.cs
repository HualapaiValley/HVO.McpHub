using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace HVO.McpHub.Host;

internal static class HubAuthentication
{
    public const string Policy = "McpBearer";

    public static bool IsMcpEndpoint(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>()?.Policy == Policy;

    public static void AddHubAuthentication(this IServiceCollection services)
    {
        services.AddOptions<AuthOptions>()
            .BindConfiguration("Auth")
            .Validate(options => options.IsValid(), "Configure valid absolute OAuth issuer, resource, and metadata URLs.")
            .Validate(options => options.AllowedOrigins.All(origin => McpOriginPolicy.Normalize(origin) is not null),
                "Auth:AllowedOrigins must contain only HTTP or HTTPS origins.")
            .ValidateOnStart();
        services.AddSingleton<McpOriginPolicy>();

        services.AddAuthentication().AddJwtBearer();
        services.AddAuthorizationBuilder().AddPolicy(Policy, policy =>
            policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser());

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthOptions>>((jwt, options) =>
            {
                var auth = options.Value;
                jwt.Authority = auth.Authority;
                jwt.Audience = auth.Audience;
                jwt.RequireHttpsMetadata = auth.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;
                jwt.IncludeErrorDetails = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = auth.Authority,
                    // Discovery contributes signing keys. The configured issuer alone is trusted.
                    IssuerValidator = (issuer, _, _) => string.Equals(issuer, auth.Authority, StringComparison.Ordinal)
                        ? issuer
                        : throw new SecurityTokenInvalidIssuerException("The token issuer is invalid."),
                    ValidateAudience = true,
                    ValidAudience = auth.Audience,
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
                };
                jwt.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        // The private diagnostics endpoint uses a separate API key.
                        if (!IsMcpEndpoint(context.HttpContext))
                        {
                            context.NoResult();
                        }

                        return Task.CompletedTask;
                    },
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        var metadataUrl = new Uri(auth.PublicResourceMetadataUrl).AbsoluteUri;
                        context.Response.Headers[HeaderNames.WWWAuthenticate] =
                            $"Bearer resource_metadata=\"{metadataUrl}\"";
                        return Task.CompletedTask;
                    }
                };
            });
    }
}

internal sealed class AuthOptions
{
    public string Authority { get; set; } = "";
    public string Audience { get; set; } = "";
    public string PublicResourceMetadataUrl { get; set; } = "";
    public bool RequireHttpsMetadata { get; set; } = true;
    public string[] AllowedOrigins { get; set; } = [];

    public bool IsValid() =>
        IsWebUrl(Authority, RequireHttpsMetadata) &&
        IsWebUrl(Audience, requireHttps: true) &&
        IsWebUrl(PublicResourceMetadataUrl, requireHttps: true);

    private static bool IsWebUrl(string value, bool requireHttps) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || (!requireHttps && uri.Scheme == Uri.UriSchemeHttp)) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '"' or '\\');
}

internal sealed class McpOriginPolicy(IOptions<AuthOptions> options)
{
    private readonly HashSet<string> _allowed = options.Value.AllowedOrigins
        .Select(origin => Normalize(origin)!)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool Allows(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(HeaderNames.Origin, out var origins))
        {
            return true;
        }

        return origins.Count == 1 && Normalize(origins[0]) is { } origin && _allowed.Contains(origin);
    }

    internal static string? Normalize(string? origin)
    {
        if (origin is null || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !origin.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var authority = origin.AsSpan(uri.Scheme.Length + "://".Length);
        if (authority.IsEmpty || authority.ContainsAny("/?#@\\%,") ||
            origin.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            !uri.IsWellFormedOriginalString())
        {
            return null;
        }

        return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }
}
