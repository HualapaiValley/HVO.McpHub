# Phase 1 Keycloak contract

The Hub serves stateless Streamable HTTP at `/mcp` on both listeners. Each MCP request requires a Keycloak access token in the `Authorization: Bearer` header. The Hub discovers the realm's JWKS over HTTPS and validates the RS256 signature, exact issuer and audience, and token lifetime.

| Configuration | Default |
| --- | --- |
| `Auth:Authority` | `https://auth.hualapaivalleyobservatory.org/realms/hvo` |
| `Auth:Audience` | `https://mcp.hualapaivalleyobservatory.org/mcp` |
| `Auth:PublicResourceMetadataUrl` | `https://mcp.hualapaivalleyobservatory.org/.well-known/oauth-protected-resource/mcp` |
| `Auth:RequireHttpsMetadata` | `true` |
| `Auth:AllowedOrigins` | `[]` |

An unauthenticated MCP request receives HTTP 401 with the configured `resource_metadata` URL in the Bearer challenge. The primary resource metadata route from RFC 9728 Section 3.1 is `/.well-known/oauth-protected-resource/mcp`. The Hub retains `/.well-known/oauth-protected-resource` as a compatibility alias. Both allow anonymous GET and report the configured resource and authorization server, header-based bearer tokens, and canonical HVO scopes. [RFC 9728 §3.1](https://www.rfc-editor.org/rfc/rfc9728.html#section-3.1)

On both listeners, MCP requests with an `Origin` header must match an entry in `Auth:AllowedOrigins` by normalized scheme, host, and port. Each entry is an HTTP or HTTPS origin without a path, query, or fragment. The empty default rejects requests that send an `Origin` with HTTP 403 and an empty body. Requests without the header can proceed to JWT authentication. [MCP Streamable HTTP security requirements](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#security-warning)

## Clients and scopes

Anonymous dynamic client registration is disabled. Fleet clients are pre-registered confidential clients and use the `client_credentials` grant. The matrix gives the minimum scope for the identity tool in this slice. Operators manage live assignments through Keycloak.

| Client ID | Phase 1 registration | Minimum scope for `hub_get_identity` |
| --- | --- | --- |
| `orca-janus` | Fleet service account | `hvo:weather:read` |
| `orca-zeus` | Fleet service account | `hvo:weather:read` |
| `orca-iris` | Fleet service account | `hvo:weather:read` |
| `orca-argus` | Fleet service account | `hvo:weather:read` |
| `orca-hephaestus` | Fleet service account | `hvo:weather:read` |
| `hvo-mcphub-website-client` | Future client | Pending website integration |

Tools declare their required scopes by name. The call filter requires every declared scope and returns an MCP tool error with `insufficient_scope` when authorization fails. The filter records the caller, tool, required scopes, decision and trace ID. Assign `hvo:roof:control` and `hvo:notify:urgent` only through explicit operator authorization. Roof control also requires operator enablement.

The Hub uses every space-delimited `scope` claim when at least one `scope` claim is present, including an empty one. It reads `scp` only when `scope` is absent. A token may supply a space-delimited `scp` value or multiple `scp` entries. Scope names match the canonical names exactly with ordinal, case-sensitive comparison.

## Listeners

| Listener | Configuration | Routes |
| --- | --- | --- |
| Private | `Listeners:PrivatePort` (8080) | `/mcp`, both metadata routes, `/health`, `/health/live`, `/health/ready`, `/diagnostics` |
| Public ingress upstream | `Listeners:PublicPort` (8443) | `/mcp` and both metadata routes |

Both listeners default to loopback. Set `Listeners:BindAddress` for the deployment network and terminate public TLS at ingress. Route only the public endpoints to the public upstream and restrict access to the private listener. Requests for other paths on the public listener receive HTTP 404.

Private diagnostics requires `Diagnostics:ApiKey` supplied in `X-Api-Key` or `Authorization: Bearer`. The configured key must contain at least 16 characters. A missing, empty, or short key returns HTTP 503. Missing or invalid credentials with a usable configured key return HTTP 401. Restart the Hub to apply a rotated key.

## File-backed secrets

Mount a stable, operator-managed directory of regular secret files read-only for the Hub. `Secrets:Directory` defaults to `/run/secrets`. Direct-child filenames map to configuration keys after replacing `__` with `:`. For example, `/run/secrets/Diagnostics__ApiKey` supplies `Diagnostics:ApiKey`.

Set `Diagnostics__ApiKey_FILE` to an absolute path under the secrets directory or a direct-child filename to select a different file for that key. The Hub claims a `*_FILE` variable only when the stem before `_FILE` contains the ASP.NET Core hierarchy separator `__`. Single-segment variables such as `SSL_CERT_FILE` and `AWS_WEB_IDENTITY_TOKEN_FILE` are ignored. File-backed values override other configuration providers at startup, and claimed `*_FILE` selections override the name-based mapping. The loader trims trailing carriage returns and newlines. An absent directory is optional unless an explicit file is selected. Traversal, symbolic links, unreadable files, and non-regular files such as directories, FIFOs, sockets, and devices cause startup to fail. Restart the Hub after rotating secret files.
