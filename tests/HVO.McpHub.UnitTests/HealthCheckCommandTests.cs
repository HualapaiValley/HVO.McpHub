using HVO.McpHub.Host;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HVO.McpHub.UnitTests;

public class HealthCheckCommandTests
{
    [Theory]
    [InlineData(null, 8080)]
    [InlineData("8765", 8765)]
    [InlineData("1", 1)]
    [InlineData("65535", 65535)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("65536", null)]
    [InlineData("", null)]
    [InlineData("invalid", null)]
    public void ResolvesOnlyValidPrivatePorts(string? value, int? expected)
    {
        var builder = new ConfigurationBuilder();
        if (value is not null)
        {
            builder.AddInMemoryCollection(new Dictionary<string, string?> { ["Listeners:PrivatePort"] = value });
        }

        Assert.Equal(expected, HealthCheckCommand.ResolvePort(builder.Build()));
    }
}
