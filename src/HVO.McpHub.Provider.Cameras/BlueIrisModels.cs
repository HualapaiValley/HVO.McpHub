using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.McpHub.Provider.Cameras;

internal sealed record BlueIrisEnvelope(
    [property: JsonPropertyName("result")] string? Result,
    [property: JsonPropertyName("session")] string? Session,
    [property: JsonPropertyName("data")] JsonElement Data);

internal sealed record BlueIrisCamera(
    [property: JsonPropertyName("optionValue")] string ShortName,
    [property: JsonPropertyName("optionDisplay")] string? DisplayName,
    [property: JsonPropertyName("BPS")] double? Bps,
    [property: JsonPropertyName("BPS2")] double? Bps2,
    [property: JsonPropertyName("FPS")] double? Fps,
    [property: JsonPropertyName("FPS2")] double? Fps2,
    [property: JsonPropertyName("alertutc")] long? AlertUtc,
    [property: JsonPropertyName("isOnline")] bool? IsOnline,
    [property: JsonPropertyName("isNoSignal")] bool? IsNoSignal,
    [property: JsonPropertyName("group")] JsonElement Group,
    [property: JsonPropertyName("isEnabled")] bool? IsEnabled,
    [property: JsonPropertyName("isMotion")] bool? IsMotion,
    [property: JsonPropertyName("isTriggered")] bool? IsTriggered,
    [property: JsonPropertyName("isRecording")] bool? IsRecording,
    [property: JsonPropertyName("width")] int? Width,
    [property: JsonPropertyName("height")] int? Height,
    [property: JsonPropertyName("newalerts")] int? NewAlerts,
    [property: JsonPropertyName("lastalert")] long? LastAlert,
    [property: JsonPropertyName("error")] string? Error)
{
    public bool IsPhysical => (Group.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) &&
        CamerasProviderOptions.IsPhysicalCameraName(ShortName);

    public bool IsValid => !string.IsNullOrEmpty(ShortName) &&
        IsFinite(Bps) && IsFinite(Bps2) && IsFinite(Fps) && IsFinite(Fps2);

    private static bool IsFinite(double? value) => value is null || double.IsFinite(value.Value);
}

internal sealed record BlueIrisAlert(
    [property: JsonPropertyName("camera")] string? Camera,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("clip")] string? Clip,
    [property: JsonPropertyName("date")] long? Date,
    [property: JsonPropertyName("memo")] string? Memo,
    [property: JsonPropertyName("msec")] long? Msec,
    [property: JsonPropertyName("offset")] long? Offset,
    [property: JsonPropertyName("triggeroffset")] int? TriggerOffset,
    [property: JsonPropertyName("res")] string? Res,
    [property: JsonPropertyName("zones")] int? Zones,
    [property: JsonPropertyName("flags")] long? Flags,
    [property: JsonPropertyName("filesize")] string? FileSize,
    [property: JsonPropertyName("newalerttime")] string? NewAlertTime);
