# HVO.McpHub

HVO.McpHub is the .NET 10 Model Context Protocol (MCP) hub for the Hualapai Valley Observatory. The host serves Streamable HTTP with Keycloak-backed OAuth 2.1. The Weather provider serves current conditions, highs and lows, and hourly trends. The planned `HVO.Gateway.Alexa` provides a separate Alexa entry point.

## Repository layout

| Path | Purpose |
| --- | --- |
| `src/HVO.McpHub.Abstractions` | Provider interface and authorization scopes |
| `src/HVO.McpHub.Host` | ASP.NET Core host |
| `src/HVO.McpHub.Provider.Weather` | Scoped MCP weather tools and Website API client |
| `tests/HVO.McpHub.UnitTests` | Unit tests and in-process health checks |
| `tests/HVO.McpHub.IntegrationTests` | Streamable HTTP, authentication, and loopback downstream tests |
| `infra/` | Keycloak and Alexa relay infrastructure notes |
| `deploy/hvo-docker/` | HVO deployment notes |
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
