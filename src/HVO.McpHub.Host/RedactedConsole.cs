using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace HVO.McpHub.Host;

internal sealed partial class SensitiveLogValues(DiagnosticsApiKey diagnostics, IHttpContextAccessor accessor)
{
    internal const string Redacted = "[REDACTED]";

    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "apikey", "clientsecret", "username", "password", "bearer", "token", "accesstoken",
        "refreshtoken", "session", "sessionid", "license", "usernamefile", "passwordfile"
    };

    public static string Identifier(string? value) => value switch
    {
        null or "" => "(none)",
        _ when value.Length <= 128 && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':') => value,
        _ => Redacted
    };

    public string Redact(string value, IEnumerable<string>? additionalSecrets = null, bool includeRequestSecrets = true)
    {
        var secrets = new List<string>();
        if (diagnostics.ConfiguredValue is { } configured)
        {
            secrets.Add(configured);
        }

        if (includeRequestSecrets && accessor.HttpContext is { } context)
        {
            foreach (var authorization in context.Request.Headers.Authorization)
            {
                if (authorization is not null && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    AddRequestValue(secrets, authorization["Bearer ".Length..].Trim());
                }
            }

            if (string.Equals(context.Request.Path.Value?.TrimEnd('/'), HubApplication.DiagnosticsPath, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var apiKey in context.Request.Headers["X-Api-Key"])
                {
                    AddRequestValue(secrets, apiKey);
                }
            }
        }

        if (additionalSecrets is not null)
        {
            secrets.AddRange(additionalSecrets.Where(secret => secret.Length > 0));
        }

        foreach (var secret in secrets.OrderByDescending(secret => secret.Length))
        {
            value = value.Replace(secret, Redacted, StringComparison.Ordinal);
        }

        value = LabeledSecret().Replace(value, match => match.Groups[1].Value + Redacted);
        return Token().Replace(value, Redacted);
    }

    private static void AddRequestValue(List<string> secrets, string? value)
    {
        if (value is { Length: >= DiagnosticsApiKey.MinimumLength })
        {
            secrets.Add(value);
        }
    }

    public static bool IsSensitiveProperty(string name)
    {
        var segments = PropertySeparator().Split(name);
        for (var index = 0; index < segments.Length; index++)
        {
            if (SensitiveNames.Contains(segments[index]) ||
                (index > 0 && SensitiveNames.Contains(segments[index - 1] + segments[index])))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"[:./_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex PropertySeparator();

    [GeneratedRegex("""((?:authorization|x[-_]?api[-_]?key|api[-_]?key|client[-_]?secret|user[-_]?name(?:[-_]?file)?|password(?:[-_]?file)?|session(?:[-_]?id)?|license|access[-_]?token|refresh[-_]?token|token)["']?\s*[:=]\s*)(?:(?:Bearer|Basic)\s+)?(?:\[REDACTED\]|"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'|[^\s&,;\]}]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LabeledSecret();

    [GeneratedRegex(@"\bBearer\s+(?:\[REDACTED\]|[^\s,;""'\]}]+)|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}

internal sealed class RedactedConsoleFormatter(SensitiveLogValues redaction) : ConsoleFormatter("redacted")
{
    public override void Write<TState>(in LogEntry<TState> entry, IExternalScopeProvider? scopes, TextWriter writer)
    {
        var properties = (entry.State as IEnumerable<KeyValuePair<string, object?>> ?? [])
            .Where(property => property.Key != "{OriginalFormat}")
            .ToArray();
        var secrets = properties.Where(property => SensitiveLogValues.IsSensitiveProperty(property.Key))
            .Select(property => property.Value?.ToString())
            .OfType<string>()
            .ToArray();

        // Audit state contains only vetted identifiers and server-generated values.
        var isToolAudit = entry.Category == typeof(ToolAuthorization).FullName &&
            (entry.EventId == ToolAuthorization.AuditEvent || entry.EventId == ToolAuthorization.OutcomeEvent);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in properties)
        {
            fields[key] = SensitiveLogValues.IsSensitiveProperty(key)
                ? SensitiveLogValues.Redacted
                : redaction.Redact(value?.ToString() ?? "", secrets, includeRequestSecrets: !isToolAudit);
        }

        writer.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.UtcNow,
            level = entry.LogLevel.ToString(),
            category = entry.Category,
            eventId = entry.EventId.Id,
            message = redaction.Redact(entry.Formatter(entry.State, null), secrets, includeRequestSecrets: !isToolAudit),
            exception = entry.Exception?.GetType().Name,
            fields
        }));
    }
}

internal static class RedactedLogging
{
    public static void UseRedactedConsole(this ILoggingBuilder builder)
    {
        builder.ClearProviders();
        builder.Services.AddSingleton<SensitiveLogValues>();
        builder.AddConsole(options => options.FormatterName = "redacted");
        builder.AddConsoleFormatter<RedactedConsoleFormatter, ConsoleFormatterOptions>();
        // Framework request tracing and MCP message tracing can include untrusted request payloads.
        builder.AddFilter((category, level) =>
            category?.StartsWith("HVO.McpHub.", StringComparison.Ordinal) == true || level >= LogLevel.Warning);
    }
}
