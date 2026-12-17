using System.Net;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HVO.McpHub.UnitTests;

public class HealthEndpointTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task UntaggedConnectionCannotReachPrivateHealthEndpoint()
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/health/live", "live")]
    [InlineData("/health/ready", "ready")]
    public async Task HealthEndpointsReturnOkWithJsonStatus(string path, string expectedStatus)
    {
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter, PrivateListenerStartupFilter>()));
        using var client = host.CreateClient();
        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        await using var content = await response.Content.ReadAsStreamAsync();
        using var payload = await JsonDocument.ParseAsync(content);
        Assert.Equal(expectedStatus, payload.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task UnhealthyRegisteredProviderFailsReadinessWithoutFailingLiveness()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, PrivateListenerStartupFilter>();
            services.AddSingleton<IMcpProviderModule, UnhealthyProvider>();
        }));
        using var client = host.CreateClient();
        using var live = await client.GetAsync("/health/live");
        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Unhealthy", payload.RootElement.GetProperty("health").GetString());
        var check = Assert.Single(payload.RootElement.GetProperty("checks").EnumerateArray(),
            entry => entry.GetProperty("name").GetString() == "test-provider");
        Assert.Equal("Unhealthy", check.GetProperty("health").GetString());
    }

    private sealed class UnhealthyProvider : IMcpProviderModule
    {
        public string Name => "test-provider";
        public IReadOnlyCollection<string> RequiredScopes => [HvoScopes.WeatherRead];
        public ProviderConfiguration Configuration => new(true, false);

        public ValueTask<ProviderHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ProviderHealth(ProviderHealthStatus.Unhealthy, "fixture_unhealthy"));
    }
}
