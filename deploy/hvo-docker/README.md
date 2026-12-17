# Beta 1 Docker deployment

The pinned .NET 10 SDK and chiseled runtime images support Linux AMD64 and ARM64. Compose runs the Hub as a non-root user with a read-only root filesystem, dropped capabilities, disabled privilege escalation, a bounded temporary filesystem, and rotated logs. The image runs the Hub's built-in `--healthcheck` probe against the private liveness endpoint.

## Build and configure

From the repository root, copy the template and edit the local `deploy/hvo-docker/.env` file. Set the OAuth authority, audience and public resource metadata URL to the approved HTTPS values. Weather and Cameras start disabled. Configure the applicable downstream base URL before enabling either provider. For Cameras, set `Providers__Cameras__AllowedCameras__0` to the first approved physical camera and use a Compose override with additional indexed keys for more entries. For browser clients, set `Auth__AllowedOrigins__0` to an approved origin. Roof control stays disabled.

```sh
cp deploy/hvo-docker/.env.example deploy/hvo-docker/.env
docker compose -f deploy/hvo-docker/compose.yaml --env-file deploy/hvo-docker/.env config --quiet
docker compose -f deploy/hvo-docker/compose.yaml --env-file deploy/hvo-docker/.env build
```

Set `MCPHUB_APP_VERSION` and `MCPHUB_VCS_REF` to the release version and source commit before a release build. For a registry release, set `MCPHUB_IMAGE` to the approved image reference, pull it, and use `up --no-build`. Build both platforms from the root Dockerfile on native AMD64 and ARM64 builders. Use a Buildx builder with native nodes for both architectures, or publish each native build and assemble the two references into a multi-arch manifest list.

## Provision file-backed secrets

Provision the approved secret-store values as direct regular files under `MCPHUB_SECRETS_DIR` (default `./secrets` relative to this Compose file). Put a custom secret directory outside the repository build context. Compose mounts the directory read-only at `/run/secrets`. Set directory and file permissions so the container's effective UID can traverse the directory and read the files. After building or pulling the image, look up the UID using the image selected by Compose.

```sh
image=$(docker compose -f deploy/hvo-docker/compose.yaml --env-file deploy/hvo-docker/.env config --images)
docker image inspect --format '{{.Config.User}}' "$image"
```

Use owner-only access where possible, such as directory mode `0700` and file mode `0600` owned by that UID. With user namespace remapping, use the corresponding mapped host UID.

| Secret filename | Use |
| --- | --- |
| `Diagnostics__ApiKey` | Private diagnostics key of at least 16 characters |
| `Providers__Cameras__Username` | Required for Cameras, from a dedicated read-only Blue Iris account |
| `Providers__Cameras__Password` | Required for Cameras, from the same account |
| `Providers__Weather__ApiKey` | Optional Weather credential |

Keep secret values in the approved store and mounted files. Supply only non-secret configuration through Compose and `.env`.

## Start and verify

```sh
docker compose -f deploy/hvo-docker/compose.yaml --env-file deploy/hvo-docker/.env up -d --no-build --wait
curl --fail http://127.0.0.1:8080/health/live
curl --fail http://127.0.0.1:8080/health/ready
printf 'X-Api-Key: %s\n' "$(cat deploy/hvo-docker/secrets/Diagnostics__ApiKey)" |
  curl --fail --header @- http://127.0.0.1:8080/diagnostics
```

Run the diagnostics check from an account authorized to read the mounted key file. Use the actual secret directory and private host port if you overrode the defaults. Liveness returns `200` with `status: live`. Readiness returns a health summary. Diagnostics returns `401` without a key when a key is configured, and `200` with a valid key. The built-in probe uses the configured container private port, defaults to `8080`, and exits successfully only when liveness returns `200` within two seconds.

## Listener boundary

Both host bindings default to IPv4 loopback. Keep the private listener available only to approved operators and monitoring. If it needs remote access, bind explicitly to the dedicated management LAN or Tailscale interface and restrict access to approved clients with firewall rules or Tailscale ACLs. Use Docker Engine 28 or newer for loopback isolation on a shared network. Earlier releases allow same-segment hosts to reach localhost-published ports, so use network isolation or firewall rules that cover Docker forwarding on those releases. [Docker port publishing](https://docs.docker.com/engine/network/port-publishing/)

The public listener is the upstream for future HTTPS reverse-proxy ingress. Allowlist `/mcp`, `/.well-known/oauth-protected-resource`, and `/.well-known/oauth-protected-resource/mcp` on that listener. Keep Hub health, diagnostics, Keycloak administration, and LAN APIs on private interfaces. Kestrel serves HTTP on both container ports, including port `8443`. Terminate external TLS at the proxy.

## Roll back

Record the currently verified image tag or digest and non-secret configuration before upgrading. To roll back, restore that configuration, set `MCPHUB_IMAGE` to the prior image reference, and pull it if needed. Recreate the service with `up -d --no-build --force-recreate --wait` using the same Compose file and environment file. Recheck private health and authenticated diagnostics and confirm the public listener returns `404` for private paths.

## Security rehearsal

Run from the repository root on a Linux Docker host with Docker Compose, Bash, curl, and Python 3. The rehearsal requires temporary storage outside the Docker build context. Set `TMPDIR` to a short, local directory if the default temporary storage is network-mounted. On older Docker releases, use the network isolation described above.

```sh
deploy/hvo-docker/rehearsal/run-container-rehearsal.sh
python3 -I -m unittest discover -s deploy/hvo-docker/rehearsal -v
```

The live rehearsal builds a uniquely tagged image, starts the stack on ephemeral loopback host ports, and removes its containers, network, image tag, and synthetic secret files on exit. The Python checks run without Docker.
