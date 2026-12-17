using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace HVO.McpHub.Provider.Weather;

internal static partial class WeatherHistoryQuery
{
    public static string Build(string path, string? start, string? end, string? stationId, int? limit = null)
    {
        var from = Parse(start);
        var to = Parse(end);
        var day = TimeSpan.FromDays(1);
        if ((from is { } first && to is { } last && (last <= first || last - first > day)) ||
            (to is null && from?.UtcDateTime > DateTime.MaxValue - day) ||
            (from is null && to?.UtcDateTime < DateTime.MinValue + day))
        {
            throw new WeatherApiException("invalid_request", "End must follow start by no more than 24 hours.");
        }

        if (limit is < 1 or > 168)
        {
            throw new WeatherApiException("invalid_request", "Limit must be from 1 to 168.");
        }

        if (stationId is { Length: > 64 })
        {
            throw new WeatherApiException("invalid_request", "Station ID must be at most 64 characters.");
        }

        return QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["start"] = start,
            ["end"] = end,
            ["stationId"] = stationId,
            ["limit"] = limit?.ToString(CultureInfo.InvariantCulture)
        });
    }

    private static DateTimeOffset? Parse(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (IsoInstant().IsMatch(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
        {
            return timestamp;
        }

        throw new WeatherApiException("invalid_request", "Use ISO 8601 dates with Z or an explicit UTC offset.");
    }

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,7})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex IsoInstant();
}
