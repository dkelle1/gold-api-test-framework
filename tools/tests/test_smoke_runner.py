"""Smoke runner against in-process stubs: profile, headers, read-only, authentication modes."""

from __future__ import annotations

import json
import unittest
import urllib.parse

from support import MockService, StubServer, Workspace, items_spec, run_tool, token_spec

import openapi_common as common
import smoke_runner

STATIC = {"TEST_Authentication__Mode": "StaticToken", "TEST_Authentication__Token": "tok-secret-123456"}


class Stack:
    """Token issuer + two CRUD services (spec-driven mocks) registered in a temp catalog."""

    def __init__(self, test, auth: common.AuthSettings | None = None, **config) -> None:
        if "auth_config" in config:                 # the "auth" section of the tools config
            config["auth"] = config.pop("auth_config")
        self.token = MockService(test, token_spec(), is_auth_issuer=True)
        self.items = MockService(test, items_spec("items"), auth=auth)
        self.notes = MockService(test, items_spec("notes", prefix=""), auth=auth)
        self.ws = Workspace(test).standard(self.token.url, self.items.url, self.notes.url, **config)

    def run(self, *argv: str, environ: dict | None = None) -> tuple[int, str, str]:
        return run_tool(smoke_runner, "--config", str(self.ws.config_path), *argv, environ=environ)

    @property
    def all_requests(self) -> list:
        return self.token.requests + self.items.requests + self.notes.requests


class DefaultRunTests(unittest.TestCase):
    def test_full_run_passes_and_uses_the_session_token(self):
        stack = Stack(self)
        code, out, err = stack.run()
        self.assertEqual((code, err), (0, ""), out)
        self.assertIn("0 failed", out)
        self.assertEqual([str(r) for r in stack.token.requests], ["POST /auth/register"])

        protected = [r for r in stack.items.requests if not r.path.endswith("/public")]
        with_token = [r for r in protected if r.header("authorization")]
        self.assertTrue(all(r.header("authorization").startswith("Bearer ") for r in with_token))
        # every protected GET is repeated anonymously as the negative check
        self.assertEqual(len(protected) - len(with_token),
                         sum(1 for r in with_token if r.method == "GET"))
        # security: [] -> the operation is called without the credential
        public = [r for r in stack.items.requests if r.path.endswith("/public")]
        self.assertEqual([r.header("authorization") for r in public], [None])

    def test_failures_give_exit_code_1(self):
        stack = Stack(self)
        broken = StubServer(self, lambda request: (500, {"error": "boom"}))
        code, out, _ = stack.run(environ={"TEST_Services__NoteService__BaseUrl": broken.url})
        self.assertEqual(code, 1)
        self.assertIn("got HTTP 500", out)

    def test_unreachable_token_issuer_fails_instead_of_crashing(self):
        stack = Stack(self)
        code, out, _ = stack.run(environ={"TEST_Services__TokenService__BaseUrl": "http://127.0.0.1:9"})
        self.assertEqual(code, 1)
        self.assertIn("cannot authenticate", out)
        self.assertEqual(stack.items.requests, [])

    def test_service_can_be_given_several_times_or_comma_separated(self):
        stack = Stack(self)
        code, out, _ = stack.run("--service", "notes")
        self.assertEqual(code, 0)
        self.assertEqual(stack.items.requests, [])
        self.assertTrue(stack.notes.requests)

        for argv in (["--service", "items", "--service", "NoteService"], ["--service", "items,notes"]):
            stack = Stack(self)
            code, out, _ = stack.run(*argv)
            self.assertEqual(code, 0)
            self.assertTrue(stack.items.requests and stack.notes.requests, argv)

        code, _, err = Stack(self).run("--service", "ghost")
        self.assertEqual(code, 2)
        self.assertIn("unknown service 'ghost'", err)


