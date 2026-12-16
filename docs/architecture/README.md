# Architecture

The planned Hub hosts a Streamable HTTP MCP endpoint backed by Keycloak OAuth 2.1. Provider modules declare their required scopes. Dynamic client registration uses the canonical allowlist, and roof control and urgent notification scopes require separate privileged assignment.

The planned Alexa relay forwards Alexa traffic to `HVO.Gateway.Alexa`, which is a separate entry point from MCP. Public ingress must route only approved endpoints. The private Kestrel listener serves operational endpoints and keeps internal LAN APIs outside public ingress. Keycloak administration stays private.

The baseline host serves liveness and readiness checks for local development and in-process testing. Production listener configuration, OAuth, MCP transport, and the Alexa gateway are planned follow-up work.
