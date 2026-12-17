using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.McpHub.Abstractions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace HVO.McpHub.Provider.Cameras;

internal sealed class BlueIrisCameraClient(IHttpClientFactory clients, IOptions<CamerasProviderOptions> options, TimeProvider clock)
    : IBlueIrisClient, IAsyncDisposable, IDisposable
{
    internal const string ClientName = "Cameras";
    internal const int MaxJsonBytes = 256 * 1024;
    private const string JpegMediaType = "image/jpeg";

    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 16,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    private readonly CamerasProviderOptions _options = options.Value;
    private readonly Uri? _baseUri = options.Value.Enabled ? new Uri(options.Value.BaseUrl!.TrimEnd('/') + "/") : null;
    private readonly Dictionary<string, string> _allowedCameras =
        options.Value.AllowedCameras.ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _loginGate = new(1);
    private Session? _session;
    // Session and cooldown state are guarded by the login gate.
    private long? _authFailedAt;
    private int _disposed;

    internal static HttpClientHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    };

    public Task<CameraSummary[]> ListAsync(CancellationToken cancellationToken)
    {
        EnsureEnabled();
        return RunAsync(ListAsync, _options.TimeoutSeconds, cancellationToken);
    }

    public Task<CameraImage> GetSnapshotAsync(
        string camera, int? width, int? quality, int decode, bool clean, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var canonical = RequireCamera(camera);
        ValidateImageSize(width, quality);
        if (decode is not (-1 or 0 or 1))
        {
            throw BlueIrisException.InvalidRequest("Decode must be -1, 0 or 1.");
        }

        return RunAsync(async (client, session, token) =>
        {
            var cameras = await ReadCameraListAsync(client, session, token);
            var matches = cameras.Where(entry => string.Equals(entry.ShortName, canonical, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0 || matches.Any(entry => !entry.IsPhysical))
            {
                throw ImageNotFound();
            }

            var path = QueryHelpers.AddQueryString("image/" + Uri.EscapeDataString(canonical), new Dictionary<string, string?>
            {
                ["session"] = session.Value,
                ["w"] = Format(width ?? _options.MaxWidth),
                ["q"] = Format(quality ?? _options.MaxQuality),
                ["decode"] = Format(decode),
                ["clean"] = clean ? "1" : "0",
                ["cache"] = "1"
            });
            return new CameraImage(canonical, null, await GetJpegAsync(client, path, token));
        }, _options.TimeoutSeconds, cancellationToken);
    }

    public Task<CameraAlert[]> GetAlertsAsync(
        string? camera, string? start, string? end, string? view, string? search, int? limit,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var canonical = camera is null ? null : RequireCamera(camera);
        var (startdate, enddate) = CameraQueries.AlertWindow(start, end, clock);

        if (view is not (null or "alerts" or "confirmed" or "flagged" or "people" or "vehicles"))
        {
            throw BlueIrisException.InvalidRequest("The alert view is not supported.");
        }

        if (search is { Length: > 64 } || search?.Any(char.IsControl) == true)
        {
            throw BlueIrisException.InvalidRequest("Search must be at most 64 characters and contain no control characters.");
        }

        var count = limit ?? Math.Min(25, _options.MaxAlertLimit);
        if (count < 1 || count > _options.MaxAlertLimit)
        {
            throw BlueIrisException.InvalidRequest("The alert limit is out of range.");
        }

        return RunAsync(async (client, session, token) =>
        {
            var command = new Dictionary<string, object>
            {
                ["cmd"] = "alertlist",
                ["session"] = session.Value,
                ["camera"] = canonical ?? "index",
                ["startdate"] = startdate,
                ["enddate"] = enddate
            };
            if (view is not null)
            {
                command["view"] = view;
            }

            if (search is not null)
            {
                command["search"] = search;
            }

            var alerts = await ReadCommandAsync<BlueIrisAlert[]>(client, command, token);
            if (alerts.Any(alert => alert is null))
            {
                throw BlueIrisException.InvalidResponse();
            }

            var results = new List<CameraAlert>();
            foreach (var alert in alerts)
            {
                if (alert.Camera is null || !_allowedCameras.TryGetValue(alert.Camera, out var owner) ||
                    (canonical is not null && owner != canonical))
                {
                    continue;
                }

                if (!CameraQueries.IsAlertPath(alert.Path))
                {
                    throw BlueIrisException.InvalidResponse();
                }

                results.Add(new CameraAlert(owner, alert.Path!, alert.Clip, alert.Date, alert.Memo, alert.Msec,
                    alert.Offset, alert.TriggerOffset, alert.Res, alert.Zones, alert.Flags, alert.FileSize, alert.NewAlertTime));
                if (results.Count == count)
                {
                    break;
                }
            }

            return results.ToArray();
        }, _options.TimeoutSeconds, cancellationToken);
    }

    public Task<CameraImage> GetAlertImageAsync(
        string alertPath, bool fullJpeg, int? width, int? quality, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        if (!CameraQueries.IsAlertPath(alertPath))
        {
            throw BlueIrisException.InvalidRequest("The alert path must be a Blue Iris alert record identifier.");
        }

        ValidateImageSize(width, quality);
        var extension = alertPath.IndexOf('.');
        var locator = extension < 0 ? alertPath : alertPath[..extension];
        return RunAsync(async (client, session, token) =>
        {
            var response = await PostJsonAsync(client,
                new { cmd = "clipstats", session = session.Value, path = locator }, token, imageLookup: true);
            if (response.Result == "fail")
            {
                // A bare failure is ambiguous. Confirm the session before deciding whether to retry.
                await ReadCameraListAsync(client, session, token);
                throw ImageNotFound();
            }

            var stats = ReadCommandData<ClipStats>(response);
            if (stats.Camera is null || !_allowedCameras.TryGetValue(stats.Camera, out var owner))
            {
                throw ImageNotFound();
            }

            // Keep the ownership check and image fetch under the same authenticated session.
            var path = QueryHelpers.AddQueryString("alerts/" + alertPath, new Dictionary<string, string?>
            {
                ["session"] = session.Value,
                ["fulljpeg"] = fullJpeg ? "1" : null,
                ["w"] = Format(width),
                ["q"] = Format(quality)
            });
            return new CameraImage(owner, alertPath, await GetJpegAsync(client, path, token));
        }, _options.TimeoutSeconds, cancellationToken);
    }

    public async ValueTask<ProviderHealth> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return new(ProviderHealthStatus.Healthy, "disabled");
        }

        try
        {
            await RunAsync(ListAsync, Math.Min(_options.TimeoutSeconds, 2), cancellationToken);
            return new(ProviderHealthStatus.Healthy, "reachable");
        }
        catch (BlueIrisException error)
        {
            return new(ProviderHealthStatus.Degraded, error.Code);
        }
    }

    private async Task<CameraSummary[]> ListAsync(HttpClient client, Session session, CancellationToken cancellationToken)
    {
        var cameras = await ReadCameraListAsync(client, session, cancellationToken);
        var results = new List<CameraSummary>();
        foreach (var camera in cameras)
        {
            if (camera.IsPhysical && _allowedCameras.TryGetValue(camera.ShortName, out var canonical))
            {
                results.Add(new CameraSummary(canonical, camera.DisplayName, camera.IsEnabled, camera.IsOnline,
                    camera.IsNoSignal, camera.IsMotion, camera.IsTriggered, camera.IsRecording, camera.Fps,
                    camera.Width, camera.Height, camera.AlertUtc, camera.NewAlerts, camera.Error));
            }
        }

        return results.ToArray();
    }

    private async Task<BlueIrisCamera[]> ReadCameraListAsync(
        HttpClient client, Session session, CancellationToken cancellationToken)
    {
        var cameras = await ReadCommandAsync<BlueIrisCamera[]>(client,
            new { cmd = "camlist", session = session.Value }, cancellationToken);
        if (cameras.Any(camera => camera is null || !camera.IsValid))
        {
            throw BlueIrisException.InvalidResponse();
        }

        return cameras;
    }

    private async Task<T> RunAsync<T>(
        Func<HttpClient, Session, CancellationToken, Task<T>> operation, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var client = clients.CreateClient(ClientName);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var session = await GetSessionAsync(client, deadline.Token);
                // The login outcome is settled and any validated session is available for reuse.
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    var result = await operation(client, session, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (SessionExpiredException)
                {
                    await EvictSessionAsync(client, session, deadline.Token);
                    if (attempt == 1)
                    {
                        throw BlueIrisException.Rejected();
                    }
                }
            }
        }
        catch (Exception error) when (error is JsonException or
            HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded })
        {
            throw BlueIrisException.InvalidResponse();
        }
        catch (Exception error) when (error is HttpRequestException or IOException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw BlueIrisException.Unavailable();
        }
    }

    private async Task EvictSessionAsync(HttpClient client, Session session, CancellationToken cancellationToken)
    {
        await _loginGate.WaitAsync(cancellationToken);
        try
        {
            // Serialize logout with re-login. A stale failure must not log out a replacement.
            if (ReferenceEquals(_session, session))
            {
                _session = null;
                using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cleanup.CancelAfter(TimeSpan.FromMilliseconds(250));
                await TryLogoutAsync(client, session.Value, cleanup.Token);
            }
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<Session> GetSessionAsync(HttpClient client, CancellationToken cancellationToken)
    {
        await _loginGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_session is { } current)
            {
                return current;
            }

            if (_authFailedAt is { } failedAt &&
                clock.GetElapsedTime(failedAt) < TimeSpan.FromSeconds(_options.AuthFailureCooldownSeconds))
            {
                throw BlueIrisException.Rejected();
            }

            var submitted = false;
            try
            {
                var challenge = await PostJsonAsync(client, new { cmd = "login" }, cancellationToken);
                if (challenge.Result != "fail" || !IsSessionToken(challenge.Session))
                {
                    throw BlueIrisException.InvalidResponse();
                }

                var digest = Convert.ToHexStringLower(MD5.HashData(
                    Encoding.ASCII.GetBytes($"{_options.Username}:{challenge.Session}:{_options.Password}")));
                cancellationToken.ThrowIfCancellationRequested();
                submitted = true;
                var login = await PostJsonAsync(client,
                    new { cmd = "login", session = challenge.Session, response = digest }, cancellationToken);
                if (login.Result != "success")
                {
                    if (login.Result == "fail")
                    {
                        throw new SessionExpiredException();
                    }

                    throw BlueIrisException.InvalidResponse();
                }

                var token = login.Session ?? challenge.Session!;
                if (_options.RequireNonAdminUser && !IsNonAdmin(login.Data))
                {
                    await TryLogoutAsync(client, IsSessionToken(token) ? token : challenge.Session!, cancellationToken);
                    throw BlueIrisException.Rejected();
                }

                if (!IsSessionToken(token))
                {
                    await TryLogoutAsync(client, challenge.Session!, cancellationToken);
                    throw BlueIrisException.InvalidResponse();
                }

                var session = new Session(token);
                _authFailedAt = null;
                _session = session;
                return session;
            }
            catch (SessionExpiredException)
            {
                _authFailedAt = clock.GetTimestamp();
                throw BlueIrisException.Rejected();
            }
            catch when (submitted)
            {
                _authFailedAt = clock.GetTimestamp();
                throw;
            }
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<T> ReadCommandAsync<T>(HttpClient client, object command, CancellationToken cancellationToken)
        where T : class
    {
        var response = await PostJsonAsync(client, command, cancellationToken);
        if (response.Result == "fail")
        {
            throw new SessionExpiredException();
        }

        return ReadCommandData<T>(response);
    }

    private static T ReadCommandData<T>(BlueIrisEnvelope response) where T : class
    {
        if (response.Result != "success" || response.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw BlueIrisException.InvalidResponse();
        }

        return response.Data.Deserialize<T>(Json) ?? throw BlueIrisException.InvalidResponse();
    }

    private async Task<BlueIrisEnvelope> PostJsonAsync(
        HttpClient client, object command, CancellationToken cancellationToken, bool imageLookup = false)
    {
        // Blue Iris's HTTP/1.0 server requires a Content-Length for JSON commands.
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri!, "json"))
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(command, Json))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (imageLookup && response.StatusCode == HttpStatusCode.NotFound)
        {
            throw ImageNotFound();
        }

        RequireSuccess(response.StatusCode);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
            !(mediaType is not null && mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
                mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
        {
            throw BlueIrisException.InvalidResponse();
        }

        await response.Content.LoadIntoBufferAsync(MaxJsonBytes, cancellationToken);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<BlueIrisEnvelope>(body, Json, cancellationToken)
            ?? throw BlueIrisException.InvalidResponse();
    }

    private async Task<byte[]> GetJpegAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(new Uri(_baseUri!, path),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw ImageNotFound();
        }

        RequireSuccess(response.StatusCode);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, JpegMediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw BlueIrisException.InvalidResponse();
        }

        await response.Content.LoadIntoBufferAsync(_options.MaxImageBytes, cancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[^2] != 0xff || bytes[^1] != 0xd9)
        {
            throw BlueIrisException.InvalidResponse();
        }

        return bytes;
    }

    private static void RequireSuccess(HttpStatusCode status)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new SessionExpiredException();
        }

        if (status != HttpStatusCode.OK)
        {
            throw BlueIrisException.Unavailable();
        }
    }

    private async Task TryLogoutAsync(HttpClient client, string session, CancellationToken cancellationToken)
    {
        try
        {
            await PostJsonAsync(client, new { cmd = "logout", session }, cancellationToken);
        }
        catch (Exception error) when (error is BlueIrisException or SessionExpiredException or JsonException or
            HttpRequestException or IOException or OperationCanceledException)
        {
            // Upstream sessions can already be invalid or the service may be offline.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _loginGate.WaitAsync();
        try
        {
            if (_session is { } session)
            {
                _session = null;
                using var client = clients.CreateClient(ClientName);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(_options.TimeoutSeconds, 2)));
                await TryLogoutAsync(client, session.Value, deadline.Token);
            }
        }
        finally
        {
            _loginGate.Release();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private string RequireCamera(string camera) =>
        camera is not null && _allowedCameras.TryGetValue(camera, out var canonical) ? canonical :
            throw BlueIrisException.InvalidRequest("The camera is not in the configured allowlist.");

    private void EnsureEnabled()
    {
        if (!_options.Enabled)
        {
            throw new BlueIrisException("provider_disabled", "The Cameras provider is disabled.");
        }
    }

    private void ValidateImageSize(int? width, int? quality)
    {
        if (width is < 64 || width > _options.MaxWidth || quality is < 1 || quality > _options.MaxQuality)
        {
            throw BlueIrisException.InvalidRequest("The image width or quality is out of range.");
        }
    }

    private static string? Format(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static bool IsSessionToken(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(character => character is >= '!' and <= '~');

    private static bool IsNonAdmin(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object &&
        data.EnumerateObject().Where(property => property.NameEquals("admin"))
            .Select(property => property.Value.ValueKind).SequenceEqual([JsonValueKind.False]);

    private static BlueIrisException ImageNotFound() => new("not_found", "The requested image was not found.");

    private sealed class Session(string value)
    {
        public string Value { get; } = value;
    }

    private sealed class SessionExpiredException : Exception;

    private sealed record ClipStats([property: JsonPropertyName("camera")] string? Camera);
}
