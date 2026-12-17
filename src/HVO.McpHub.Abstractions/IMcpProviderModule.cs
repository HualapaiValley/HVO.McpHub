namespace HVO.McpHub.Abstractions;

public interface IMcpProviderModule
{
    string Name { get; }

    IReadOnlyCollection<string> RequiredScopes { get; }

    ProviderConfiguration Configuration { get; }

    ValueTask<ProviderHealth> CheckHealthAsync(CancellationToken cancellationToken);
}

/// <summary>Provider configuration that is safe to publish in diagnostics.</summary>
public sealed record ProviderConfiguration(bool Enabled, bool HasApiKey);

public enum ProviderHealthStatus
{
    Healthy,
    Degraded,
    Unhealthy
}

/// <summary>Operational status with a fixed, non-secret summary.</summary>
public sealed record ProviderHealth(ProviderHealthStatus Status, string Summary);
