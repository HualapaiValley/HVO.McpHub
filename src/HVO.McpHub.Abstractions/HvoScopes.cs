namespace HVO.McpHub.Abstractions;

public static class HvoScopes
{
    public const string WeatherRead = "hvo:weather:read";
    public const string PowerRead = "hvo:power:read";
    public const string SkyRead = "hvo:sky:read";
    public const string CamerasRead = "hvo:cameras:read";
    public const string NotifySend = "hvo:notify:send";
    public const string NotifyUrgent = "hvo:notify:urgent";
    public const string RoofRead = "hvo:roof:read";
    public const string RoofControl = "hvo:roof:control";

    public static IReadOnlyList<string> DcrAllowedScopes { get; } = Array.AsReadOnly<string>(
        [WeatherRead, PowerRead, SkyRead, CamerasRead, NotifySend, RoofRead]);

    public static IReadOnlyList<string> PrivilegedScopes { get; } = Array.AsReadOnly<string>(
        [RoofControl, NotifyUrgent]);

    public static IReadOnlyList<string> AllScopes { get; } = Array.AsReadOnly<string>(
        [.. DcrAllowedScopes, .. PrivilegedScopes]);
}
