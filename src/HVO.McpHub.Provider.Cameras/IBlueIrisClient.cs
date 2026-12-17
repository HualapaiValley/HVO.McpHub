using HVO.McpHub.Abstractions;

namespace HVO.McpHub.Provider.Cameras;

public interface IBlueIrisClient
{
    Task<CameraSummary[]> ListAsync(CancellationToken cancellationToken);

    Task<CameraImage> GetSnapshotAsync(
        string camera, int? width, int? quality, int decode, bool clean, CancellationToken cancellationToken);

    Task<CameraAlert[]> GetAlertsAsync(
        string? camera, string? start, string? end, string? view, string? search, int? limit, CancellationToken cancellationToken);

    Task<CameraImage> GetAlertImageAsync(
        string alertPath, bool fullJpeg, int? width, int? quality, CancellationToken cancellationToken);

    ValueTask<ProviderHealth> ProbeAsync(CancellationToken cancellationToken);
}

public sealed record CameraSummary(
    string ShortName, string? DisplayName, bool? IsEnabled, bool? IsOnline, bool? IsNoSignal,
    bool? IsMotion, bool? IsTriggered, bool? IsRecording, double? Fps, int? Width, int? Height,
    long? AlertUtc, int? NewAlerts, string? Error);

public sealed record CameraAlert(
    string Camera, string Path, string? Clip, long? Date, string? Memo, long? Msec, long? Offset,
    int? TriggerOffset, string? Res, int? Zones, long? Flags, string? FileSize, string? NewAlertTime);

public sealed record CameraImage(string Camera, string? AlertPath, byte[] Jpeg);

internal sealed class BlueIrisException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    internal static BlueIrisException InvalidRequest(string message) => new("invalid_request", message);
    internal static BlueIrisException InvalidResponse() =>
        new("upstream_invalid_response", "Blue Iris returned an invalid response.");
    internal static BlueIrisException Rejected() =>
        new("upstream_rejected", "Blue Iris rejected the request.");
    internal static BlueIrisException Unavailable() =>
        new("upstream_unavailable", "Blue Iris is unavailable.");
}
