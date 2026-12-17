"""Offline checks for browserless login and signed JWT validation."""

from email.message import Message
from io import BytesIO
import json
from pathlib import Path
import subprocess
import tempfile
import time
import unittest
from urllib.parse import urlsplit
from urllib.request import BaseHandler
from urllib.response import addinfourl

from rehearsal import (
    AUDIENCE, MCP_SERVICE, WRONG_AUDIENCE, AudienceMismatch, RehearsalError,
    browser, decode64, encode64, request, validate_jwt,
)


AUTHORIZATION = "/realms/hvo/protocol/openid-connect/auth"
LOGIN = "/realms/hvo/login-actions/authenticate"
ORIGIN = "http://127.0.0.1:18085"
SESSION_COOKIES = ("AUTH_SESSION_ID", "KC_AUTH_SESSION_HASH", "KC_RESTART")


class LoginFixture(BaseHandler):
    def default_open(self, request):
        headers = Message()
        if urlsplit(request.full_url).path == AUTHORIZATION:
            for name in SESSION_COOKIES:
                headers.add_header("Set-Cookie", f"{name}=fixture; Path=/realms/hvo/; SameSite=None; Secure")
        received = request.get_header("Cookie", "").encode("ascii")
        response = addinfourl(BytesIO(received), headers, request.full_url, 200)
        response.msg = "OK"
        return response


class LoopbackCookieTests(unittest.TestCase):
    def setUp(self):
        self.opener = browser()
        self.opener.add_handler(LoginFixture())
        request(self.opener, ORIGIN + AUTHORIZATION)

    def test_secure_session_cookies_reach_the_loopback_login_post(self):
        response = request(self.opener, ORIGIN + LOGIN, form={"username": "synthetic"})
        expected = {f"{name}=fixture".encode("ascii") for name in SESSION_COOKIES}
        self.assertEqual(expected, set(response.body.split(b"; ")))
        self.assertEqual(b"", request(self.opener, ORIGIN + "/realms/other").body)

    def test_secure_session_cookies_are_never_sent_to_other_hosts(self):
        for origin in (
            "http://localhost:18085",
            "http://127.0.0.2:18085",
            "http://[::1]:18085",
            "http://rehearsal.127.0.0.1",
            "https://rehearsal.127.0.0.1",
            "https://example.invalid",
        ):
            with self.subTest(origin=origin):
                request(self.opener, origin + AUTHORIZATION)
                self.assertEqual(b"", request(self.opener, origin + LOGIN).body)


class JwtValidatorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        directory = tempfile.TemporaryDirectory(prefix="rehearsal-jwt-test-")
        cls.addClassCleanup(directory.cleanup)
        cls.private_key = str(Path(directory.name) / "rsa.pem")
        subprocess.run(
            ["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
             "-out", cls.private_key],
            check=True, capture_output=True,
        )
        modulus = subprocess.run(
            ["openssl", "rsa", "-in", cls.private_key, "-noout", "-modulus"],
            check=True, capture_output=True, text=True,
        ).stdout.strip().split("=", 1)[1]
        cls.jwks = {"keys": [{
            "kid": "fixture", "alg": "RS256", "kty": "RSA", "use": "sig",
            "n": encode64(bytes.fromhex(modulus)), "e": encode64(b"\x01\x00\x01"),
        }]}

    def setUp(self):
        now = int(time.time())
        self.issuer = ORIGIN + "/realms/hvo"
        self.claims = {
            "iss": self.issuer, "azp": MCP_SERVICE, "sub": "synthetic-service",
            "iat": now, "exp": now + 60, "aud": AUDIENCE,
        }

    def sign(self):
        header = {"kid": "fixture", "alg": "RS256"}
        payload = ".".join(encode64(json.dumps(item).encode()) for item in (header, self.claims))
        signature = subprocess.run(
            ["openssl", "dgst", "-sha256", "-sign", self.private_key],
            input=payload.encode("ascii"), check=True, capture_output=True,
        ).stdout
        return f"{payload}.{encode64(signature)}"

    def validate(self, token):
        return validate_jwt(token, self.issuer, self.jwks, MCP_SERVICE, audience=AUDIENCE)

    def test_valid_signed_token(self):
        for audience in (AUDIENCE, [AUDIENCE]):
            with self.subTest(audience=audience):
                self.claims["aud"] = audience
                self.assertEqual(self.claims, self.validate(self.sign()))

    def test_tampered_signature(self):
        payload, encoded_signature = self.sign().rsplit(".", 1)
        signature = bytearray(decode64(encoded_signature))
        signature[0] ^= 1
        with self.assertRaisesRegex(RehearsalError, "signature verification"):
            self.validate(f"{payload}.{encode64(signature)}")

    def test_wrong_issuer(self):
        self.claims["iss"] = ORIGIN + "/realms/other"
        with self.assertRaisesRegex(RehearsalError, "issuer mismatch"):
            self.validate(self.sign())

    def test_expired_token(self):
        self.claims["exp"] = self.claims["iat"] - 1
        with self.assertRaisesRegex(RehearsalError, "expired"):
            self.validate(self.sign())

    def test_missing_audience(self):
        del self.claims["aud"]
        with self.assertRaises(AudienceMismatch):
            self.validate(self.sign())

    def test_wrong_audience(self):
        self.claims["aud"] = WRONG_AUDIENCE
        with self.assertRaises(AudienceMismatch):
            self.validate(self.sign())