class ProfileTests(unittest.TestCase):
    def test_only_services_of_the_profile_are_exercised(self):
        stack = Stack(self)
        stack.ws.profile("small", {"Profile": {"Services": ["TokenService", "ItemService"]}})
        code, out, _ = stack.run(environ={"TEST_PROFILE": "small"})
        self.assertEqual(code, 0)
        self.assertTrue(stack.items.requests)
        self.assertEqual(stack.notes.requests, [])
        self.assertIn("NoteService - skipped: not part of customer profile 'small'", out)
        self.assertIn("services not part of the run: NoteService", out)

    def test_list_shows_disabled_services_with_the_reason(self):
        stack = Stack(self)
        stack.ws.profile("small", {"Profile": {"Services": ["TokenService", "ItemService"]},
                                   "Services": {"ItemService": {"Version": "2.4"}}})
        code, out, _ = stack.run("--list", "--profile", "small")
        self.assertEqual(code, 0)
        self.assertIn("Profile: customer profile 'small'", out)
        self.assertIn(f"ItemService v2.4 ({stack.items.url}) - 6 endpoints:", out)
        self.assertIn("NoteService - skipped: not part of customer profile 'small'", out)
        self.assertEqual(stack.all_requests, [])       # --list sends nothing

        code, out, _ = stack.run("--list", environ={"TEST_Services__ItemService__Enabled": "false"})
        self.assertIn("ItemService - skipped: disabled (TEST_Services__ItemService__Enabled=false)", out)

    def test_missing_profile_is_exit_code_2(self):
        stack = Stack(self)
        stack.ws.profile("small", {"Profile": {}})
        code, out, err = stack.run("--list", environ={"TEST_PROFILE": "nope"})
        self.assertEqual(code, 2)
        self.assertIn("Available profiles: small", err)
        self.assertEqual(out, "")

    def test_session_token_needs_an_enabled_issuer(self):
        stack = Stack(self)
        stack.ws.profile("no-issuer", {"Profile": {"Services": ["ItemService"]}})
        code, _, err = stack.run("--profile", "no-issuer")
        self.assertEqual(code, 2)
        self.assertIn("needs the token issuer TokenService", err)


class HeaderTests(unittest.TestCase):
    def test_tenant_and_default_headers_are_sent_with_every_request(self):
        stack = Stack(self, tenant={"value": "acme"}, defaultHeaders={"X-Api-Version": "2"})
        stack.ws.profile("acme", {
            "DefaultHeaders": {"X-Channel": "qa"},
            "Services": {"ItemService": {"Headers": {"X-Item-Flag": "on"}},
                         "NoteService": {"SendTenantHeader": False}}})
        code, out, _ = stack.run("--profile", "acme")
        self.assertEqual(code, 0, out)
        self.assertIn("tenant: X-Tenant-Id: acme", out)

        self.assertTrue(stack.token.requests and stack.items.requests and stack.notes.requests)
        for request in stack.all_requests:
            self.assertEqual(request.header("X-Api-Version"), "2", request)
            self.assertEqual(request.header("X-Channel"), "qa", request)
        for request in stack.token.requests + stack.items.requests:     # token request included
            self.assertEqual(request.header("X-Tenant-Id"), "acme", request)
        for request in stack.items.requests:
            self.assertEqual(request.header("X-Item-Flag"), "on", request)
        for request in stack.notes.requests:
            self.assertIsNone(request.header("X-Tenant-Id"), request)
            self.assertIsNone(request.header("X-Item-Flag"), request)

    def test_tenant_from_the_environment_and_custom_header_name(self):
        stack = Stack(self)
        code, _, _ = stack.run(environ={"TEST_Tenant__Value": "t-env", "TEST_Tenant__HeaderName": "X-Org"})
        self.assertEqual(code, 0)
        self.assertTrue(all(r.header("X-Org") == "t-env" for r in stack.all_requests))


class ReadOnlyTests(unittest.TestCase):
    def test_only_read_requests_are_sent_and_the_rest_is_counted_as_skipped(self):
        stack = Stack(self)
        report = stack.ws.dir / "results" / "smoke" / "report.json"     # folders are created
        code, out, _ = stack.run("--read-only", "--json", str(report), environ=STATIC)
        self.assertEqual(code, 0, out)                 # skips do not affect the exit code
        self.assertEqual(stack.token.requests, [])     # no user was registered
        self.assertTrue(stack.items.requests)
        self.assertEqual({r.method for r in stack.all_requests}, {"GET"})

        data = json.loads(report.read_text(encoding="utf-8"))
        # per service: POST, PUT, DELETE skipped as writes + GET /{id} without existing data
        self.assertEqual(data["skipped"], 8)
        self.assertEqual(data["failed"], 0)
        self.assertTrue(data["readOnly"])
        reasons = {s["reason"] for s in data["skips"]}
        self.assertIn("read-only run", reasons)
        self.assertTrue(any("no existing data" in reason for reason in reasons))
        self.assertIn("8 skipped", out)
        self.assertIn("[SKIP", out.replace("\033[33m", ""))

    def test_existing_data_is_used_to_address_detail_endpoints(self):
        stack = Stack(self)
        created = common.http_request(
            "POST", stack.items.url + "/api/v1/items", {"name": "existing"},
            headers={"Authorization": "Bearer setup"})
        self.assertEqual(created.status, 201)
        stack.items.requests.clear()

        code, out, _ = stack.run("--read-only", "--service", "items", environ=STATIC)
        self.assertEqual(code, 0, out)
        item_id = created.body["id"]
        self.assertIn(f"GET /api/v1/items/{item_id}", [str(r) for r in stack.items.requests])
        self.assertEqual({r.method for r in stack.items.requests}, {"GET"})

    def test_read_only_refuses_the_session_token_flow(self):
        stack = Stack(self)
        code, out, err = stack.run("--read-only")
        self.assertEqual(code, 2)
        self.assertIn("--read-only cannot be combined with authentication mode SessionToken", err)
        self.assertIn("StaticToken", err)
        self.assertEqual(stack.all_requests, [])

    def test_read_only_runs_anonymously_when_nothing_needs_a_token(self):
        open_spec = items_spec("notes", prefix="")
        open_spec["security"] = []                      # nothing in this contract is protected
        stack = Stack(self)
        stack.ws.contract("notes.json", open_spec)
        open_notes = MockService(self, open_spec)
        code, out, _ = stack.run("--read-only", "--service", "notes",
                                 environ={"TEST_Services__NoteService__BaseUrl": open_notes.url})
        self.assertEqual(code, 0, out)
        self.assertEqual(stack.token.requests, [])
        self.assertTrue(open_notes.requests)
        self.assertTrue(all(r.header("authorization") is None for r in open_notes.requests))

    def test_list_marks_what_a_read_only_run_skips(self):
        stack = Stack(self)
        _, out, _ = stack.run("--list", "--read-only", "--service", "items")
        post = next(line for line in out.splitlines() if line.strip().startswith("POST"))
        get = next(line for line in out.splitlines() if line.strip().startswith("GET"))
        self.assertIn("skipped: read-only run", post)
        self.assertNotIn("skipped", get)


