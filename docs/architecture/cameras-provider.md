# Blue Iris camera provider

The Cameras module exposes four read-only tools over the Hub's Streamable HTTP
`/mcp` endpoint. The host validates the Keycloak token and checks
`hvo:cameras:read` before invoking the tool. The provider defaults to disabled
and returns `provider_disabled` to authorized callers until enabled. See the
[configuration reference](../../README.md#cameras-provider-configuration).

| Tool | Arguments and behavior |
| --- | --- |
| `camera_list` | Returns `cameras` with status and stream metadata for allowlisted physical cameras. Excludes groups, `index`, and cycle groups. |
| `camera_get_snapshot` | Requires `camera`. Optional `width` and `quality` default to their configured maxima. `decode` accepts −1, 0 or 1 and defaults to −1. `clean` requests a snapshot without overlays and defaults to false. |
| `camera_get_alerts` | Optional `camera`, `start`, `end`, `view`, `search`, and `limit`. Defaults to the previous 24 hours and at most 25 results, subject to the configured cap. Times require ISO 8601 with Z or an explicit UTC offset. The window is at most seven days. Views are `alerts`, `confirmed`, `flagged`, `people`, and `vehicles`. Search accepts up to 64 characters without control characters. |
| `camera_get_alert_image` | Requires an `alertPath` such as `@21.jpg`. Optional `fullJpeg` defaults to false. Optional `width` and `quality` use the configured bounds when provided. |

Image results contain JSON metadata in a text block followed by an
`image/jpeg` content block. Metadata identifies the canonical camera and
alert record, when applicable, and gives the byte count and media type. Image
responses must have HTTP status 200, the JPEG media type, and JPEG start and end
markers. The client caps the response body before reading it into the result.

Configure `AllowedCameras` with physical camera short names only. The client
checks `camlist` before each snapshot fetch, including on a replacement session,
and returns `not_found` for missing cameras and group entries. It uses the
configured spelling of each allowlisted short name in upstream requests.
With no camera specified, alert listing queries Blue Iris's
`index` and filters each row against the allowlist before applying the result
limit. For alert images, the client sends the bare locator, such as `@123`, to
`clipstats` and verifies its owner before fetching the full image path, such
as `/alerts/@123.jpg`. An image retry after session expiry repeats the ownership
check. For an ambiguous `clipstats` failure, a successful `camlist` confirms
the session is still valid and the tool returns `not_found`.

The client uses the Blue Iris 6.1.x two-step session challenge and serializes
login attempts. Use either an inline value or a file-backed value per
credential. Startup rejects a non-empty inline value combined with an explicit
file selector or a convention-named secret file for the same credential.
A single explicit file selector takes precedence over the convention-named
file. The default account policy requires an explicit non-admin response.

Rejected credentials or account privileges and indeterminate credential
submissions start a cooldown. A tool can refresh an expired session once
within its original deadline. The client attempts bounded logout on eviction
and at shutdown. It disables redirects, cookies, proxies, and HTTP client
loggers. The client buffers each `/json` POST as UTF-8 to send an explicit
`Content-Length`. Blue Iris's HTTP/1.0 server rejects chunked POST bodies.
Responses from `/json` require `application/json` or a JSON-suffixed
application media type and are capped at 256 KiB. The [Blue Iris manual](https://blueirissoftware.com/BlueIris.PDF) describes the upstream protocol.

The Hub runs the provider probe on private `/health/ready`, `/health`, and
API-key-gated `/diagnostics`. Liveness never calls Blue Iris. The probe uses a
deadline of at most two seconds to establish or reuse a session and validate
`camlist`. Diagnostics expose provider status and scope using a fixed summary.

| Health | Summary | Meaning |
| --- | --- | --- |
| Healthy | `disabled` | Provider is disabled and made no request. |
| Healthy | `reachable` | Blue Iris returned a valid camera list. |
| Degraded | `upstream_rejected` | Authentication, account policy, or the authenticated command was rejected. |
| Degraded | `upstream_invalid_response` | The camera response was malformed or exceeded the size cap. |
| Degraded | `upstream_unavailable` | The operation timed out or Blue Iris was unreachable or returned an unexpected HTTP status. |
