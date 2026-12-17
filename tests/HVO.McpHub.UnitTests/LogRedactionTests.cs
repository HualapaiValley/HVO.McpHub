using System.Security.Cryptography;
using System.Text.Json;
using HVO.McpHub.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HVO.McpHub.UnitTests;

public sealed class LogRedactionTests
{
    [Fact]
    public void FormatterRedactsCredentialsInMessagesAndStructuredFields()
    {
        var bearer = NewValue();
        var apiKey = NewValue();
        var wrongApiKey = NewValue();
        var clientSecret = NewValue();
        var password = NewValue();
        var context = new DefaultHttpContext();
        context.Request.Path = "/diagnostics";
        context.Request.Headers.Authorization = "Bearer " + bearer;
        context.Request.Headers["X-Api-Key"] = wrongApiKey;

        var formatter = new RedactedConsoleFormatter(
            new SensitiveLogValues(new DiagnosticsApiKey(apiKey), new HttpContextAccessor { HttpContext = context }));
        KeyValuePair<string, object?>[] fields =
        [
            new("Authorization", context.Request.Headers.Authorization.ToString()),
            new("X-Api-Key", wrongApiKey),
            new("Keycloak:ClientSecret", clientSecret),
            new("Login.Password", password),
            new("Decision", "deny")
        ];

        var entry = new LogEntry<KeyValuePair<string, object?>[]>(LogLevel.Warning, "test", new EventId(1),
            fields, new InvalidOperationException(apiKey),
            (_, _) => $"Bearer {bearer} X-Api-Key: {wrongApiKey} configured {apiKey} client_secret={clientSecret} password=\"{password}\"");
        using var writer = new StringWriter();
        formatter.Write(entry, null, writer);

        var output = writer.ToString();
        foreach (var credential in new[] { bearer, apiKey, wrongApiKey, clientSecret, password })
        {
            Assert.True(!output.Contains(credential, StringComparison.Ordinal), "A credential appeared in captured logs.");
        }

        using var document = JsonDocument.Parse(output);
        var loggedFields = document.RootElement.GetProperty("fields");
        Assert.Equal("deny", loggedFields.GetProperty("Decision").GetString());
        foreach (var field in fields[..^1])
        {
            Assert.Equal("[REDACTED]", loggedFields.GetProperty(field.Key).GetString());
        }
    }

    [Fact]
    public void FormatterRedactsLabeledCredentialsWithoutRequestContext()
    {
        var value = NewValue();
        var redaction = new SensitiveLogValues(new DiagnosticsApiKey(null), new HttpContextAccessor());

        foreach (var text in new[] { $"Bearer {value}", $"Authorization: Basic {value}", $"X-Api-Key: {value}",
            $"{{\"client_secret\":\"{value}\"}}", $"password='{value}'" })
        {
            Assert.True(!redaction.Redact(text).Contains(value, StringComparison.Ordinal),
                "An unstructured credential appeared in captured logs.");
        }
    }

    [Theory]
    [InlineData("Keycloak:ClientSecret")]
    [InlineData("Keycloak.Client-Secret")]
    [InlineData("Login.Password")]
    [InlineData("Auth__AccessToken")]
    [InlineData("Diagnostics:ApiKey")]
    [InlineData("foo/token")]
    [InlineData("foo_refresh-token")]
    [InlineData("Http.Request/X_Api-Key")]
    public void QualifiedLogKeysIdentifySensitiveValues(string propertyName)
    {
        Assert.True(SensitiveLogValues.IsSensitiveProperty(propertyName));
    }

    private static string NewValue() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
