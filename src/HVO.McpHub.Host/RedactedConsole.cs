using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace HVO.McpHub.Host;

internal sealed partial class SensitiveLogValues(IConfiguration configuration, IHttpContextAccessor accessor)
{
    private const string Redacted = "[REDACTED]";

    public string Identifier(string? value) => value switch
    {
        null or "" => "(none)",
        _ when value.Length <= 128 && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':') => Redact(value),
        _ => Redacted
    };

    public string Redact(string value, IEnumerable<string>? additionalSecrets = null)
    {
        var headers = accessor.HttpContext?.Request.Headers;
        var authorization = headers?.Authorization.ToString();
        var bearer = authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
            ? authorization["Bearer ".Length..]
            : null;

        string?[] knownSecrets =
        [
            configuration["Diagnostics:ApiKey"], headers?["X-Api-Key"].ToString(), authorization, bearer,
            .. additionalSecrets ?? []
        ];
        foreach (var secret in knownSecrets.Where(secret => !string.IsNullOrEmpty(secret))
            .OrderByDescending(secret => secret!.Length))
        {
            value = value.Replace(secret!, Redacted, StringComparison.Ordinal);
        }

        value = LabeledSecret().Replace(value, match => match.Groups[1].Value + Redacted);
        return Token().Replace(value, Redacted);
    }

    public static bool IsSensitiveProperty(string name) => SensitiveName().IsMatch(name);

    [GeneratedRegex(@"^(authorization|x[-_]?api[-_]?key|api[-_]?key|client[-_]?secret|password|bearer|access[-_]?token|refresh[-_]?token)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveName();

    [GeneratedRegex("""((?:authorization|x[-_]?api[-_]?key|api[-_]?key|client[-_]?secret|password|access[-_]?token|refresh[-_]?token)["']?\s*[:=]\s*)(?:(?:Bearer|Basic)\s+)?(?:"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'|[^\s&,;\]}]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LabeledSecret();

    [GeneratedRegex(@"\bBearer\s+[^\s,;""'\]}]+|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*",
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

        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in properties)
        {
            fields[redaction.Redact(key, secrets)] = SensitiveLogValues.IsSensitiveProperty(key)
                ? "[REDACTED]"
                : redaction.Redact(value?.ToString() ?? "", secrets);
        }

        writer.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.UtcNow,
            level = entry.LogLevel.ToString(),
            category = redaction.Redact(entry.Category, secrets),
            eventId = entry.EventId.Id,
            message = redaction.Redact(entry.Formatter(entry.State, null), secrets),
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
