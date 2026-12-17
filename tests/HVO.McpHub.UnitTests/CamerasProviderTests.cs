using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.McpHub.Abstractions;
using HVO.McpHub.Host;
using HVO.McpHub.Provider.Cameras;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace HVO.McpHub.UnitTests;

public sealed class CamerasProviderTests
{
    [Fact]
    public void DefaultsAreDisabledAndBoundsAreValid()
    {
        var options = new CamerasProviderOptions();
        Assert.False(options.Enabled);
        Assert.True(options.RequireNonAdminUser);
        Assert.Empty(options.AllowedCameras);
        Assert.True(options.HasValidLimits());
        Assert.True(options.HasValidCredentials());
        Assert.True(options.HasValidBaseUrl());
        Assert.True(options.HasValidAllowedCameras());
        options.Enabled = true;
        Assert.False(options.HasValidCredentials());
        Assert.False(options.HasValidBaseUrl());
        Assert.False(options.HasValidAllowedCameras());
    }

    [Theory]
    [InlineData("ftp://blueiris.example")]
    [InlineData("https:blueiris.example")]
    [InlineData("https://@blueiris.example")]
    [InlineData("https://synthetic@blueiris.example")]
    [InlineData("https://blueiris.example?")]
    [InlineData("https://blueiris.example/#")]
    [InlineData(" https://blueiris.example")]
    [InlineData("https://blueiris.example/\t")]
    [InlineData("http://blueiris.example\\route")]
    public void BaseUrlRejectsInvalidUris(string url) =>
        Assert.False(new CamerasProviderOptions { BaseUrl = url }.HasValidBaseUrl());

    [Theory]
    [InlineData("index")]
    [InlineData("INDEX")]
    [InlineData("@tour")]
    [InlineData("front/door")]
    [InlineData("front\\door")]
    [InlineData("front%2fdoor")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("front gate")]
    [InlineData("front\u0001gate")]
    [InlineData("")]
    public void CameraAllowlistRejectsUnsafeNames(string name)
    {
        Assert.False(new CamerasProviderOptions { AllowedCameras = [name] }.HasValidAllowedCameras());
        Assert.False(new CamerasProviderOptions { AllowedCameras = ["front_gate", "Front_Gate"] }.HasValidAllowedCameras());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("value\n")]
    [InlineData("café")]
    [InlineData("value\u007f")]
    public void CredentialsRequireNonemptyPrintableAscii(string value)
    {
        var options = EnabledOptions();
        options.Password = value;
        Assert.False(options.HasValidCredentials());
        options.Password = SyntheticValue();
        options.Username = value;
        Assert.False(options.HasValidCredentials());
    }

