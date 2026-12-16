# HVO.McpHub engineering rules

## Build and test

- Use .NET SDK 10.0.402 as pinned in `global.json`.
- Use `dotnet restore --locked-mode` for routine builds and CI. When intentionally updating dependencies, update `Directory.Packages.props`, regenerate the affected `packages.lock.json` files, and verify locked restore. Keep NuGet audit warnings at zero.
- Build and test in Release before requesting review. Release treats warnings as errors.
- Keep CI and default tests hardware-free. Use in-process hosts and fakes for external dependencies. Tag live tests `Category=Live` in xUnit or `TestCategory=Live` where supported, and keep them out of routine runs.

## Security and operational invariants

- Keep secrets out of Git, checked-in configuration, logs, and test output. Supply runtime secrets through the approved secret store. Commit only non-secret configuration defaults.
- Maintain separate public and private Kestrel listeners. The public listener and its ingress must never expose Keycloak `/admin`, `/health` (including Hub liveness and readiness), `/diagnostics`, or internal LAN APIs. Route only explicitly approved public endpoints and keep administrative and operational traffic on private interfaces.
- Keep `Providers:Roof:AllowControl` defaulted to `false`. Roof control requires explicit operator enablement and the privileged `hvo:roof:control` scope. Dynamic client registration must never grant that scope or `hvo:notify:urgent`.

## Review and separation of duties

- Authors own verification and remediation. Independent reviewers own approval. Authors and implementing agents must never self-approve or merge their own PRs.
- Treat OAuth, Keycloak, Alexa signature verification, and roof control changes as HIGH tier. Require independent review and approval from both Sol and Opus before merge, with separate review from implementation.
