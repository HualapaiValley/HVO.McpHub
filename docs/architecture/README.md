# Architecture

The Hub serves Streamable HTTP MCP backed by Keycloak OAuth 2.1. Tools declare their required scopes, which the Hub enforces before invoking them. The private Kestrel listener serves operational endpoints, and public ingress routes only to the MCP and protected resource metadata endpoints. Keycloak administration stays private. See the [Phase 1 Keycloak contract](keycloak-phase1-contract.md) for routes, client registration, and secret configuration.

The planned Alexa relay forwards traffic to `HVO.Gateway.Alexa`, a separate entry point from MCP.

[Weather provider and private operations](weather-provider.md) documents the provider registration, health, diagnostics, and tool contracts.

[Blue Iris camera provider](cameras-provider.md) documents the scoped camera tools, session lifecycle, and allowlist checks.