    [Fact]
    public void ConfigurationRejectsBoundsOutsideTheSupportedRanges()
    {
        Action<CamerasProviderOptions>[] invalid =
        [
            options => options.TimeoutSeconds = 0,
            options => options.TimeoutSeconds = 61,
            options => options.MaxWidth = 63,
            options => options.MaxWidth = 1281,
            options => options.MaxQuality = 0,
            options => options.MaxQuality = 86,
            options => options.MaxImageBytes = 65535,
            options => options.MaxImageBytes = 4194305,
            options => options.MaxAlertLimit = 0,
            options => options.MaxAlertLimit = 101,
            options => options.AuthFailureCooldownSeconds = 0,
            options => options.AuthFailureCooldownSeconds = 301
        ];
        foreach (var configure in invalid)
        {
            var options = EnabledOptions();
            configure(options);
            Assert.False(options.HasValidLimits());
        }
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"camera":"front_gate","path":"@21.jpg/other"}]""")]
    public async Task RejectsMalformedAlertRows(string data)
    {
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(),
            (_, _) => JsonResponse($$"""{"result":"success","data":{{data}}}"""));
        await using var client = iris.CreateClient();
        await ExpectError("upstream_invalid_response", () => client.GetAlertsAsync(null, null, null, null, null, null, default));
    }

    [Fact]
    public void TransportDisablesRedirectsCookiesAndProxy()
    {
        using var handler = BlueIrisCameraClient.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
    }

    [Fact]
    public async Task JsonCommandsSendContentLengthForTheUtf8Body()
    {
        var commands = new List<string>();
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (_, json) =>
        {
            var command = json.GetProperty("cmd").GetString()!;
            commands.Add(command);
            return command == "clipstats"
                ? JsonResponse("""{"result":"success","data":{"camera":"private_cam"}}""")
                : JsonResponse("""{"result":"success","data":[]}""");
        });
        await using (var client = iris.CreateClient())
        {
            Assert.Empty(await client.ListAsync(default));
            Assert.Empty(await client.GetAlertsAsync(null, null, null, null, "café", null, default));
            await ExpectError("not_found", () => client.GetAlertImageAsync("@123.jpg", false, null, null, default));
        }

        Assert.Equal(new[] { "camlist", "alertlist", "clipstats" }, commands);
        Assert.Equal(1, iris.Challenges);
        Assert.Equal(1, iris.Authentications);
        Assert.Equal(1, iris.Logouts);
    }

    [Fact]
    public async Task ConcurrentCallsShareOneMd5HandshakeAndLogoutOnDisposal()
    {
        var options = EnabledOptions();
        var session = SyntheticValue();
        var license = SyntheticValue();
        using var iris = new IrisFixture(options, session, license, (_, _) => JsonResponse("""
            {"result":"success","data":[
              {"optionValue":"FRONT_GATE","optionDisplay":"Front gate","BPS":200,"BPS2":50,"FPS":15.3,"FPS2":2,
               "alertutc":1767323045,"isEnabled":true,"isOnline":null,"isNoSignal":null,"isMotion":false,
               "isTriggered":false,"isRecording":true,"width":1280,"height":720,"newalerts":1,"lastalert":12,"error":""},
              {"optionValue":"index","group":["front_gate"]},
              {"optionValue":"north_pad","group":[]},
              {"optionValue":"@index","group":null,"isOnline":null,"isNoSignal":null},
              {"optionValue":"private_cam"}]}
            """));
        var client = iris.CreateClient();
        await using (client)
        {
            var lists = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.ListAsync(default)));
            Assert.All(lists, list =>
            {
                var camera = Assert.Single(list);
                Assert.Equal("front_gate", camera.ShortName);
                Assert.Equal(15.3, camera.Fps);
                Assert.True(camera.IsRecording);
                Assert.Null(camera.IsOnline);
                Assert.Null(camera.IsNoSignal);
                Assert.Equal(1767323045, camera.AlertUtc);
                AssertNoSecrets(JsonSerializer.Serialize(list), options, session, license);
            });
            Assert.Equal(1, iris.Challenges);
            Assert.Equal(1, iris.Authentications);
        }

        client.Dispose();
        Assert.Equal(1, iris.Logouts);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("missing admin")]
    [InlineData("bad credentials")]
    public async Task RejectedAuthenticationIsSanitizedAndCooledDown(string failure)
    {
        var options = EnabledOptions();
        var session = SyntheticValue();
        var license = SyntheticValue();
        var clock = new TestClock();
        using var iris = new IrisFixture(options, session, license, (_, _) => throw new InvalidOperationException())
        {
            Authentication = failure
        };
        await using var client = iris.CreateClient(clock);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<BlueIrisException>(() => client.ListAsync(default));
            Assert.Equal("upstream_rejected", error.Code);
            AssertNoSecrets(error.ToString(), options, session, license);
        }

        Assert.Equal(1, iris.Authentications);
        Assert.Equal(failure == "bad credentials" ? 0 : 1, iris.Logouts);
        Assert.Equal(new ProviderHealth(ProviderHealthStatus.Degraded, "upstream_rejected"), await client.ProbeAsync(default));
        clock.Advance(TimeSpan.FromSeconds(options.AuthFailureCooldownSeconds));
        iris.Authentication = "non-admin";
        iris.Operation = (_, _) => JsonResponse("""{"result":"success","data":[]}""");
        Assert.Empty(await client.ListAsync(default));
        Assert.Equal(2, iris.Authentications);
    }

    [Fact]
    public async Task AdministratorCanAuthenticateOnlyWhenPolicyIsExplicitlyDisabled()
    {
        var options = EnabledOptions();
        options.RequireNonAdminUser = false;
        using var iris = new IrisFixture(options, SyntheticValue(), SyntheticValue(),
            (_, _) => JsonResponse("""{"result":"success","data":[]}""")) { Authentication = "admin" };
        await using var client = iris.CreateClient();
        Assert.Empty(await client.ListAsync(default));
        Assert.Equal(0, iris.Logouts);
    }

    [Fact]
    public async Task CanceledCredentialSubmissionAppliesCooldownToQueuedCaller()
    {
        using var caller = new CancellationTokenSource();
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(),
            (_, _) => JsonResponse("""{"result":"success","data":[]}"""))
        {
            AuthenticationResponse = async token =>
            {
                submitted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The fixture submission should have been canceled.");
            }
        };
        var clock = new TestClock();
        await using var client = iris.CreateClient(clock);
        var canceled = client.ListAsync(caller.Token);
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = client.ListAsync(default);

        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        await ExpectError("upstream_rejected", () => queued);
        Assert.Equal(1, iris.Authentications);
        Assert.Equal(1, iris.Challenges);

        clock.Advance(TimeSpan.FromSeconds(30));
        iris.AuthenticationResponse = null;
        Assert.Empty(await client.ListAsync(default));
        Assert.Equal(2, iris.Authentications);
    }

    [Fact]
    public async Task CancellationAfterSuccessfulLoginPreservesTheSessionForTheNextCaller()
    {
        using var caller = new CancellationTokenSource();
        var session = SyntheticValue();
        var requests = 0;
        using var iris = new IrisFixture(EnabledOptions(), session, SyntheticValue(), (_, _) =>
        {
            requests++;
            return JsonResponse("""{"result":"success","data":[]}""");
        })
        {
            AuthenticationResponse = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new CancelOnDisposeContent(
                    JsonSerializer.Serialize(new { result = "success", session, data = new { admin = false } }),
                    caller.Cancel)
            })
        };
        await using (var client = iris.CreateClient(new TestClock()))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListAsync(caller.Token));
            Assert.Equal(0, requests);
            Assert.Empty(await client.ListAsync(default));
            Assert.Equal(1, requests);
            Assert.Equal(1, iris.Challenges);
            Assert.Equal(1, iris.Authentications);
        }

        Assert.Equal(1, iris.Logouts);
    }

    [Theory]
    [InlineData("timeout", "upstream_unavailable")]
    [InlineData("transport", "upstream_unavailable")]
    [InlineData("status", "upstream_unavailable")]
    [InlineData("json", "upstream_invalid_response")]
    [InlineData("media", "upstream_invalid_response")]
    public async Task IndeterminateCredentialSubmissionPreservesErrorAndAppliesCooldown(string detail, string code)
    {
        var options = EnabledOptions();
        options.TimeoutSeconds = 1;
        using var iris = new IrisFixture(options, SyntheticValue(), SyntheticValue(),
            (_, _) => throw new InvalidOperationException("An indeterminate login must never reach the operation."))
        {
            AuthenticationResponse = async token =>
            {
                if (detail == "timeout")
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                return detail switch
                {
                    "transport" => throw new HttpRequestException(options.BaseUrl),
                    "status" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                    "media" => JsonResponse("""{"result":"success","data":{"admin":false}}""", "text/html"),
                    _ => JsonResponse("{")
                };
            }
        };
        await using var client = iris.CreateClient();
        await ExpectError(code, () => client.ListAsync(default));
        await ExpectError("upstream_rejected", () => client.ListAsync(default));
        Assert.Equal(1, iris.Authentications);
        Assert.Equal(1, iris.Challenges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredSessionRetriesTheOperationOnce(bool expiresAgain)
    {
        var attempts = 0;
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (_, _) =>
            ++attempts == 1 || expiresAgain
                ? JsonResponse("""{"result":"fail"}""")
                : JsonResponse("""{"result":"success","data":[]}"""));
        await using var client = iris.CreateClient();
        if (expiresAgain)
        {
            await ExpectError("upstream_rejected", () => client.ListAsync(default));
        }
        else
        {
            Assert.Empty(await client.ListAsync(default));
        }

        Assert.Equal(2, iris.Authentications);
        Assert.Equal(2, attempts);
        Assert.Equal(expiresAgain ? 2 : 1, iris.Logouts);
    }

    [Fact]
    public async Task EvictionLogoutIsBoundedAndCompletesBeforeRelogin()
    {
        var cleanupCanceled = false;
        var attempts = 0;
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (_, _) =>
        {
            if (++attempts == 1)
            {
                return JsonResponse("""{"result":"fail"}""");
            }

            Assert.True(cleanupCanceled);
            return JsonResponse("""{"result":"success","data":[]}""");
        })
        {
            LogoutResponse = async token =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("The fixture logout should have been canceled.");
                }
                finally
                {
                    cleanupCanceled = token.IsCancellationRequested;
                }
            }
        };
        await using var client = iris.CreateClient();
        Assert.Empty(await client.ListAsync(default));
        Assert.Equal(1, iris.Logouts);
        Assert.Equal(2, iris.Authentications);
        iris.LogoutResponse = null;
    }

    [Theory]
    [InlineData("text/html", false)]
    [InlineData("application/vnd.blueiris+json", true)]
    public async Task CameraListAndHealthRequireJsonMediaType(string mediaType, bool valid)
    {
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(),
            (_, _) => JsonResponse("""{"result":"success","data":[]}""", mediaType));
        await using var client = iris.CreateClient();
        if (valid)
        {
            Assert.Empty(await client.ListAsync(default));
            Assert.Equal(new ProviderHealth(ProviderHealthStatus.Healthy, "reachable"), await client.ProbeAsync(default));
        }
        else
        {
            await ExpectError("upstream_invalid_response", () => client.ListAsync(default));
            Assert.Equal(new ProviderHealth(ProviderHealthStatus.Degraded, "upstream_invalid_response"),
                await client.ProbeAsync(default));
        }
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("""[{"optionValue":"front_gate","FPS":1e999}]""")]
    [InlineData("""[{"optionValue":"front_gate","BPS2":1e999}]""")]
    [InlineData("{}")]
    public async Task MalformedCameraListsDegradeReadiness(string data)
    {
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(),
            (_, _) => JsonResponse($$"""{"result":"success","data":{{data}}}"""));
        await using var client = iris.CreateClient();
        await ExpectError("upstream_invalid_response", () => client.ListAsync(default));
        Assert.Equal(new ProviderHealth(ProviderHealthStatus.Degraded, "upstream_invalid_response"),
            await client.ProbeAsync(default));
    }

    [Fact]
    public async Task AlertListSendsOnlyReadFieldsAndFiltersBeforeLimit()
    {
        var options = EnabledOptions();
        options.MaxAlertLimit = 1;
        var clock = new TestClock();
        var commands = new ConcurrentQueue<JsonElement>();
        using var iris = new IrisFixture(options, SyntheticValue(), SyntheticValue(), (_, command) =>
        {
            commands.Enqueue(command);
            return JsonResponse("""
                {"result":"success","data":[
                  {"camera":"private_cam","path":"@101.jpg"},
                  {"camera":"NORTH_PAD","path":"@102.jpg"},
                  {"camera":"FRONT_GATE","path":"@103","newalerttime":"2026-01-02T03:04:05Z","triggeroffset":2,
                   "filesize":"1 sec (32K)","clip":"@104.bvr","res":"640x480","zones":1,"flags":3},
                  {"camera":"front_gate","path":"@105.jpg"}]}
                """);
        });
        await using var client = iris.CreateClient(clock);
        var all = Assert.Single(await client.GetAlertsAsync(null, null, null, null, null, null, default));
        Assert.Equal("north_pad", all.Camera);
        var specific = Assert.Single(await client.GetAlertsAsync("FRONT_GATE", "2026-01-02T08:30:00+05:30",
            "2026-01-03T03:00:00Z", "people", "person", 1, default));
        Assert.Equal("front_gate", specific.Camera);
        Assert.Equal("@103", specific.Path);
        Assert.Equal("2026-01-02T03:04:05Z", specific.NewAlertTime);
        Assert.Equal(2, specific.TriggerOffset);
        Assert.Equal("1 sec (32K)", specific.FileSize);
        var first = commands.First();
        Assert.Equal("index", first.GetProperty("camera").GetString());
        Assert.Equal(clock.GetUtcNow().AddDays(-1).ToUnixTimeSeconds(), first.GetProperty("startdate").GetInt64());
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds(), first.GetProperty("enddate").GetInt64());
        var last = commands.Last();
        Assert.Equal("front_gate", last.GetProperty("camera").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:00:00Z").ToUnixTimeSeconds(), last.GetProperty("startdate").GetInt64());
        Assert.Equal("people", last.GetProperty("view").GetString());
        Assert.Equal("person", last.GetProperty("search").GetString());
        Assert.All(commands, command => Assert.Equal("alertlist", command.GetProperty("cmd").GetString()));
        Assert.Equal(new[] { "camera", "cmd", "enddate", "search", "session", "startdate", "view" },
            last.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task InvalidInputsAreRejectedBeforeLogin()
    {
        var options = EnabledOptions();
        options.MaxWidth = 640;
        options.MaxQuality = 50;
        using var iris = new IrisFixture(options, SyntheticValue(), SyntheticValue(), (_, _) => throw new InvalidOperationException());
        await using var client = iris.CreateClient();
        await ExpectError("invalid_request", () => client.GetSnapshotAsync("private_cam", null, null, -1, false, default));
        await ExpectError("invalid_request", () => client.GetSnapshotAsync("front_gate", 63, null, -1, false, default));
        await ExpectError("invalid_request", () => client.GetSnapshotAsync("front_gate", 641, null, -1, false, default));
        await ExpectError("invalid_request", () => client.GetSnapshotAsync("front_gate", null, 51, -1, false, default));
        await ExpectError("invalid_request", () => client.GetSnapshotAsync("front_gate", null, 0, -1, false, default));
        await ExpectError("invalid_request", () => client.GetSnapshotAsync("front_gate", null, null, 2, false, default));
        foreach (var path in new[] { "123", "@１２３", "@12.jpg/extra", "@12.", "@12.jpg\n", "@12.jpeg12345", "@12%2f" })
        {
            await ExpectError("invalid_request", () => client.GetAlertImageAsync(path, false, null, null, default));
        }

        await ExpectError("invalid_request", () => client.GetAlertImageAsync("@1", true, 641, 30, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync("private_cam", null, null, null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, "2026-01-01", null, null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, "2026-01-01T00:00:00", null, null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, null, "0001-01-01T00:00:00Z", null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, "2026-01-01T00:00Z", "2026-01-01T00:00Z", null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, "2026-01-01T00:00:00.1Z",
            "2026-01-01T00:00:00.9Z", null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, "2026-01-01T00:00Z", "2026-01-08T00:00:01Z", null, null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, null, null, "all", null, null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, null, null, null, "a\rb", null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, null, null, null, new string('a', 65), null, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, null, null, null, null, 0, default));
        await ExpectError("invalid_request", () => client.GetAlertsAsync(null, null, null, null, null, 26, default));
        Assert.Equal(0, iris.Challenges);
    }

    [Fact]
    public async Task AlertImageRechecksOwnershipAfterAnExpiredImageRequest()
    {
        var operations = new List<string>();
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (request, command) =>
        {
            operations.Add(request.Method == HttpMethod.Get
                ? request.RequestUri!.AbsolutePath
                : command.GetProperty("cmd").GetString() + ":" + command.GetProperty("path").GetString());
            return operations.Count switch
            {
                1 => JsonResponse("""{"result":"success","data":{"camera":"front_gate"}}"""),
                2 => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                3 => JsonResponse("""{"result":"success","data":{"camera":"private_cam"}}"""),
                _ => throw new InvalidOperationException("Unexpected fixture request.")
            };
        });
        await using var client = iris.CreateClient();
        await ExpectError("not_found", () => client.GetAlertImageAsync("@123.jpg", true, 640, 80, default));
        Assert.Equal(new[] { "clipstats:@123", "/alerts/@123.jpg", "clipstats:@123" }, operations);
        Assert.Equal(2, iris.Authentications);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MissingClipStatsKeepsAValidSessionAndNeverFetchesAnImage(bool startsExpired, bool httpNotFound)
    {
        var lookups = 0;
        var probes = 0;
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (request, command) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            if (command.GetProperty("cmd").GetString() == "camlist")
            {
                return ++probes == 1 && startsExpired
                    ? JsonResponse("""{"result":"fail"}""")
                    : JsonResponse("""{"result":"success","data":[]}""");
            }

            Assert.Equal("clipstats", command.GetProperty("cmd").GetString());
            Assert.Equal("@123", command.GetProperty("path").GetString());
            lookups++;
            return httpNotFound
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonResponse("""{"result":"fail"}""");
        });
        await using var client = iris.CreateClient();
        await ExpectError("not_found", () => client.GetAlertImageAsync("@123.jpg", false, null, null, default));
        await ExpectError("not_found", () => client.GetAlertImageAsync("@123", false, null, null, default));
        Assert.Equal(startsExpired ? 2 : 1, iris.Authentications);
        Assert.Equal(startsExpired ? 1 : 0, iris.Logouts);
        Assert.Equal(startsExpired ? 3 : 2, lookups);
        Assert.Equal(httpNotFound ? 0 : lookups, probes);
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("""[{"optionValue":"FRONT_GATE","group":["north_pad"]}]""", false)]
    [InlineData("""[{"optionValue":"FRONT_GATE","group":["north_pad"]}]""", true)]
    public async Task SnapshotRequiresPhysicalCameraOnEverySession(string cameraList, bool expiresAfterFirstCheck)
    {
        var checks = 0;
        var imageGets = 0;
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (request, command) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                imageGets++;
                Assert.Equal("/image/front_gate", request.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            Assert.Equal("camlist", command.GetProperty("cmd").GetString());
            return ++checks == 1 && expiresAfterFirstCheck
                ? JsonResponse("""{"result":"success","data":[{"optionValue":"FRONT_GATE","group":null}]}""")
                : JsonResponse($$"""{"result":"success","data":{{cameraList}}}""");
        });
        await using var client = iris.CreateClient();
        await ExpectError("not_found", () => client.GetSnapshotAsync("FRONT_GATE", null, null, -1, false, default));
        Assert.Equal(expiresAfterFirstCheck ? 2 : 1, checks);
        Assert.Equal(expiresAfterFirstCheck ? 2 : 1, iris.Authentications);
        Assert.Equal(expiresAfterFirstCheck ? 1 : 0, imageGets);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("soi")]
    [InlineData("eoi")]
    [InlineData("declared")]
    [InlineData("streamed")]
    [InlineData("redirect")]
    public async Task RejectsInvalidJpegResponses(string failure)
    {
        var options = EnabledOptions();
        options.MaxImageBytes = 65536;
        var expected = failure == "redirect" ? "upstream_unavailable" : "upstream_invalid_response";
        using var iris = new IrisFixture(options, SyntheticValue(), SyntheticValue(), (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return JsonResponse("""{"result":"success","data":[{"optionValue":"front_gate"}]}""");
            }

            return failure switch
            {
                "type" => ContentResponse(new ByteArrayContent([0xff, 0xd8, 0xff, 0xd9]), "text/plain"),
                "soi" => ContentResponse(new ByteArrayContent([0, 0, 0xff, 0xd9]), "image/jpeg"),
                "eoi" => ContentResponse(new ByteArrayContent([0xff, 0xd8, 0, 0]), "image/jpeg"),
                "declared" => ContentResponse(new ByteArrayContent(new byte[65537]), "image/jpeg"),
                "streamed" => ContentResponse(new StreamingBody(new byte[65537]), "image/jpeg"),
                _ => new HttpResponseMessage(HttpStatusCode.Found)
            };
        });
        await using var client = iris.CreateClient();
        await ExpectError(expected, () => client.GetSnapshotAsync("front_gate", null, null, -1, false, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapsDeclaredAndStreamedJson(bool streamed)
    {
        var bytes = new byte[BlueIrisCameraClient.MaxJsonBytes + 1];
        using var iris = new IrisFixture(EnabledOptions(), SyntheticValue(), SyntheticValue(), (_, _) =>
            ContentResponse(streamed ? new StreamingBody(bytes) : new ByteArrayContent(bytes), "application/json"));
        await using var client = iris.CreateClient();
        Assert.Equal(new ProviderHealth(ProviderHealthStatus.Degraded, "upstream_invalid_response"),
            await client.ProbeAsync(default));
    }

    [Fact]
    public async Task HealthReportsDisabledReachableAndTransportFailureWithoutLeakingDetails()
    {
        using var disabled = new IrisFixture(new CamerasProviderOptions(), SyntheticValue(), SyntheticValue(),
            (_, _) => throw new InvalidOperationException());
        await using var disabledClient = disabled.CreateClient();
        Assert.Equal(new ProviderHealth(ProviderHealthStatus.Healthy, "disabled"), await disabledClient.ProbeAsync(default));
        Assert.Equal(0, disabled.Challenges);

        var options = EnabledOptions();
        using var iris = new IrisFixture(options, SyntheticValue(), SyntheticValue(), (_, _) =>
            JsonResponse("""{"result":"success","data":[]}"""));
        await using var client = iris.CreateClient();
        Assert.Equal(new ProviderHealth(ProviderHealthStatus.Healthy, "reachable"), await client.ProbeAsync(default));
        iris.Operation = (_, _) => throw new HttpRequestException(options.BaseUrl);
        Assert.Equal(new ProviderHealth(ProviderHealthStatus.Degraded, "upstream_unavailable"), await client.ProbeAsync(default));
        var error = await Assert.ThrowsAsync<BlueIrisException>(() => client.ListAsync(default));
        AssertNoSecrets(error.ToString(), options, null, null);
    }

    [Fact]
    public void RedactorRemovesCameraCredentialFieldsAndLabeledValues()
    {
        var redactor = new SensitiveLogValues(new DiagnosticsApiKey(null), new HttpContextAccessor());
        foreach (var name in new[] { "Providers:Cameras:Password", "UsernameFile", "Session", "SessionId", "License" })
        {
            var value = SyntheticValue();
            Assert.True(SensitiveLogValues.IsSensitiveProperty(name));
            Assert.DoesNotContain(value, redactor.Redact($"{{\"{name}\":\"{value}\"}}"));
        }

        var session = SyntheticValue();
        Assert.Equal("https://blueiris.example/image/front_gate?session=[REDACTED]&cache=1",
            redactor.Redact($"https://blueiris.example/image/front_gate?session={session}&cache=1"));
    }

    private static CamerasProviderOptions EnabledOptions() => new()
    {
        Enabled = true,
        BaseUrl = "https://blueiris.example",
        Username = SyntheticValue(),
        Password = SyntheticValue(),
        AllowedCameras = ["front_gate", "north_pad"]
    };

    private static string SyntheticValue() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static async Task ExpectError(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<BlueIrisException>(action);
        Assert.Equal(code, error.Code);
    }

    private static void AssertNoSecrets(string value, CamerasProviderOptions options, string? session, string? license) =>
        Assert.True(new[] { options.Username, options.Password, options.BaseUrl, session, license }
            .All(secret => secret is null || !value.Contains(secret, StringComparison.Ordinal)), "A secret was exposed.");

    private static HttpResponseMessage JsonResponse(string json, string mediaType = "application/json") =>
        ContentResponse(new StringContent(json, Encoding.UTF8), mediaType);

    private static HttpResponseMessage ContentResponse(HttpContent content, string type)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // The login response is disposed after its JSON has been parsed.
    private sealed class CancelOnDisposeContent(string json, Action cancel) : StringContent(json, Encoding.UTF8, "application/json")
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                cancel();
            }
        }
    }

    private sealed class StreamingBody(byte[] bytes) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();
    }

    private sealed class TestClock : TimeProvider
    {
        private readonly DateTimeOffset _start = new(2026, 1, 4, 3, 0, 0, TimeSpan.Zero);
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => _start + _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public void Advance(TimeSpan elapsed) => _elapsed += elapsed;
    }

    private sealed class IrisFixture(CamerasProviderOptions options, string session, string license,
        Func<HttpRequestMessage, JsonElement, HttpResponseMessage> operation) : HttpMessageHandler, IHttpClientFactory
    {
        private int _challenges;
        private int _authentications;
        private int _logouts;

        public int Challenges => _challenges;
        public int Authentications => _authentications;
        public int Logouts => _logouts;
        public string Authentication { get; set; } = "non-admin";
        public Func<CancellationToken, Task<HttpResponseMessage>>? AuthenticationResponse { get; set; }
        public Func<CancellationToken, Task<HttpResponseMessage>>? LogoutResponse { get; set; }
        public Func<HttpRequestMessage, JsonElement, HttpResponseMessage> Operation { get; set; } = operation;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        public BlueIrisCameraClient CreateClient(TimeProvider? clock = null) =>
            new(this, Options.Create(options), clock ?? TimeProvider.System);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return Operation(request, default);
            }

            Assert.Equal("/json", request.RequestUri!.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            var content = request.Content!;
            // Capture the length before reading the content can buffer it.
            var contentLength = content.Headers.ContentLength;
            var body = await content.ReadAsByteArrayAsync(cancellationToken);
            Assert.Equal(body.LongLength, contentLength);
            Assert.Equal("application/json", content.Headers.ContentType?.ToString());
            Assert.False(request.Headers.TransferEncodingChunked is true);
            var json = JsonSerializer.Deserialize<JsonElement>(body);
            switch (json.GetProperty("cmd").GetString())
            {
                case "login" when !json.TryGetProperty("response", out _):
                    Assert.Single(json.EnumerateObject());
                    Interlocked.Increment(ref _challenges);
                    await Task.Yield();
                    return JsonResponse(JsonSerializer.Serialize(new { result = "fail", session }));
                case "login":
                    Interlocked.Increment(ref _authentications);
                    Assert.True(json.GetProperty("session").GetString() == session, "The challenge session did not match.");
                    Assert.True(json.GetProperty("response").GetString() == Convert.ToHexStringLower(MD5.HashData(
                        Encoding.ASCII.GetBytes($"{options.Username}:{session}:{options.Password}"))), "The login digest did not match.");
                    if (AuthenticationResponse is { } authenticate)
                    {
                        return await authenticate(cancellationToken);
                    }

                    var data = new Dictionary<string, object> { ["license"] = license };
                    if (Authentication != "missing admin")
                    {
                        data["admin"] = Authentication == "admin";
                    }

                    return JsonResponse(JsonSerializer.Serialize(new
                    {
                        result = Authentication == "bad credentials" ? "fail" : "success", session, data
                    }));
                case "logout":
                    Assert.True(json.GetProperty("session").GetString() == session, "The logout session did not match.");
                    Interlocked.Increment(ref _logouts);
                    return LogoutResponse is { } logout
                        ? await logout(cancellationToken)
                        : JsonResponse("""{"result":"success"}""");
                default:
                    Assert.True(json.GetProperty("session").GetString() == session, "The command session did not match.");
                    return Operation(request, json);
            }
        }
    }
}
