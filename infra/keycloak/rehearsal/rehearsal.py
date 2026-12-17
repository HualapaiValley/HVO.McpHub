"""Live checks for the disposable Compose project created by run-rehearsal.sh."""

import argparse
import base64
from dataclasses import dataclass
import hashlib
from html.parser import HTMLParser
from http.client import HTTPException
from http.cookiejar import CookieJar, DefaultCookiePolicy
import json
import os
from pathlib import Path
import re
import secrets
import shlex
import shutil
import signal
import subprocess
import tempfile
import time
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urljoin, urlsplit
from urllib.request import build_opener, HTTPCookieProcessor, HTTPRedirectHandler, ProxyHandler, Request


DIRECTORY = Path(__file__).resolve().parent
AUDIENCE = "https://mcp.hualapaivalleyobservatory.org/mcp"
WRONG_AUDIENCE = "https://other.example.invalid/api"
WEBSITE = "hvo-website"
WEBSITE_CALLBACK = "http://127.0.0.1:18080/signin-oidc"
LOGOUT_CALLBACK = "http://127.0.0.1:18080/signout-callback-oidc"
PKCE_CLIENT = "hvo-pkce-rehearsal"
PKCE_CALLBACK = "http://127.0.0.1:18081/callback"
MCP_SERVICE = "hvo-mcp-service-rehearsal"
OTHER_SERVICE = "hvo-other-service"
WRONG_AUDIENCE_SERVICE = "hvo-wrong-audience-service"
READ_SCOPES = {
    "hvo:weather:read", "hvo:power:read", "hvo:sky:read", "hvo:cameras:read",
    "hvo:roof:read",
}
WRITE_SCOPES = {"hvo:notify:send", "hvo:notify:urgent", "hvo:roof:control"}


class RehearsalError(Exception):
    pass


class AudienceMismatch(RehearsalError):
    pass


def require(condition, message):
    if not condition:
        raise RehearsalError(message)


def encode64(value):
    return base64.urlsafe_b64encode(value).rstrip(b"=").decode("ascii")


def decode64(value):
    require(re.fullmatch(r"[A-Za-z0-9_-]+", value), "Invalid JWT base64url segment")
    return base64.b64decode(value + "=" * (-len(value) % 4), altchars=b"-_", validate=True)


def command(args, step, *, timeout=60, stdin=None, stdout=subprocess.PIPE):
    try:
        result = subprocess.run(
            args, stdin=stdin, stdout=stdout, stderr=subprocess.DEVNULL, timeout=timeout,
        )
    except subprocess.TimeoutExpired as error:
        raise RehearsalError(f"{step} timed out") from error
    require(result.returncode == 0, f"{step} exited with code {result.returncode}")
    return result.stdout


class CaptureRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class LoopbackCookiePolicy(DefaultCookiePolicy):
    def return_ok(self, cookie, request):
        return urlsplit(request.full_url).hostname == "127.0.0.1" and super().return_ok(cookie, request)


def browser():
    # Model browser handling of Secure cookies on the rehearsal's HTTP loopback origin.
    policy = LoopbackCookiePolicy(allowed_domains=("127.0.0.1",), secure_protocols=("http", "https"))
    return build_opener(ProxyHandler({}), HTTPCookieProcessor(CookieJar(policy)), CaptureRedirects())


class LoginForm(HTMLParser):
    found = False
    action = None

    def handle_starttag(self, tag, attrs):
        fields = dict(attrs)
        if tag == "form" and fields.get("id") == "kc-form-login":
            self.found = True
            self.action = fields.get("action")


@dataclass
class Response:
    status: int
    location: str | None
    body: bytes

    def json(self):
        return json.loads(self.body)


