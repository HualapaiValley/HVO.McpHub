using HVO.McpHub.Abstractions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HVO.McpHub.Host;

internal static class HubHealth
{
    private const string HubCheckName = "hub";
    private const string SummaryKey = "summary";

    public static void AddHubHealth(this IServiceCollection services)
    {
        services.AddHealthChecks().AddCheck(HubCheckName, () => HealthCheckResult.Healthy());
        services.AddOptions<HealthCheckServiceOptions>()
            .Configure<IEnumerable<IMcpProviderModule>>((options, modules) =>
            {
                foreach (var module in modules)
                {
                    options.Registrations.Add(new HealthCheckRegistration(
                        module.Name, _ => new ProviderCheck(module), failureStatus: null, tags: null));
                }
            });
    }

    public static void ValidateProviderNames(IEnumerable<IMcpProviderModule> modules)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HubCheckName };
        foreach (var module in modules)
        {
            if (string.IsNullOrWhiteSpace(module.Name) || !names.Add(module.Name))
            {
                throw new InvalidOperationException("Provider names must be non-empty, unique ignoring case, and distinct from 'hub'.");
            }
        }
    }

    public static async Task<IResult> Readiness(HealthCheckService checks, CancellationToken cancellationToken)
    {
        var report = await checks.CheckHealthAsync(cancellationToken);
        return Results.Json(new
        {
            status = report.Status switch
            {
                HealthStatus.Healthy => "ready",
                HealthStatus.Degraded => "degraded",
                _ => "unhealthy"
            },
            health = report.Status.ToString(),
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                health = entry.Value.Status.ToString(),
                summary = Summary(entry.Value)
            })
        }, statusCode: report.Status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
    }

    public static string? Summary(HealthReportEntry entry) =>
        entry.Data.GetValueOrDefault(SummaryKey) as string;

    private sealed class ProviderCheck(IMcpProviderModule module) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            var result = await module.CheckHealthAsync(cancellationToken);
            var status = result.Status switch
            {
                ProviderHealthStatus.Healthy => HealthStatus.Healthy,
                ProviderHealthStatus.Degraded => HealthStatus.Degraded,
                _ => HealthStatus.Unhealthy
            };
            return new HealthCheckResult(status, data: new Dictionary<string, object> { [SummaryKey] = result.Summary });
        }
    }
}
