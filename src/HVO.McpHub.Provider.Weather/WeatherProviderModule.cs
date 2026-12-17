using HVO.McpHub.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace HVO.McpHub.Provider.Weather;

public sealed class WeatherProviderModule(IOptions<WeatherProviderOptions> options, IWeatherApiClient client)
    : IMcpProviderModule
{
    private static readonly IReadOnlyCollection<string> Scopes = Array.AsReadOnly([HvoScopes.WeatherRead]);

    public string Name => "Weather";
    public IReadOnlyCollection<string> RequiredScopes => Scopes;
    public ProviderConfiguration Configuration => new(options.Value.Enabled, options.Value.HasApiKey);

    public ValueTask<ProviderHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
        client.ProbeAsync(cancellationToken);

    public static void Register(IMcpServerBuilder server)
    {
        var services = server.Services;
        services.AddOptions<WeatherProviderOptions>()
            .BindConfiguration(WeatherProviderOptions.SectionName)
            .Validate(options => !options.Enabled || options.HasValidBaseUrl(),
                "Enabled Weather requires an absolute HTTP(S) BaseUrl without credentials, query or fragment.")
            .Validate(options => options.TimeoutSeconds is >= 1 and <= 60,
                "Weather TimeoutSeconds must be from 1 to 60.")
            .Validate(options => options.HasValidApiKey(), "The Weather API key configuration is invalid.")
            .ValidateOnStart();

        services.AddHttpClient(HvoWebSiteWeatherClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(HvoWebSiteWeatherClient.CreateHandler)
            .RemoveAllLoggers();
        services.AddSingleton<IWeatherApiClient, HvoWebSiteWeatherClient>();
        services.AddSingleton<IMcpProviderModule, WeatherProviderModule>();
        services.TryAddSingleton(TimeProvider.System);

        foreach (var name in new[] { WeatherTools.CurrentName, WeatherTools.HighsLowsName, WeatherTools.HourlyName })
        {
            services.AddSingleton(new ToolScopeRequirement(name, Scopes.ToArray()));
        }

        server.WithTools<WeatherTools>();
    }
}
