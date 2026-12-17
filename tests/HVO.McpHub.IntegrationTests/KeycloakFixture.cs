using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using HVO.McpHub.Abstractions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace HVO.McpHub.IntegrationTests;

public sealed class KeycloakFixture : IDisposable
{
    public const string Issuer = "https://auth.hualapaivalleyobservatory.org/realms/hvo";
    public const string Audience = "https://mcp.hualapaivalleyobservatory.org/mcp";
    public const string Caller = "orca-janus";
    private const string KeyId = "test-jwks-key";
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RSA _otherRsa = RSA.Create(2048);

    public void ConfigureBackchannel(IServiceCollection services) =>
        services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
            options => options.BackchannelHttpHandler = new DiscoveryHandler(_rsa.ExportParameters(false)));

    public string CreateToken(string? scope = HvoScopes.WeatherRead, string variant = "valid", params string[] scp)
    {
        var signingKey = new RsaSecurityKey(variant == "wrong signature" ? _otherRsa : _rsa) { KeyId = KeyId };
        SigningCredentials? signing = variant switch
        {
            "none" => null,
            "HS256" => new SigningCredentials(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)),
                SecurityAlgorithms.HmacSha256),
            "PS256" => new SigningCredentials(signingKey, SecurityAlgorithms.RsaSsaPssSha256),
            _ => new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
        };
        var audience = variant switch
        {
            "wrong audience" => "https://resource.example/mcp",
            "audience trailing slash" => Audience + "/",
            "missing audience" => null,
            _ => Audience
        };

        var claims = new List<Claim> { new("sub", "test-service-account"), new("azp", Caller) };
        if (scope is not null)
        {
            claims.Add(new Claim("scope", scope));
        }

        claims.AddRange(scp.Select(value => new Claim("scp", value)));

        var now = DateTime.UtcNow;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: variant == "wrong issuer" ? "https://issuer.example/realms/other" : Issuer,
            audience: audience,
            claims: claims,
            notBefore: now.AddMinutes(-5),
            expires: now.AddMinutes(variant == "expired" ? -1 : 5),
            signingCredentials: signing));
    }

    public void Dispose()
    {
        _rsa.Dispose();
        _otherRsa.Dispose();
    }

    private sealed class DiscoveryHandler(RSAParameters key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri;
            HttpContent? content = url switch
            {
                Issuer + "/.well-known/openid-configuration" => JsonContent.Create(new
                {
                    issuer = Issuer,
                    jwks_uri = Issuer + "/protocol/openid-connect/certs"
                }),
                Issuer + "/protocol/openid-connect/certs" => JsonContent.Create(new
                {
                    keys = new[]
                    {
                        new { kty = "RSA", kid = KeyId, use = "sig", n = Base64UrlEncoder.Encode(key.Modulus),
                            e = Base64UrlEncoder.Encode(key.Exponent) }
                    }
                }),
                _ => null
            };
            return Task.FromResult(content is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
