# Changelog

This file follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Fixed

- Send Blue Iris JSON commands with a `Content-Length` header for HTTP/1.0 compatibility.

## [0.1.0-beta.1] - 2026-12-17

### Added

- Beta 1 AMD64 and ARM64 Docker packaging, hardened Compose defaults, a native `--healthcheck` probe, and a container security rehearsal.
- Phase 1 Slice 3 Blue Iris provider with scoped camera discovery, JPEG snapshots, alerts, and ownership-checked alert images.
- Phase 1 Slice 2 Weather provider with scoped current conditions, highs and lows, and hourly weather tools.
- Provider readiness and registration reporting on the private health and diagnostics endpoints.
- Phase 1 Slice 1 core MCP host with Keycloak OAuth 2.1 JWT authentication, RFC 9728 metadata, per-tool scopes, isolated Kestrel listeners, and file-backed secrets.
- Pinned .NET 10 solution with the MCP provider contract, canonical scopes, and host health endpoints.
- Hardware-free tests, NuGet lockfiles, and build and test checks in GitHub Actions.
- Architecture and deployment notes for Keycloak, the Alexa relay, and HVO Docker.
- Phase 0 Keycloak and PostgreSQL authentication rehearsal, with automated verification and hardware-free CI invariant tests.
