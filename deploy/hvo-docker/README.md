# HVO Docker deployment

This directory is reserved for the observatory's container deployment configuration. Plan distinct public and private Kestrel listeners. Publish only approved public routes and keep Keycloak `/admin`, `/health`, `/diagnostics`, and LAN APIs private.

Run the host's `/health/live` and `/health/ready` probes over the private listener. Supply deployment secrets at runtime and retain `Providers:Roof:AllowControl=false` as the default.
