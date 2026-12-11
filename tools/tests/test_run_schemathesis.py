"""Schemathesis wrapper: service selection, headers and credentials of the command line.
Schemathesis itself is not needed - the tests stop at the subprocess call."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

from support import Workspace, items_spec, run_tool

import run_schemathesis

SECRET = "tok-secret-123456"
STATIC = {"TEST_Authentication__Mode": "StaticToken", "TEST_Authentication__Token": SECRET}


def headers_of(command: list[str]) -> list[str]:
    return [command[i + 1] for i, arg in enumerate(command) if arg == "--header"]


class BuildCommandTests(unittest.TestCase):
    def test_command_carries_contract_base_url_headers_and_credential(self):
        ws = Workspace(self).standard(tenant={"value": "acme"}, defaultHeaders={"X-Api-Version": "2"})
        ws.catalog({"ItemService": {"BaseUrl": "http://localhost:7002", "Contract": "items.json",
                                    "Headers": {"X-Channel": "fuzz"}}})
        ctx = ws.context()
        service = ctx.find_service("ItemService")
        command = run_schemathesis.build_command(
            ["st"], ctx, service, Path("report.xml"), ("Authorization", "Bearer abc"),
            checks="all", max_examples=7, extra=["--workers", "2"])

        self.assertEqual(command[:4], ["st", "run", str(service.contract_path), "--base-url"])
        self.assertEqual(command[4], "http://localhost:7002")
        self.assertIn("--hypothesis-max-examples", command)
        self.assertEqual(command[command.index("--hypothesis-max-examples") + 1], "7")
        self.assertEqual(sorted(headers_of(command)),
                         ["Authorization: Bearer abc", "X-Api-Version: 2", "X-Channel: fuzz",
                          "X-Tenant-Id: acme"])
        self.assertEqual(command[-2:], ["--workers", "2"])

    def test_no_tenant_header_for_services_that_opt_out(self):
        ws = Workspace(self).standard(tenant={"value": "acme"})
        ws.catalog({"ItemService": {"BaseUrl": "http://localhost:7002", "Contract": "items.json",
                                    "SendTenantHeader": False}})
        ctx = ws.context()
        command = run_schemathesis.build_command(
            ["st"], ctx, ctx.find_service("ItemService"), Path("report.xml"), None, "all", 5, [])
        self.assertEqual(headers_of(command), [])


class CommandLineTests(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self).standard()
        self.commands: list[list[str]] = []

    def run_wrapper(self, *argv: str, environ: dict | None = None, exit_codes: dict | None = None):
        def fake_call(command):
            self.commands.append(command)
            return next((code for key, code in (exit_codes or {}).items()
                         if any(key in arg for arg in command)), 0)

        with mock.patch.object(run_schemathesis, "find_cli", lambda: [sys.executable, "-m", "st"]), \
                mock.patch.object(run_schemathesis.subprocess, "call", fake_call):
            return run_tool(run_schemathesis, "--config", str(self.ws.config_path), *argv,
                            environ=environ)

    def base_urls(self) -> list[str]:
        return [command[command.index("--base-url") + 1] for command in self.commands]

    def test_missing_schemathesis_exits_2(self):
        with mock.patch.object(run_schemathesis, "find_cli", lambda: None):
            code, _, err = run_tool(run_schemathesis, "--config", str(self.ws.config_path),
                                    environ=STATIC)
        self.assertEqual(code, 2)
        self.assertIn("schemathesis is not installed", err)

    def test_every_enabled_service_is_fuzzed_with_tenant_and_credential(self):
        environ = {**STATIC, "TEST_Tenant__Value": "acme"}
        code, out, err = self.run_wrapper("--max-examples", "3", environ=environ)
        self.assertEqual((code, err), (0, ""), out)
        self.assertEqual(self.base_urls(), ["http://localhost:7001", "http://localhost:7002",
                                            "http://localhost:7003"])
        token_cmd, items_cmd, _ = self.commands
        # the credential only goes to services whose contract protects something
        self.assertEqual(headers_of(token_cmd), ["X-Tenant-Id: acme"])
        self.assertEqual(sorted(headers_of(items_cmd)),
                         [f"Authorization: Bearer {SECRET}", "X-Tenant-Id: acme"])
        self.assertNotIn(SECRET, out)                       # never printed
        self.assertIn("authentication: StaticToken", out)
        reports = self.ws.dir / "out" / "reports" / "schemathesis"
        self.assertEqual(items_cmd[items_cmd.index("--junit-xml") + 1],
                         str(reports / "items-schemathesis.xml"))
        self.assertTrue(reports.is_dir())

    def test_profile_and_repeated_service_flag_select_the_services(self):
        self.ws.profile("small", {"Profile": {"Services": ["TokenService", "ItemService"]}})
        code, out, _ = self.run_wrapper("--profile", "small", environ=STATIC)
        self.assertEqual(code, 0)
        self.assertEqual(self.base_urls(), ["http://localhost:7001", "http://localhost:7002"])
        self.assertIn("NoteService skipped: not part of customer profile 'small'", out)

        self.commands.clear()
        code, _, _ = self.run_wrapper("--service", "notes", "--service", "items", environ=STATIC)
        self.assertEqual(code, 0)
        self.assertEqual(self.base_urls(), ["http://localhost:7002", "http://localhost:7003"])

    def test_api_key_mode_and_no_authentication(self):
        environ = {"TEST_Authentication__Mode": "ApiKey", "TEST_Authentication__ApiKey": SECRET}
        code, out, _ = self.run_wrapper("--service", "items", environ=environ)
        self.assertEqual(code, 0)
        self.assertEqual(headers_of(self.commands[0]), [f"X-Api-Key: {SECRET}"])
        self.assertNotIn(SECRET, out)

        self.commands.clear()
        code, _, _ = self.run_wrapper("--service", "items",
                                      environ={"TEST_Authentication__Mode": "None"})
        self.assertEqual(code, 0)
        self.assertEqual(headers_of(self.commands[0]), [])

    def test_authentication_problems_stop_the_run_before_fuzzing(self):
        code, _, err = self.run_wrapper(environ={"TEST_Authentication__Mode": "StaticToken"})
        self.assertEqual(code, 2)                           # the token is missing: configuration
        self.assertIn("TEST_Authentication__Token", err)
        self.assertEqual(self.commands, [])

        # SessionToken against a token issuer that is down
        code, _, err = self.run_wrapper(
            environ={"TEST_Services__TokenService__BaseUrl": "http://127.0.0.1:9"})
        self.assertEqual(code, 1)
        self.assertIn("cannot authenticate", err)
        self.assertEqual(self.commands, [])

    def test_findings_of_one_service_give_exit_code_1(self):
        code, out, _ = self.run_wrapper(environ=STATIC, exit_codes={"items.json": 1})
        self.assertEqual(code, 1)
        self.assertEqual(len(self.commands), 3)             # the other services still run

    def test_yaml_contract_is_a_configuration_error(self):
        self.ws.write("contracts/items.yaml", "openapi: 3.1.0\n")
        self.ws.catalog({"ItemService": {"BaseUrl": "http://localhost:7002", "Contract": "items.yaml"}})
        code, _, err = self.run_wrapper(environ=STATIC)
        self.assertEqual(code, 2)
        self.assertIn("normalize", err)
        self.assertEqual(self.commands, [])

    def test_anonymous_contract_needs_no_credential(self):
        spec = items_spec("items")
        del spec["security"]
        self.ws.contract("items.json", spec)
        code, out, _ = self.run_wrapper("--service", "items",
                                        environ={"TEST_Authentication__Mode": "StaticToken"})
        self.assertEqual(code, 0)                           # no token configured, none needed
        self.assertEqual(headers_of(self.commands[0]), [])


if __name__ == "__main__":
    unittest.main()
