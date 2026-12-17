# Keycloak authentication rehearsal

Run this stack in a disposable local VM with Docker Engine 28 or later and Compose v2, Bash, Python 3.10 or later, and OpenSSL. It uses the official `quay.io/keycloak/keycloak:26.8.3` and `postgres:16.16-alpine` images. The runner reports the pulled image digests at startup.

On older Docker Engine releases, machines on the same network segment can reach ports published to `127.0.0.1`. Before starting a rehearsal on an older release, independently verify that a host or VM firewall blocks inbound access to both rehearsal ports, including Docker-forwarded traffic. Then pass `--firewall-verified` to the runner. [Docker port publishing](https://docs.docker.com/engine/network/port-publishing/)

From the repository root, run:

```sh
./infra/keycloak/rehearsal/run-rehearsal.sh
```

The runner uses the local Docker CE Unix socket and creates a unique Compose project. It generates the database and bootstrap administrator credentials in a temporary, private `.env` file, creates a synthetic test account, and rotates the confidential client credentials through the Admin API. The checked-in `.env.example` lists the runtime inputs with blank credential values.

Keycloak serves HTTP on `127.0.0.1:18085` and management on `127.0.0.1:19000` (container port 9000). Use `--http-port` and `--management-port` if those ports are occupied. PostgreSQL has its own internal Compose network with no host port. The realm uses Keycloak's `external` SSL mode for isolated HTTP. Use this Compose stack only for the rehearsal.

While the stack is up, verify from a second machine on the rehearsal VM's network segment that TCP connections to both published ports at the VM's network address fail. For example, set `REHEARSAL_VM_ADDRESS` on the second machine, then run `nc -vz -w 3 "$REHEARSAL_VM_ADDRESS" 18085` and `nc -vz -w 3 "$REHEARSAL_VM_ADDRESS" 19000`. Use the selected port numbers if you changed them. If either connects, tear down the project and correct the isolation before rerunning.

The runner captures redirects to the exact website template callbacks `http://127.0.0.1:18080/signin-oidc` and `http://127.0.0.1:18080/signout-callback-oidc`, and the public PKCE callback `http://127.0.0.1:18081/callback`. These are loopback template values. When adapting the realm for another environment, replace the callback and post-logout URIs with that environment's exact HTTPS URLs.

The runner exits with a nonzero status on failure and prints five gate results:

1. PostgreSQL reports healthy, Keycloak readiness returns HTTP 200, and OIDC discovery advertises the expected endpoints and algorithms.
2. Keycloak rejects authorization requests with an omitted challenge or a plain challenge for both interactive clients. A synthetic user signs in with S256 PKCE. Missing and incorrect verifiers fail on separate authorization codes. The successful exchange returns ID and access tokens verified using RS256 and the realm's JWKS.
3. The confidential website client captures the registered callback and receives the flat `roles` array in both tokens. Keycloak rejects an unregistered callback and returns the expected logout callback and state.
4. The service client receives the configured MCP audience and five read scopes. Write scope requests fail or yield no write scope. Two signed tokens from the same realm fail MCP audience validation, one with an absent audience and one with a distinct audience. Anonymous dynamic client registration returns HTTP 401 or 403.
5. A PostgreSQL logical backup survives database drop and recreation. After restoring the backup and restarting Keycloak, both the synthetic user and the scoped service client authenticate with their original subjects.

The runner normally executes `docker compose down -v` for its project and removes the temporary directory, including when a gate fails. The backup is deleted after the restore attempt. Pass `--keep` to retain the containers, volume, and temporary `.env` for inspection. Run the printed `CLEANUP` command to remove the retained project and its runtime files.
