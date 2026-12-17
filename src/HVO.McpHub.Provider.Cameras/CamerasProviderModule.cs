using HVO.McpHub.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace HVO.McpHub.Provider.Cameras;

public sealed class CamerasProviderModule(IOptions<CamerasProviderOptions> options, IBlueIrisClient client)
    : IMcpProviderModule
{
    private static readonly IReadOnlyCollection<string> Scopes = Array.AsReadOnly([HvoScopes.CamerasRead]);

    public string Name => "Cameras";
    public IReadOnlyCollection<string> RequiredScopes => Scopes;
    public ProviderConfiguration Configuration => new(options.Value.Enabled, HasApiKey: false);

    public ValueTask<ProviderHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
        client.ProbeAsync(cancellationToken);

    public static void Register(IMcpServerBuilder server)
    {
        var services = server.Services;
        services.AddOptions<CamerasProviderOptions>()
            .BindConfiguration(CamerasProviderOptions.SectionName)
            .Validate(options => options.HasValidBaseUrl(),
                "Cameras requires an absolute HTTP(S) BaseUrl without credentials, query or fragment when enabled.")
            .Validate(options => options.HasValidCredentials(), "The Cameras credential configuration is invalid.")
            .Validate(options => options.HasValidAllowedCameras(), "The Cameras allowlist configuration is invalid.")
            .Validate(options => options.HasValidLimits(), "One or more Cameras limits are out of range.")
            .ValidateOnStart();

        services.AddHttpClient(BlueIrisCameraClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(BlueIrisCameraClient.CreateHandler)
            .RemoveAllLoggers();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBlueIrisClient, BlueIrisCameraClient>();
        services.AddSingleton<IMcpProviderModule, CamerasProviderModule>();

        foreach (var name in new[] { CamerasTools.ListName, CamerasTools.SnapshotName, CamerasTools.AlertsName, CamerasTools.AlertImageName })
        {
            services.AddSingleton(new ToolScopeRequirement(name, Scopes.ToArray()));
        }

        server.WithTools<CamerasTools>();
    }
}
