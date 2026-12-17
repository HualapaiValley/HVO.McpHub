using System.Globalization;
using System.Net;

namespace HVO.McpHub.Host;

internal static class HealthCheckCommand
{
    public static async Task<int> RunAsync()
    {
        int? port;
        try
        {
            port = ResolvePort(WebApplication.CreateBuilder().Configuration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or FormatException)
        {
            // Configuration errors can include keys and file paths.
            return 1;
        }

        if (port is null)
        {
            return 1;
        }

        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        try
        {
            var endpoint = new UriBuilder(Uri.UriSchemeHttp, IPAddress.Loopback.ToString(), port.Value, "/health/live").Uri;
            using var response = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead);
            return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            return 1;
        }
    }

    internal static int? ResolvePort(IConfiguration configuration)
    {
        var configuredPort = configuration["Listeners:PrivatePort"];
        if (configuredPort is null)
        {
            return ListenerOptions.DefaultPrivatePort;
        }

        return int.TryParse(configuredPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= IPEndPoint.MaxPort ? port : null;
    }
}
