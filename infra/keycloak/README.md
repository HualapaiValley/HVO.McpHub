# Keycloak

This directory is reserved for the Keycloak realm configuration for the Hub's OAuth 2.1 flows. Keep realm exports free of credentials and provision secrets through the approved runtime secret store.

Expose only required OAuth and discovery routes through public ingress. Keep Keycloak administration and health on private ingress. Restrict dynamic client registration to `HvoScopes.DcrAllowedScopes` and keep privileged scope assignment operator-managed.