def request(opener, url, *, method=None, form=None, document=None, bearer=None, timeout=5):
    headers = {}
    data = None
    if form is not None:
        headers["Content-Type"] = "application/x-www-form-urlencoded"
        data = urlencode(form).encode()
    if document is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(document).encode()
    if bearer is not None:
        headers["Authorization"] = f"Bearer {bearer}"
    try:
        response = opener.open(Request(url, data=data, headers=headers, method=method), timeout=timeout)
    except HTTPError as error:
        response = error
    with response:
        return Response(response.status, response.headers.get("Location"), response.read())


def expect(response, status, step):
    require(response.status == status, f"{step} returned HTTP {response.status}, expected {status}")
    return response


def wait_for_json(opener, url, deadline, step, *, health_status=None):
    last_failure = "startup deadline elapsed before the first request"
    while (remaining := deadline - time.monotonic()) > 0:
        try:
            response = request(opener, url, timeout=min(5, remaining))
            if response.status == 200:
                body = response.json()
                if isinstance(body, dict) and (health_status is None or body.get("status") == health_status):
                    return body
                last_failure = "unexpected JSON response"
            elif 500 <= response.status < 600:
                last_failure = f"HTTP {response.status}"
            else:
                expect(response, 200, step)
        except (OSError, HTTPException, json.JSONDecodeError, UnicodeDecodeError) as error:
            last_failure = type(error).__name__
        time.sleep(max(0, min(2, deadline - time.monotonic())))
    raise RehearsalError(f"{step} timed out ({last_failure})")


def wait_ready(opener, port, deadline):
    url = f"http://127.0.0.1:{port}/health/ready"
    wait_for_json(opener, url, deadline, "Keycloak readiness", health_status="UP")


