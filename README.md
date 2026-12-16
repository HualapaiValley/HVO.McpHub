# HVO.McpHub

HVO.McpHub is the .NET 10 foundation for the Hualapai Valley Observatory's unified Model Context Protocol (MCP) hub. The planned host uses Streamable HTTP and Keycloak-backed OAuth 2.1. The planned `HVO.Gateway.Alexa` provides a separate Alexa entry point.

The scaffold contains the canonical HVO scopes, a provider module interface, and an ASP.NET Core host with local liveness and readiness endpoints. The health payloads report host status and have no external dependencies.

## Repository layout

| Path | Purpose |
| --- | --- |
| `src/HVO.McpHub.Abstractions` | Provider interface and authorization scopes |
| `src/HVO.McpHub.Host` | ASP.NET Core host |
| `tests/HVO.McpHub.UnitTests` | Scope tests and in-process health checks |
| `infra/` | Keycloak and Alexa relay infrastructure notes |
| `deploy/hvo-docker/` | HVO deployment notes |
| `docs/architecture/` | Planned system boundaries |

## Local build and test

Install .NET SDK 10.0.402, then run from the repository root.

```sh
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet test --no-build -c Release
```

To start the local host, run `dotnet run --project src/HVO.McpHub.Host --no-restore` and use the loopback URL printed by Kestrel to request `/health/live` or `/health/ready`.

See [CONTRIBUTING.md](CONTRIBUTING.md) for dependency updates and review requirements.
