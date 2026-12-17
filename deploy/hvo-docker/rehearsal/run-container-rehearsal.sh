#!/usr/bin/env bash
set -euo pipefail
umask 002

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../.." && pwd -P)
cd -- "$repo_root"

# Use the rehearsal's own configuration even when launched from an operator shell.
for setting in "${!MCPHUB_@}"; do
    unset "$setting"
done
unset Auth__AllowedOrigins__0 Providers__Cameras__AllowedCameras__0

fail() {
    printf 'FAIL %s\n' "$1" >&2
    exit 1
}

scratch_root=$(CDPATH= cd -- "${TMPDIR:-/tmp}" && pwd -P)
if [[ "$scratch_root" == "$repo_root" || "$scratch_root" == "$repo_root/"* ]]; then
    fail "TMPDIR must be outside the Docker build context"
fi

scratch=$(mktemp -d "$scratch_root/mcphub-rehearsal.XXXXXXXX")
project=mcphub-rehearsal-${scratch##*.}
project=${project,,}
export MCPHUB_IMAGE="$project:local"
export MCPHUB_SECRETS_DIR="$scratch/secrets"
export MCPHUB_PRIVATE_PORT=0 MCPHUB_PUBLIC_PORT=0

compose=(docker compose --env-file /dev/null -f deploy/hvo-docker/compose.yaml -p "$project")
project_filter="label=com.docker.compose.project=$project"

cleanup() {
    local status=$? cleanup_failed=0 containers networks volumes
    "${compose[@]}" down --remove-orphans -v || cleanup_failed=1
    if docker image inspect "$MCPHUB_IMAGE" >/dev/null 2>&1; then
        docker image rm "$MCPHUB_IMAGE" || cleanup_failed=1
    fi
    rm -rf -- "$scratch" || cleanup_failed=1

    containers=$(docker ps -aq --filter "$project_filter") || cleanup_failed=1
    networks=$(docker network ls -q --filter "$project_filter") || cleanup_failed=1
    volumes=$(docker volume ls -q --filter "$project_filter") || cleanup_failed=1
    if [[ -n "$containers$networks$volumes" || -e "$scratch" ]] ||
        docker image inspect "$MCPHUB_IMAGE" >/dev/null 2>&1; then
        cleanup_failed=1
    fi

    if (( cleanup_failed )); then
        fail "teardown for $project"
    fi
    printf 'PASS teardown (%s, no rehearsal containers, networks, volumes, image tag, or scratch directory)\n' "$project"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

"${compose[@]}" build --no-cache mcphub

# The outer mktemp directory is private. Inside the bind mount, allow traversal
# and file reads by the non-root container UID.
mkdir -m 0755 -- "$MCPHUB_SECRETS_DIR"
printf '%s\n' 'fixture-diagnostics-key-42' > "$MCPHUB_SECRETS_DIR/Diagnostics__ApiKey"
printf '%s\n' 'fixture-weather-key-42' > "$MCPHUB_SECRETS_DIR/Providers__Weather__ApiKey"
printf '%s\n' 'fixture-camera-user-42' > "$MCPHUB_SECRETS_DIR/Providers__Cameras__Username"
printf '%s\n' 'fixture-camera-password-42' > "$MCPHUB_SECRETS_DIR/Providers__Cameras__Password"
chmod 0644 "$MCPHUB_SECRETS_DIR"/*
cat "$MCPHUB_SECRETS_DIR"/* > "$scratch/secret-patterns"
printf 'X-Api-Key: %s\n' "$(< "$MCPHUB_SECRETS_DIR/Diagnostics__ApiKey")" > "$scratch/diagnostics-header"

assert_no_secrets() {
    local result=0
    LC_ALL=C grep -Fq -f "$scratch/secret-patterns" -- "$1" || result=$?
    [[ $result == 1 ]] || fail "secret scan for $2"
}

"${compose[@]}" up -d --no-build --wait --wait-timeout 90 mcphub
container=$("${compose[@]}" ps -q mcphub)
[[ -n "$container" ]] || fail "running Hub container"
docker inspect "$container" > "$scratch/inspect"
docker top "$container" -eo pid,uid > "$scratch/uids"
python3 -I - "$scratch/inspect" "$scratch/uids" <<'PY'
import json
import sys
from pathlib import Path

container, = json.loads(Path(sys.argv[1]).read_text())
host = container["HostConfig"]
user = container["Config"]["User"].split(":", 1)[0]
effective_uids = [int(row.split()[1]) for row in Path(sys.argv[2]).read_text().splitlines()[1:]]
assert user.isdecimal() and int(user) > 0, "Configured user must be a non-root UID"
assert effective_uids and all(uid > 0 for uid in effective_uids), "Container process runs as root"
assert host["ReadonlyRootfs"] is True, "Root filesystem must be read-only"
assert "ALL" in host["CapDrop"], "All capabilities must be dropped"
assert "no-new-privileges:true" in host["SecurityOpt"], "Missing no-new-privileges"
assert container["State"]["Health"]["Status"] == "healthy", "Container must be healthy"
mount, = (item for item in container["Mounts"] if item["Destination"] == "/run/secrets")
assert mount["Type"] == "bind" and mount["RW"] is False, "Secrets mount must be read-only"
PY
printf 'PASS runtime UID, read-only root and secrets mount, dropped capabilities, no-new-privileges, and Docker HEALTHCHECK\n'

private_address=$("${compose[@]}" port mcphub 8080)
public_address=$("${compose[@]}" port mcphub 8443)
for address in "$private_address" "$public_address"; do
    [[ "$address" =~ ^127\.0\.0\.1:[1-9][0-9]*$ ]] || fail "ephemeral loopback port binding"
done
[[ "$private_address" != "$public_address" ]] || fail "distinct listener bindings"
printf 'PASS distinct ephemeral loopback ports\n'

request() {
    local address=$1 path=$2 expected=$3 status
    shift 3
    status=$(curl -q --noproxy '*' --silent --show-error --max-time 5 \
        --dump-header "$scratch/headers" --output "$scratch/body" --write-out '%{http_code}' \
        "$@" "http://$address$path")
    [[ "$status" == "$expected" ]] || fail "$path returned HTTP $status (expected $expected)"
    assert_no_secrets "$scratch/headers" "$path headers"
    assert_no_secrets "$scratch/body" "$path body"
}

assert_json_status() {
    python3 -I - "$scratch/body" "$1" <<'PY'
import json
import sys
from pathlib import Path

payload = json.loads(Path(sys.argv[1]).read_text())
assert payload.get("status") == sys.argv[2], "Unexpected JSON status"
PY
}

mcp_request=(
    --header 'Content-Type: application/json'
    --header 'Accept: application/json, text/event-stream'
    --data '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"rehearsal","version":"1"}}}'
)

assert_mcp_endpoints() {
    local address=$1
    request "$address" /mcp 401 "${mcp_request[@]}"
    grep -Eiq '^WWW-Authenticate:[[:space:]]*Bearer([[:space:]]|,).*resource_metadata="https://mcp\.example/\.well-known/oauth-protected-resource/mcp"' \
        "$scratch/headers" || fail "missing RFC 9728 challenge"
    request "$address" /.well-known/oauth-protected-resource/mcp 200
}

request "$private_address" /health/live 200
assert_json_status live
for path in /health/ready /health; do
    request "$private_address" "$path" 200
    assert_json_status ready
done
request "$private_address" /diagnostics 401
request "$private_address" /diagnostics 200 --header "@$scratch/diagnostics-header"
assert_json_status ready
assert_mcp_endpoints "$private_address"
printf 'PASS private liveness, readiness, authenticated diagnostics, MCP challenge, and resource metadata\n'

for path in /health /health/live /health/ready /diagnostics /admin; do
    request "$public_address" "$path" 404
done
assert_mcp_endpoints "$public_address"
request "$public_address" /mcp 403 "${mcp_request[@]}" --header 'Origin: https://untrusted.example'
printf 'PASS public isolation, MCP challenge, resource metadata, and origin rejection\n'

docker history --no-trunc "$MCPHUB_IMAGE" > "$scratch/history"
docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container" > "$scratch/env"
docker logs "$container" > "$scratch/logs" 2>&1
assert_no_secrets "$scratch/history" "image history"
assert_no_secrets "$scratch/inspect" "container inspect"
assert_no_secrets "$scratch/env" "container environment"
assert_no_secrets "$scratch/logs" "container logs"
printf 'PASS secret-free HTTP responses, image history, container inspect, environment, and logs\n'

warning_status=0
grep -Fq -- 'Overriding address(es)' "$scratch/logs" || warning_status=$?
[[ $warning_status == 1 ]] || fail "Kestrel address override warning check"
printf 'PASS no Kestrel address override warning in container logs\n'
