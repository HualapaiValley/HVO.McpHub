using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HVO.McpHub.IntegrationTests;

public class HealthCheckCommandTests
{
    [Theory]
    [InlineData(200, 0)]
    [InlineData(204, 1)]
    [InlineData(307, 1)]
    [InlineData(503, 1)]
    [InlineData(null, 1)]
    public async Task ProbeUsesConfiguredLoopbackPortAndRequiresHttp200(int? status, int expectedExitCode)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapGet("/health/live", async (HttpContext context) =>
        {
            if (status is null)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                return;
            }

            context.Response.StatusCode = status.Value;
            if (status == 307)
            {
                context.Response.Headers.Location = "/healthy";
            }
        });
        app.MapGet("/healthy", () => Results.Ok());
        await app.StartAsync();

        var port = new Uri(Assert.Single(app.Urls)).Port;
        Assert.Equal(expectedExitCode, await RunProbeAsync(port.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task ProbeFailsWhenPortIsUnreachable()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        Assert.Equal(1, await RunProbeAsync(port.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task ProbeFailsSilentlyForInvalidPort()
    {
        Assert.Equal(1, await RunProbeAsync("fixture-invalid-port"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProbeFailsSilentlyForInvalidJsonConfiguration(bool duplicateKey)
    {
        var json = duplicateKey
            ? """{"fixture-key-marker":1,"fixture-key-marker":2}"""
            : """{"fixture-key-marker":""";
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "appsettings.json"), json);
            Assert.Equal(1, await RunProbeAsync("8080", directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<int> RunProbeAsync(string port, string? workingDirectory = null)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? AppContext.BaseDirectory
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--healthcheck");
        start.Environment["Listeners__PrivatePort"] = port;

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }

        Assert.True((await output).Length == 0, "The healthcheck wrote to stdout.");
        Assert.True((await error).Length == 0, "The healthcheck wrote to stderr.");
        return process.ExitCode;
    }
}
