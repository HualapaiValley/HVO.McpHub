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

    private static async Task<int> RunProbeAsync(string port)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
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

        Assert.Empty(await output);
        Assert.Empty(await error);
        return process.ExitCode;
    }
}
