# Weather provider

The following tools require a Keycloak access token with `hvo:weather:read`.
The Hub's tool authorization filter checks that scope before invoking the
provider. The audit log records the tool name, caller `azp`, authorization
decision, and the outcome of completed calls.

| MCP tool | Website endpoint | Result |
| --- | --- | --- |
| `weather_get_current` | `GET /api/v1/weather/current` | Current conditions and today's extremes, with observation timestamp, age in seconds, and freshness. |
| `weather_get_highs_lows` | `GET /api/v1/weather/highs-lows` | Date range and highs/lows summary. A window without observations returns a structured `not_found` error. |
| `weather_get_hourly` | `GET /api/v1/weather/hourly/recent` | Newest-first hourly summaries in `hours`, with an empty array when the window has no observations. |

Missing sensor values remain JSON `null`. Freshness is `fresh` through ten
minutes, `stale` after ten minutes, `future` for an observation timestamp ahead
of the Hub clock, and `unknown` when the observation timestamp is missing. Age
is signed and is null when the timestamp is missing.

History tools accept optional `start`, `end`, and `stationId`. Use ISO 8601 with
`Z` or an explicit UTC offset. The start is inclusive and the end is exclusive,
with a maximum of 24 elapsed hours. With both dates omitted, the Website uses
the preceding 24 hours. With one bound omitted, the other defines a 24-hour
window. The hourly tool accepts `limit` from 1 to 168, defaulting to 25.

Failures use MCP `isError` with a stable `code` and a short `message` in
`structuredContent`. The provider maps validation and upstream HTTP 400 to
`invalid_request`, HTTP 404 to `not_found`, timeout to `upstream_timeout`, and
network failure to `upstream_unavailable`. Other unsuccessful HTTP responses
use `upstream_error`. Invalid JSON and oversized payloads report
`invalid_response` and `response_too_large`.

## Private operations

Provider modules declare their name, required scopes, safe configuration
summary, and an asynchronous health probe. The host registers those probes with
ASP.NET Core health checks alongside the core Hub check.

| Endpoint | Contract |
| --- | --- |
| `/health/live` | Returns HTTP 200 with `status: live` while the process is running. It performs zero provider probes. |
| `/health/ready` and `/health` | Return aggregate and individual check health. `Healthy` and `Degraded` return HTTP 200. `Unhealthy` returns HTTP 503. |
| `/diagnostics` | Requires the private diagnostics API key and reports each provider's `name`, `enabled`, `requiredScopes`, `hasApiKey`, `health`, and `summary`. Summaries contain fixed status values. |

The private listener serves these endpoints on port 8080 by default. Both
health and diagnostics return HTTP 404 on the public listener, which uses
port 8443 by default.

Weather probes the current endpoint with a deadline of at most two seconds and
a 256 KiB response body limit. A valid JSON current weather response or the
Website's `Current Weather Data Not Found` problem response reports `Healthy`.
Unexpected payloads report `Degraded` with `upstream_invalid_response`. HTTP
401 and 403 report `Degraded` with `upstream_rejected`. A disabled provider
reports `Healthy` with a `disabled` summary and makes zero downstream calls.
