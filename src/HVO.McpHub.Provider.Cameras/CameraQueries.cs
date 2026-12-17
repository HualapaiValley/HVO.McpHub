using System.Globalization;
using System.Text.RegularExpressions;

namespace HVO.McpHub.Provider.Cameras;

internal static partial class CameraQueries
{
    public static (long Start, long End) AlertWindow(string? start, string? end, TimeProvider clock)
    {
        var to = ParseInstant(end) ?? clock.GetUtcNow();
        var from = ParseInstant(start);
        if (from is null && to.UtcDateTime < DateTime.MinValue.AddDays(1))
        {
            throw InvalidWindow();
        }

        var first = from ?? to.AddDays(-1);
        if (to <= first || to - first > TimeSpan.FromDays(7))
        {
            throw InvalidWindow();
        }

        var startEpoch = first.ToUnixTimeSeconds();
        var endEpoch = to.ToUnixTimeSeconds();
        if (endEpoch <= startEpoch)
        {
            throw BlueIrisException.InvalidRequest("Start and end must span distinct Unix seconds.");
        }

        return (startEpoch, endEpoch);
    }

    public static bool IsAlertPath(string? value) => value is not null && AlertPathPattern().IsMatch(value);

    private static BlueIrisException InvalidWindow() =>
        BlueIrisException.InvalidRequest("End must follow start by no more than seven days.");

    private static DateTimeOffset? ParseInstant(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (IsoInstant().IsMatch(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
        {
            return timestamp.ToUniversalTime();
        }

        throw BlueIrisException.InvalidRequest("Use ISO 8601 dates with Z or an explicit UTC offset.");
    }

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,7})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex IsoInstant();

    [GeneratedRegex(@"\A@[0-9]+(?:\.[a-zA-Z0-9]{1,8})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex AlertPathPattern();
}
