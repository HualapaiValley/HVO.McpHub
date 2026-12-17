namespace HVO.McpHub.Provider.Cameras;

public sealed class CamerasProviderOptions
{
    public const string SectionName = "Providers:Cameras";

    public bool Enabled { get; set; }
    public string? BaseUrl { get; set; }
    public string? Username { get; set; }
    public string? UsernameFile { get; set; }
    public string? Password { get; set; }
    public string? PasswordFile { get; set; }
    public string[] AllowedCameras { get; set; } = [];
    public bool RequireNonAdminUser { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 10;
    public int MaxWidth { get; set; } = 1280;
    public int MaxQuality { get; set; } = 85;
    public int MaxImageBytes { get; set; } = 2097152;
    public int MaxAlertLimit { get; set; } = 25;
    public int AuthFailureCooldownSeconds { get; set; } = 30;

    internal bool HasValidBaseUrl() =>
        (BaseUrl is null && !Enabled) ||
        (BaseUrl is { } value &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.Host.Length > 0 &&
            uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString() &&
            !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) ||
                character is '@' or '?' or '#' or '\\'));

    internal bool HasValidCredentials() =>
        IsValidCredential(Username, Enabled || UsernameFile is not null) &&
        IsValidCredential(Password, Enabled || PasswordFile is not null);

    internal bool HasValidAllowedCameras() =>
        AllowedCameras is not null && (!Enabled || AllowedCameras.Length > 0) &&
        AllowedCameras.All(IsPhysicalCameraName) &&
        AllowedCameras.Distinct(StringComparer.OrdinalIgnoreCase).Count() == AllowedCameras.Length;

    internal bool HasValidLimits() =>
        TimeoutSeconds is >= 1 and <= 60 && MaxWidth is >= 64 and <= 1280 &&
        MaxQuality is >= 1 and <= 85 && MaxImageBytes is >= 65536 and <= 4194304 &&
        MaxAlertLimit is >= 1 and <= 100 && AuthFailureCooldownSeconds is >= 1 and <= 300;

    internal static bool IsPhysicalCameraName(string? name) =>
        !string.IsNullOrEmpty(name) && name != "." && name[0] != '@' &&
        !name.Equals("index", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        !name.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) ||
            character is '/' or '\\' or '%');

    private static bool IsValidCredential(string? value, bool required) =>
        value is null ? !required : !string.IsNullOrWhiteSpace(value) &&
            value.All(character => character is >= ' ' and <= '~');
}
