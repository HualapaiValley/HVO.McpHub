namespace HVO.McpHub.Provider.Weather;

public sealed class WeatherProviderOptions
{
    public const string SectionName = "Providers:Weather";

    public bool Enabled { get; set; }
    public string? BaseUrl { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
    public string? ApiKey { get; set; }
    public string? ApiKeyFile { get; set; }

    internal bool HasApiKey => !string.IsNullOrEmpty(ApiKey);

    internal bool HasValidBaseUrl() =>
        BaseUrl is { } value &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 && !value.Contains('@') &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character == '\\') &&
        uri.IsWellFormedOriginalString();

    internal bool HasValidApiKey() =>
        (!HasApiKey || ApiKey!.All(character => character is >= '!' and <= '~')) &&
        (ApiKeyFile is null || HasApiKey);
}