class AuthenticationModeTests(unittest.TestCase):
    def test_static_token_is_sent_and_never_printed(self):
        stack = Stack(self)
        echo = StubServer(self, lambda request: (
            500, {"error": f"rejected {request.header('authorization')}"}))
        report = stack.ws.dir / "report.json"
        env = {**STATIC, "TEST_Services__NoteService__BaseUrl": echo.url}
        code, out, err = stack.run("--json", str(report), environ=env)
        self.assertEqual(code, 1)

        sent = [r.header("authorization") for r in stack.items.requests if r.header("authorization")]
        self.assertTrue(sent and set(sent) == {"Bearer tok-secret-123456"})
        self.assertEqual(stack.token.requests, [])          # no registration in this mode

        everything = out + err + report.read_text(encoding="utf-8")
        self.assertNotIn("tok-secret-123456", everything)
        self.assertIn("rejected Bearer ***", out)
        self.assertIn("authentication: StaticToken (header Authorization: Bearer ***)", out)
        self.assertEqual(json.loads(report.read_text(encoding="utf-8"))["authentication"], "StaticToken")

    def test_static_token_with_custom_header_and_scheme(self):
        auth = common.AuthSettings(mode="StaticToken", header_name="X-Auth", scheme="Token")
        stack = Stack(self, auth=auth)
        env = {**STATIC, "TEST_Authentication__HeaderName": "X-Auth",
               "TEST_Authentication__Scheme": "Token"}
        code, out, _ = stack.run(environ=env)
        self.assertEqual(code, 0, out)
        sent = {r.header("x-auth") for r in stack.items.requests if r.header("x-auth")}
        self.assertEqual(sent, {"Token tok-secret-123456"})

    def test_static_token_without_the_variable_is_exit_code_2(self):
        code, _, err = Stack(self).run(environ={"TEST_Authentication__Mode": "statictoken"})
        self.assertEqual(code, 2)
        self.assertIn("TEST_Authentication__Token", err)

    def test_api_key_mode(self):
        stack = Stack(self, auth=common.AuthSettings(mode="ApiKey", header_name="X-Api-Key"),
                      auth_config={"mode": "ApiKey"})
        code, out, err = stack.run(environ={"TEST_Authentication__ApiKey": "key-987654321"})
        self.assertEqual(code, 0, out)
        sent = {r.header("x-api-key") for r in stack.items.requests if r.header("x-api-key")}
        self.assertEqual(sent, {"key-987654321"})
        self.assertNotIn("key-987654321", out + err)
        self.assertIn("ApiKey (header X-Api-Key: ***)", out)

    def test_oauth2_client_credentials(self):
        idp = StubServer(self, lambda request: (200, {"access_token": "oauth-token-abcdef",
                                                      "expires_in": 300}))
        stack = Stack(self, tenant={"value": "acme"})
        env = {
            "TEST_Authentication__Mode": "OAuth2ClientCredentials",
            "TEST_Authentication__OAuth2__TokenUrl": idp.url + "/connect/token",
            "TEST_Authentication__OAuth2__ClientId": "api-tests",
            "TEST_Authentication__OAuth2__ClientSecret": "client-secret-xyz",
            "TEST_Authentication__OAuth2__Scope": "read write",
            "TEST_Authentication__OAuth2__Audience": "api",
            "TEST_Authentication__OAuth2__Headers__X-Realm": "partners",
        }
        code, out, err = stack.run(environ=env)
        self.assertEqual(code, 0, out)

        self.assertEqual(len(idp.requests), 1)
        token_request = idp.requests[0]
        self.assertEqual((token_request.method, token_request.path), ("POST", "/connect/token"))
        self.assertEqual(token_request.header("content-type"), "application/x-www-form-urlencoded")
        self.assertEqual(token_request.header("x-tenant-id"), "acme")
        self.assertEqual(token_request.header("x-realm"), "partners")
        self.assertEqual(dict(urllib.parse.parse_qsl(token_request.body)), {
            "grant_type": "client_credentials", "client_id": "api-tests",
            "client_secret": "client-secret-xyz", "scope": "read write", "audience": "api"})

        sent = {r.header("authorization") for r in stack.items.requests if r.header("authorization")}
        self.assertEqual(sent, {"Bearer oauth-token-abcdef"})
        self.assertEqual(stack.token.requests, [])
        self.assertNotIn("client-secret-xyz", out + err)
        self.assertNotIn("oauth-token-abcdef", out + err)

    def test_oauth2_token_endpoint_from_a_catalog_service(self):
        idp = StubServer(self, lambda request: (200, {"access_token": "oauth-token-abcdef"}))
        stack = Stack(self, auth_config={"mode": "oauth2clientcredentials",
                                         "service": "TokenService", "tokenPath": "/oauth/token"})
        env = {"TEST_Services__TokenService__BaseUrl": idp.url,
               "TEST_Authentication__OAuth2__ClientId": "api-tests",
               "TEST_Authentication__OAuth2__ClientSecret": "client-secret-xyz"}
        code, out, _ = stack.run("--service", "items", environ=env)
        self.assertEqual(code, 0, out)
        self.assertEqual([str(r) for r in idp.requests], ["POST /oauth/token"])

    def test_oauth2_failure_is_reported_without_the_secret(self):
        idp = StubServer(self, lambda request: (401, {"error": "invalid_client",
                                                      "echo": request.body}))
        stack = Stack(self)
        env = {"TEST_Authentication__Mode": "OAuth2",
               "TEST_Authentication__OAuth2__TokenUrl": idp.url + "/token",
               "TEST_Authentication__OAuth2__ClientId": "api-tests",
               "TEST_Authentication__OAuth2__ClientSecret": "client-secret-xyz"}
        code, out, err = stack.run(environ=env)
        self.assertEqual(code, 1)
        self.assertIn("HTTP 401", out)
        self.assertNotIn("client-secret-xyz", out + err)
        self.assertEqual(stack.items.requests, [])

        env.pop("TEST_Authentication__OAuth2__ClientSecret")
        code, _, err = stack.run(environ=env)
        self.assertEqual(code, 2)
        self.assertIn("TEST_Authentication__OAuth2__ClientSecret", err)

    def test_mode_none_sends_no_credential(self):
        stack = Stack(self)
        code, out, _ = stack.run("--service", "items", environ={"TEST_Authentication__Mode": "None"})
        self.assertEqual(code, 1)            # the protected operations answer 401
        self.assertEqual(stack.token.requests, [])
        self.assertTrue(all(r.header("authorization") is None for r in stack.items.requests))

    def test_configuration_errors(self):
        code, _, err = Stack(self).run(environ={"TEST_Authentication__Mode": "Kerberos"})
        self.assertEqual(code, 2)
        self.assertIn("unknown authentication mode 'Kerberos'", err)

        code, _, err = Stack(self, auth_config={"mode": "StaticToken", "token": "in-a-file"}).run()
        self.assertEqual(code, 2)
        self.assertIn("must not be stored in a file", err)
        self.assertNotIn("in-a-file", err)

    def test_profile_can_select_the_mode(self):
        stack = Stack(self)
        stack.ws.profile("keyed", {"Authentication": {"Mode": "StaticToken", "Scheme": "Token"}})
        ctx = stack.ws.context({"TEST_Authentication__Token": "tok-secret-123456"}, profile="keyed")
        settings = common.resolve_auth_settings(ctx)
        self.assertEqual((settings.mode, settings.scheme), ("StaticToken", "Token"))
        ctx = stack.ws.context({"TEST_Authentication__Mode": "None"}, profile="keyed")
        self.assertEqual(common.resolve_auth_settings(ctx).mode, "None")


if __name__ == "__main__":
    unittest.main()