def der(tag, content):
    size = len(content)
    if size < 128:
        length = bytes([size])
    else:
        encoded_size = size.to_bytes((size.bit_length() + 7) // 8, "big")
        length = bytes([0x80 | len(encoded_size)]) + encoded_size
    return bytes([tag]) + length + content


def der_unsigned_integer(value):
    raw = decode64(value).lstrip(b"\0") or b"\0"
    return der(0x02, b"\0" + raw if raw[0] & 0x80 else raw)


def rsa_public_key(jwk):
    rsa_key = der(0x30, der_unsigned_integer(jwk["n"]) + der_unsigned_integer(jwk["e"]))
    # SubjectPublicKeyInfo, with the rsaEncryption algorithm identifier.
    algorithm = bytes.fromhex("300d06092a864886f70d0101010500")
    return der(0x30, algorithm + der(0x03, b"\0" + rsa_key))


def token_audiences(claims):
    audiences = claims.get("aud")
    if isinstance(audiences, str):
        return [audiences]
    return audiences if isinstance(audiences, list) else []


def validate_jwt(token, issuer, jwks, client, *, audience=None):
    segments = token.split(".")
    require(len(segments) == 3, "JWT must have three segments")
    header, claims = (json.loads(decode64(segment)) for segment in segments[:2])
    require(header.get("alg") == "RS256" and header.get("kid"), "JWT must identify an RS256 key")
    keys = [
        key for key in jwks["keys"]
        if key.get("kid") == header["kid"] and key.get("kty") == "RSA"
        and key.get("alg") == "RS256" and key.get("use") == "sig"
    ]
    require(len(keys) == 1, "JWKS did not contain exactly one matching RS256 signing key")
    with tempfile.TemporaryDirectory(prefix="signature-") as directory:
        key_file = Path(directory) / "public.der"
        signature_file = Path(directory) / "signature"
        message_file = Path(directory) / "message"
        key_file.write_bytes(rsa_public_key(keys[0]))
        signature_file.write_bytes(decode64(segments[2]))
        message_file.write_bytes(".".join(segments[:2]).encode("ascii"))
        command(
            ["openssl", "dgst", "-sha256", "-keyform", "DER", "-verify", str(key_file),
             "-signature", str(signature_file), str(message_file)],
            "JWT signature verification",
        )

    now = time.time()
    require(claims.get("iss") == issuer, "JWT issuer mismatch")
    require(claims.get("azp") == client, "JWT authorized party mismatch")
    require(isinstance(claims.get("sub"), str) and claims["sub"], "JWT is missing its subject")
    require(type(claims.get("exp")) is int and claims["exp"] > now, "JWT is expired or missing exp")
    require(type(claims.get("iat")) is int and claims["iat"] <= now + 5, "Invalid JWT issued-at time")
    require(type(claims.get("nbf", 0)) is int and claims.get("nbf", 0) <= now, "JWT is not active")
    if audience is not None and audience not in token_audiences(claims):
        raise AudienceMismatch("JWT did not contain the required audience")
    return claims


class Rehearsal:
    def __init__(self, directory, http_port, management_port, *, firewall_verified=False):
        self.directory = directory
        self.project = "hvo-rehearsal-" + secrets.token_hex(6)
        # Pin the CLI endpoint to the local Docker CE socket even if a remote context is selected.
        self.docker = ["docker", "--host", "unix:///var/run/docker.sock"]
        self.compose_command = [
            *self.docker, "compose", "--project-name", self.project,
            "--env-file", str(directory / ".env"), "-f", str(DIRECTORY / "compose.yaml"),
        ]
        self.admin_user = "rehearsal_" + secrets.token_hex(8)
        self.admin_password = secrets.token_urlsafe(32)
        self.user = "synthetic_" + secrets.token_hex(8)
        self.user_password = secrets.token_urlsafe(32)
        self.management_port = management_port
        self.firewall_verified = firewall_verified
        self.origin = f"http://127.0.0.1:{http_port}"
        self.issuer = self.origin + "/realms/hvo"
        self.http = browser()
        self.client_secrets = {}
        self.started = False
        # Compose gives exported environment variables precedence over --env-file values.
        values = {
            "REHEARSAL_DB_USER": "rehearsal_" + secrets.token_hex(8),
            "REHEARSAL_DB_PASSWORD": secrets.token_urlsafe(32),
            "REHEARSAL_ADMIN_USER": self.admin_user,
            "REHEARSAL_ADMIN_PASSWORD": self.admin_password,
            "KC_HTTP_PORT": http_port,
            "KC_MANAGEMENT_PORT": management_port,
        }
        with (directory / ".env").open("x") as env_file:
            for key, value in values.items():
                os.environ.pop(key, None)
                env_file.write(f"{key}={value}\n")
        # --host selects the socket once the CLI context override has been removed.
        os.environ.pop("DOCKER_CONTEXT", None)

    def compose(self, *args, timeout=60, stdin=None, stdout=subprocess.PIPE):
        return command(
            [*self.compose_command, *args], f"Compose {args[0]}", timeout=timeout,
            stdin=stdin, stdout=stdout,
        )

    def startup(self):
        if not self.firewall_verified:
            version = command(
                [*self.docker, "version", "--format={{.Server.Version}}"], "Docker Engine version check",
            ).decode().strip()
            major = version.partition(".")[0]
            require(major.isdecimal() and int(major) >= 28,
                    "Loopback isolation requires Docker Engine 28+ or an independently verified inbound firewall")
        self.compose("config", "--quiet")
        self.compose("pull", timeout=600)
        services = json.loads(self.compose("config", "--format", "json"))["services"]
        for name in ("postgres", "keycloak"):
            image = services[name]["image"]
            digests = json.loads(command(
                [*self.docker, "image", "inspect", "--format={{json .RepoDigests}}", image],
                "Image digest inspection",
            ))
            require(digests, "Pulled image has no repo digest")
            print(f"IMAGE {name} {image} {', '.join(sorted(digests))}", flush=True)
        self.started = True
        self.compose("up", "-d", "--pull", "never", timeout=240)
        postgres = self.compose("ps", "-q", "postgres").decode().strip()
        require(postgres, "PostgreSQL container is missing")
        health = command(
            [*self.docker, "inspect", "--format={{.State.Health.Status}}", postgres],
            "PostgreSQL health inspection",
        )
        require(health.strip() == b"healthy", "PostgreSQL healthcheck failed")
        self.read_discovery()

    def read_discovery(self):
        deadline = time.monotonic() + 240
        wait_ready(self.http, self.management_port, deadline)
        discovery = wait_for_json(
            self.http, self.issuer + "/.well-known/openid-configuration", deadline, "OIDC discovery",
        )
        require(discovery.get("issuer") == self.issuer, "OIDC discovery issuer mismatch")
        endpoints = {
            "authorization_endpoint": "/auth",
            "token_endpoint": "/token",
            "jwks_uri": "/certs",
            "end_session_endpoint": "/logout",
            "registration_endpoint": "/clients-registrations/openid-connect",
        }
        for field, path in endpoints.items():
            prefix = "" if field == "registration_endpoint" else "/protocol/openid-connect"
            require(discovery.get(field) == self.issuer + prefix + path, f"Unexpected discovery {field}")
        require("S256" in discovery.get("code_challenge_methods_supported", []), "S256 not advertised")
        require("RS256" in discovery.get("id_token_signing_alg_values_supported", []), "RS256 not advertised")
        self.jwks = wait_for_json(self.http, discovery["jwks_uri"], deadline, "JWKS retrieval")
        self.discovery = discovery

    def provision(self):
        admin_token = expect(request(
            self.http, self.origin + "/realms/master/protocol/openid-connect/token",
            form={"grant_type": "password", "client_id": "admin-cli",
                  "username": self.admin_user, "password": self.admin_password},
        ), 200, "Bootstrap admin login").json()["access_token"]
        admin = self.origin + "/admin/realms/hvo"

        def admin_request(path, status, *, method=None, document=None):
            return expect(request(
                self.http, admin + path, method=method, document=document, bearer=admin_token,
            ), status, f"Admin API {method or 'GET'}")

        created = admin_request("/users", 201, document={
            "username": self.user,
            "enabled": True,
            "email": f"{self.user}@example.invalid",
            "emailVerified": True,
            "firstName": "Synthetic",
            "lastName": "Rehearsal",
            "credentials": [{"type": "password", "value": self.user_password, "temporary": False}],
        })
        require(created.location, "Admin API did not return the synthetic user's location")
        user_id = urlsplit(created.location).path.rsplit("/", 1)[-1]
        require(re.fullmatch(r"[A-Za-z0-9-]+", user_id), "Invalid synthetic user ID")
        self.user_id = user_id

        for client in (WEBSITE, MCP_SERVICE, OTHER_SERVICE, WRONG_AUDIENCE_SERVICE):
            matches = admin_request("/clients?" + urlencode({"clientId": client}), 200).json()
            require(len(matches) == 1 and matches[0]["clientId"] == client, "Pre-registered client missing")
            client_id = matches[0]["id"]
            require(re.fullmatch(r"[A-Za-z0-9-]+", client_id), "Invalid internal client ID")
            path = f"/clients/{client_id}"
            secret = admin_request(path + "/client-secret", 200, method="POST").json()["value"]
            require(isinstance(secret, str) and secret, "Client secret generation failed")
            self.client_secrets[client] = secret
            if client == WEBSITE:
                role = admin_request(path + "/roles/Admin", 200).json()
                admin_request(f"/users/{user_id}/role-mappings/clients/{client_id}", 204, document=[role])

    def authorization(self, client, callback, challenge, state, nonce, *, challenge_method="S256"):
        query = {
            "client_id": client, "redirect_uri": callback, "scope": "openid", "response_type": "code",
            "state": state, "nonce": nonce,
        }
        if challenge is not None:
            query.update(code_challenge=challenge, code_challenge_method=challenge_method)
        return self.discovery["authorization_endpoint"] + "?" + urlencode(query)

    def callback(self, response, callback):
        require(response.status in {302, 303} and response.location, "Expected a callback redirect")
        target = urlsplit(response.location)
        require(not target.fragment, "Callback contains a fragment")
        require(target._replace(query="").geturl() == callback, "Keycloak redirected to an unexpected callback")
        return parse_qs(target.query)

    def login(self, client, callback, *, negative=None):
        session = browser()
        verifier = secrets.token_urlsafe(48)
        challenge = encode64(hashlib.sha256(verifier.encode("ascii")).digest())
        state, nonce = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
        page = expect(
            request(session, self.authorization(client, callback, challenge, state, nonce)),
            200, "Authorization page",
        )
        form = LoginForm()
        form.feed(page.body.decode("utf-8"))
        require(form.action, "Keycloak login form is missing")
        action = urljoin(self.origin, form.action)
        parsed = urlsplit(action)
        require(
            parsed._replace(path="", query="", fragment="").geturl() == self.origin
            and parsed.path == "/realms/hvo/login-actions/authenticate",
            "Login form action is outside the rehearsal realm",
        )
        result = request(session, action, form={"username": self.user, "password": self.user_password})
        query = self.callback(result, callback)
        require(query.get("state") == [state] and "error" not in query, "Login callback failed state or error check")
        require(len(query.get("code", [])) == 1, "Login callback did not contain one authorization code")
        fields = {"code": query["code"][0], "redirect_uri": callback}
        if negative != "missing":
            fields["code_verifier"] = secrets.token_urlsafe(48) if negative == "wrong" else verifier
        response = self.token_request(client, "authorization_code", **fields)
        if negative:
            error = expect(response, 400, f"PKCE {negative} verifier").json()
            expected = "verifier not specified" if negative == "missing" else "code mismatch"
            require(
                error.get("error") == "invalid_grant"
                and expected in error.get("error_description", "").lower(),
                f"Keycloak did not reject the {negative} verifier for the expected PKCE reason",
            )
            return None

        tokens = expect(response, 200, "Authorization code exchange").json()
        identity = self.validate(tokens["id_token"], client, client)
        access = self.validate(tokens["access_token"], client)
        require(identity.get("nonce") == nonce, "ID token nonce mismatch")
        require(identity["sub"] == self.user_id == access["sub"], "Token subject differs from the synthetic user")
        return session, tokens, identity, access

    def token_request(self, client, grant, **fields):
        if client in self.client_secrets:
            fields["client_secret"] = self.client_secrets[client]
        return request(
            self.http, self.discovery["token_endpoint"],
            form={"client_id": client, "grant_type": grant, **fields},
        )

    def validate(self, token, client, audience=None):
        return validate_jwt(token, self.issuer, self.jwks, client, audience=audience)

    def verify_pkce_enforced(self, client, callback):
        for challenge, method, description in (
            (None, "S256", "missing challenge"),
            (secrets.token_urlsafe(48), "plain", "plain challenge"),
        ):
            state = secrets.token_urlsafe(24)
            url = self.authorization(client, callback, challenge, state, secrets.token_urlsafe(24),
                                     challenge_method=method)
            response = request(browser(), url)
            form = LoginForm()
            form.feed(response.body.decode("utf-8", errors="replace"))
            require(not form.found, f"{client} showed a login form with {description}")
            if response.status == 400:
                continue
            query = self.callback(response, callback)
            require(query.get("error") == ["invalid_request"] and query.get("state") == [state]
                    and "code" not in query, f"{client} failed to reject {description}")

    def pkce(self):
        self.provision()
        self.verify_pkce_enforced(PKCE_CLIENT, PKCE_CALLBACK)
        self.verify_pkce_enforced(WEBSITE, WEBSITE_CALLBACK)
        for negative in ("missing", "wrong"):
            # Each exchange gets its own code because a failure can consume it.
            self.login(PKCE_CLIENT, PKCE_CALLBACK, negative=negative)
        self.login(PKCE_CLIENT, PKCE_CALLBACK)

    def website(self):
        session, tokens, identity, access = self.login(WEBSITE, WEBSITE_CALLBACK)
        for claims in (identity, access):
            require(claims.get("roles") == ["Admin"], "Website token does not contain the flat Admin role")

        invalid_target = WEBSITE_CALLBACK + "/unregistered"
        auth_url = self.authorization(
            WEBSITE, invalid_target, encode64(hashlib.sha256(secrets.token_bytes(32)).digest()),
            secrets.token_urlsafe(24), secrets.token_urlsafe(24),
        )
        invalid = expect(request(browser(), auth_url), 400, "Unregistered website redirect")
        require(not invalid.location and b"redirect_uri" in invalid.body, "Website redirect failed for the wrong reason")

        state = secrets.token_urlsafe(24)
        url = self.discovery["end_session_endpoint"] + "?" + urlencode({
            "id_token_hint": tokens["id_token"], "post_logout_redirect_uri": LOGOUT_CALLBACK, "state": state,
        })
        require(self.callback(request(session, url), LOGOUT_CALLBACK) == {"state": [state]},
                "Website logout callback did not preserve state")

    def service(self):
        response = self.token_request(MCP_SERVICE, "client_credentials", scope=" ".join(sorted(READ_SCOPES)))
        token = expect(response, 200, "MCP service token").json()["access_token"]
        claims = self.validate(token, MCP_SERVICE, AUDIENCE)
        require(set(claims.get("scope", "").split()) == READ_SCOPES, "MCP token scope set differs from the read allowlist")
        return claims["sub"]

    def scoped_tokens(self):
        self.service_subject = self.service()
        for scope in sorted(WRITE_SCOPES):
            response = self.token_request(MCP_SERVICE, "client_credentials", scope=scope)
            if response.status == 400:
                require(response.json().get("error") == "invalid_scope", f"Unexpected error requesting {scope}")
            else:
                token = expect(response, 200, f"Service token requesting {scope}").json()["access_token"]
                claims = self.validate(token, MCP_SERVICE, AUDIENCE)
                require(not WRITE_SCOPES.intersection(claims.get("scope", "").split()),
                        "MCP service was granted a write scope")
        for client in (OTHER_SERVICE, WRONG_AUDIENCE_SERVICE):
            response = expect(self.token_request(client, "client_credentials"), 200, f"{client} token")
            token = response.json()["access_token"]
            claims = self.validate(token, client)
            if client == OTHER_SERVICE:
                require("aud" not in claims, f"{client} token unexpectedly contained an audience")
            else:
                require(token_audiences(claims) == [WRONG_AUDIENCE], f"{client} token lacked its distinct audience")
            try:
                self.validate(token, client, AUDIENCE)
            except AudienceMismatch:
                continue
            raise RehearsalError(f"MCP validator accepted a token from {client}")

        response = request(self.http, self.discovery["registration_endpoint"], document={
            "client_name": "anonymous-rehearsal-attempt",
            "redirect_uris": [PKCE_CALLBACK],
            "grant_types": ["authorization_code"],
            "response_types": ["code"],
            "token_endpoint_auth_method": "none",
        })
        require(response.status in {401, 403}, f"Anonymous DCR returned HTTP {response.status}")

    def backup_restore(self):
        dump = self.directory / "rehearsal.dump"
        try:
            with dump.open("xb") as output:
                self.compose(
                    "exec", "-T", "postgres", "sh", "-ec",
                    'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" --format=custom', stdout=output,
                )
            require(dump.stat().st_size > 0, "PostgreSQL backup is empty")
            self.compose("stop", "keycloak")
            self.compose(
                "exec", "-T", "postgres", "sh", "-ec",
                'dropdb --force -U "$POSTGRES_USER" "$POSTGRES_DB"; createdb -U "$POSTGRES_USER" "$POSTGRES_DB"',
            )
            empty = self.compose(
                "exec", "-T", "postgres", "sh", "-ec",
                'psql -XAt -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
                " -c \"SELECT to_regclass('public.realm') IS NULL\"",
            )
            require(empty.strip() == b"t", "Keycloak schema remains after database recreation")
            with dump.open("rb") as source:
                self.compose(
                    "exec", "-T", "postgres", "sh", "-ec",
                    'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --exit-on-error --single-transaction',
                    stdin=source,
                )
        finally:
            dump.unlink(missing_ok=True)

        self.compose("start", "keycloak")
        self.read_discovery()
        self.login(PKCE_CLIENT, PKCE_CALLBACK)
        require(self.service() == self.service_subject, "Restored service account has a different subject")


def port_number(value):
    if not re.fullmatch(r"[1-9][0-9]{0,4}", value) or not 1024 <= int(value) <= 65535:
        raise argparse.ArgumentTypeError("use a port between 1024 and 65535")
    return int(value)


def interrupted(signum, _frame):
    raise RehearsalError(f"Interrupted by signal {signum}")


def main():
    parser = argparse.ArgumentParser(description="Verify the isolated Keycloak and PostgreSQL stack.")
    parser.add_argument("--keep", action="store_true", help="Keep the rehearsal stack and its private .env")
    parser.add_argument("--http-port", type=port_number, default=18085)
    parser.add_argument("--management-port", type=port_number, default=19000)
    parser.add_argument("--firewall-verified", action="store_true",
                        help="Confirm independent inbound firewall isolation before using an older Docker Engine")
    args = parser.parse_args()
    if args.http_port == args.management_port or {args.http_port, args.management_port} & {18080, 18081}:
        parser.error("use distinct stack ports that do not overlap with the callback ports")
    for name in ("docker", "openssl"):
        if shutil.which(name) is None:
            parser.error(f"{name} is required")
    signal.signal(signal.SIGINT, interrupted)
    signal.signal(signal.SIGTERM, interrupted)

    runtime = Path(tempfile.mkdtemp(prefix="hvo-keycloak-"))
    rehearsal = None
    success = False
    gates = [
        ("startup and discovery", Rehearsal.startup),
        ("S256 authorization enforcement, user login and negative verifiers", Rehearsal.pkce),
        ("website callback, flat roles and RP logout", Rehearsal.website),
        ("service scopes, audience rejection and anonymous DCR", Rehearsal.scoped_tokens),
        ("PostgreSQL backup, recreate and restore", Rehearsal.backup_restore),
    ]
    statuses = ["SKIP"] * len(gates)
    active = None
    try:
        rehearsal = Rehearsal(runtime, args.http_port, args.management_port, firewall_verified=args.firewall_verified)
        for index, (name, gate) in enumerate(gates):
            active = index
            print(f"RUN {index + 1} {name}", flush=True)
            gate(rehearsal)
            statuses[index] = "PASS"
        success = True
    except RehearsalError as error:
        if active is not None:
            statuses[active] = "FAIL"
        print(f"ERROR {error}", flush=True)
    except Exception as error:
        if active is not None:
            statuses[active] = "FAIL"
        # HTTP bodies, request fields, and CLI diagnostics may contain credentials.
        print(f"ERROR {type(error).__name__}", flush=True)
    finally:
        if rehearsal and rehearsal.started:
            cleanup = shlex.join([*rehearsal.compose_command, "down", "-v"])
            if args.keep:
                print(f"KEPT {rehearsal.project}", flush=True)
            else:
                try:
                    rehearsal.compose("down", "-v", timeout=120)
                except RehearsalError as error:
                    print(f"ERROR cleanup failed: {error}", flush=True)
                    success = False
                    args.keep = True
            if args.keep:
                print(f"CLEANUP {cleanup} && rm -r -- {shlex.quote(str(runtime))}", flush=True)
        if not args.keep or not rehearsal or not rehearsal.started:
            shutil.rmtree(runtime)
        for index, ((name, _), status) in enumerate(zip(gates, statuses), start=1):
            print(f"GATE {index} {status} {name}", flush=True)
    return 0 if success else 1


if __name__ == "__main__":
    raise SystemExit(main())
