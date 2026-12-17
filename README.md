# HVO.McpHub

HVO.McpHub is the .NET 10 Model Context Protocol (MCP) hub for the Hualapai Valley Observatory. The host serves Streamable HTTP with Keycloak-backed OAuth 2.1. The Weather provider serves current conditions, highs and lows, and hourly trends. The Cameras provider serves allowlisted Blue Iris camera metadata, snapshots, and alerts. The planned `HVO.Gateway.Alexa` provides a separate Alexa entry point.

## Repository layout

| Path | Purpose |
| --- | --- |
| `src/HVO.McpHub.Abstractions` | Provider interface and authorization scopes |
| `src/HVO.McpHub.Host` | ASP.NET Core host |
| `src/HVO.McpHub.Provider.Weather` | Scoped MCP weather tools and Website API client |
| `src/HVO.McpHub.Provider.Cameras` | Scoped, read-only MCP camera tools and Blue Iris client |
| `tests/HVO.McpHub.UnitTests` | Unit tests and in-process health checks |
| `tests/HVO.McpHub.IntegrationTests` | Streamable HTTP, authentication, and loopback downstream tests |
| `infra/` | Keycloak and Alexa relay infrastructure notes |
| `deploy/hvo-docker/` | Beta 1 Compose stack, operator runbook, and container security rehearsal |
| `docs/architecture/` | Planned system boundaries |

## Local build and test

Install .NET SDK 10.0.402, then run from the repository root.

```sh
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet test --no-build -c Release --filter "Category!=Live&TestCategory!=Live"
```

To start the local host, run `dotnet run --project src/HVO.McpHub.Host --no-restore` and use the loopback URL printed by Kestrel to request `/health/live` or `/health/ready`.

See [CONTRIBUTING.md](CONTRIBUTING.md) for dependency updates and review requirements.

## Beta 1 containers

The root Dockerfile builds the Hub for Linux AMD64 and ARM64 using the pinned .NET SDK and a non-root chiseled runtime. The Compose stack publishes both listeners to loopback by default and supplies secrets through a read-only mount. Docker runs the built-in `--healthcheck` command against the private `/health/live` endpoint.

See the [Docker deployment runbook](deploy/hvo-docker/README.md) for setup, verification, and rollback.

## Weather provider configuration

Set these values under `Providers:Weather`. Environment variables use the
`Providers__Weather__` prefix.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Enables downstream calls. Weather tools return `provider_disabled` while disabled. |
| `BaseUrl` | Unset | Required when enabled. Absolute HTTP(S) URL with an optional base path. User information, query strings, and fragments are rejected. |
| `TimeoutSeconds` | `10` | End-to-end tool request deadline, from 1 to 60 seconds. |
| `ApiKey` | Unset | Optional downstream `X-Api-Key`. Supply through the secret store. |
| `ApiKeyFile` | Unset | Optional filename or absolute path selecting a direct regular file in `Secrets:Directory` (default `/run/secrets`). Overrides the inline value. |

Filename-based secret loading also supports `Providers__Weather__ApiKey` in the
secrets directory or the existing `Providers__Weather__ApiKey_FILE` environment
override. Choose a single explicit file selector. Without a key the provider
omits `X-Api-Key`. Weather rejects redirects and caps successful response bodies
at 256 KiB.

See the [Weather tools and private operations contract](docs/architecture/weather-provider.md).

## Cameras provider configuration

Set these values under `Providers:Cameras`. Environment variables use the
`Providers__Cameras__` prefix.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Enables Blue Iris calls. All four camera tools require `hvo:cameras:read` even while disabled. |
| `BaseUrl` | Unset | Required when enabled. Absolute HTTP(S) URL, for example `https://blueiris.example`. User information, query strings, and fragments are rejected. |
| `Username`, `Password` | Unset | Required when enabled. Supply printable ASCII credentials through the secret store. |
| `UsernameFile`, `PasswordFile` | Unset | Optional selectors for direct regular files under the configured secrets directory. Symlinks are rejected. |
| `AllowedCameras` | Empty | Required when enabled. Use only physical camera short names such as `front_gate` and `north_pad`. Snapshots verify them against `camlist`, which excludes group entries from eligibility. Matching is case-insensitive. For environment configuration use indexed keys such as `Providers__Cameras__AllowedCameras__0`. |
| `RequireNonAdminUser` | `true` | Requires Blue Iris to explicitly report that the account is non-admin. Use a dedicated read-only account. |
| `TimeoutSeconds` | `10` | Whole-operation deadline, from 1 to 60 seconds. |
| `MaxWidth` | `1280` | Maximum requested image width, from 64 to 1280. |
| `MaxQuality` | `85` | Maximum requested JPEG quality, from 1 to 85. |
| `MaxImageBytes` | `2097152` | Maximum accepted JPEG size, from 65536 to 4194304 bytes. |
| `MaxAlertLimit` | `25` | Maximum alerts returned by a call, from 1 to 100. |
| `AuthFailureCooldownSeconds` | `30` | Pause before a new login after rejection or an indeterminate credential submission, from 1 to 300 seconds. |

The secrets directory can also contain files named
`Providers__Cameras__Username` and `Providers__Cameras__Password`. Select a file
through configuration or an environment override such as
`Providers__Cameras__Password_FILE` (also accepts `Providers__Cameras__Password__FILE`).
Use either an inline value or a file-backed value for each camera credential.
Startup rejects any non-empty inline value paired with a file selector or a
convention-named secret file for the same credential. With file-backed
configuration, a single explicit selector takes precedence over the
convention-named file.

See the [camera tool contracts and private health behavior](docs/architecture/cameras-provider.md).
