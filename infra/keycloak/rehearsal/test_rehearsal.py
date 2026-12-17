"""Offline checks for the rehearsal's browserless login."""

from email.message import Message
from io import BytesIO
import unittest
from urllib.parse import urlsplit
from urllib.request import BaseHandler
from urllib.response import addinfourl

from rehearsal import browser, request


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
