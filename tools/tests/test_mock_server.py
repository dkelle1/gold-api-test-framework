"""Mock server: port planning (profile, env overrides, duplicate host:port) and a real run."""

from __future__ import annotations

import socket
import unittest
from unittest import mock

from support import Workspace, run_tool

import mock_server
import openapi_common as common
import smoke_runner


def free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


def is_listening(port: int) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        probe.settimeout(1)
        return probe.connect_ex(("127.0.0.1", port)) == 0


def override(name: str, port: int) -> dict[str, str]:
    return {f"TEST_Services__{name}__BaseUrl": f"http://localhost:{port}"}


class PlanBindingsTests(unittest.TestCase):
    def test_one_port_per_service_from_the_base_urls(self):
        ctx = Workspace(self).standard().context()
        bindings = mock_server.plan_bindings(ctx.enabled_services())
        self.assertEqual([(b.service.name, b.port, b.prefix) for b in bindings],
                         [("TokenService", 7001, ""), ("ItemService", 7002, ""),
                          ("NoteService", 7003, "")])

    def test_environment_override_moves_a_mock(self):
        ctx = Workspace(self).standard().context(override("ItemService", 7999))
        ports = {b.service.name: b.port for b in mock_server.plan_bindings(ctx.enabled_services())}
        self.assertEqual(ports, {"TokenService": 7001, "ItemService": 7999, "NoteService": 7003})

    def test_base_url_path_becomes_the_route_prefix(self):
        ctx = Workspace(self).standard(items_url="http://localhost:7002/gateway/items/").context()
        binding = mock_server.plan_bindings(ctx.enabled_services())[1]
        self.assertEqual((binding.port, binding.prefix), (7002, "/gateway/items"))
        pattern = mock_server.path_regex("/api/v1/items/{id}", binding.prefix)
        self.assertTrue(pattern.match("/gateway/items/api/v1/items/7"))
        self.assertFalse(pattern.match("/api/v1/items/7"))

    def test_two_services_on_the_same_host_and_port_are_rejected(self):
        ws = Workspace(self).standard(items_url="http://localhost:7002",
                                      notes_url="http://localhost:7002")
        with self.assertRaises(common.ToolError) as raised:
            mock_server.plan_bindings(ws.context().enabled_services())
        message = str(raised.exception)
        self.assertIn("ItemService and NoteService both resolve to localhost:7002", message)
        self.assertIn("TEST_Services__NoteService__BaseUrl", message)

    def test_localhost_and_loopback_ip_with_the_same_port_collide(self):
        ws = Workspace(self).standard(items_url="http://localhost:7002",
                                      notes_url="http://127.0.0.1:7002/notes")
        with self.assertRaises(common.ToolError):
            mock_server.plan_bindings(ws.context().enabled_services())

    def test_duplicate_port_exits_2_from_the_command_line(self):
        ws = Workspace(self).standard()
        code, out, err = run_tool(mock_server, "--config", str(ws.config_path),
                                  environ=override("NoteService", 7002))
        self.assertEqual(code, 2)
        self.assertIn("both resolve to localhost:7002", err)
        self.assertNotIn("listening", out)             # nothing was started

    def test_duplicate_is_resolved_by_an_environment_override(self):
        ws = Workspace(self).standard(items_url="http://localhost:7002",
                                      notes_url="http://localhost:7002")
        ctx = ws.context(override("NoteService", 7010))
        self.assertEqual([b.port for b in mock_server.plan_bindings(ctx.enabled_services())],
                         [7001, 7002, 7010])

    def test_services_outside_the_profile_need_no_port(self):
        ws = Workspace(self).standard(items_url="http://localhost:7002",
                                      notes_url="http://localhost:7002")
        ws.profile("small", {"Profile": {"Services": ["TokenService", "ItemService"]}})
        ctx = ws.context({"TEST_PROFILE": "small"})
        self.assertEqual([b.service.name for b in mock_server.plan_bindings(ctx.enabled_services())],
                         ["TokenService", "ItemService"])

    def test_remote_base_url_is_rejected(self):
        ws = Workspace(self).standard()
        ws.profile("acme", {"Profile": {"BaseUrlTemplate": "https://{key}.acme.example.com"}})
        code, _, err = run_tool(mock_server, "--config", str(ws.config_path), "--profile", "acme")
        self.assertEqual(code, 2)
        self.assertIn("is not a local address", err)
        self.assertIn("TEST_Services__TokenService__BaseUrl", err)

    def test_nothing_to_mock_is_an_error(self):
        ws = Workspace(self).standard()
        code, out, err = run_tool(mock_server, "--config", str(ws.config_path), "--service", "notes",
                                  environ={"TEST_Services__NoteService__Enabled": "false"})
        self.assertEqual(code, 2)
        self.assertIn("NoteService skipped: disabled", out)
        self.assertIn("no service to mock", err)


class RunningMockTests(unittest.TestCase):
    def test_port_in_use_exits_2_and_releases_what_was_started(self):
        ws = Workspace(self).standard()
        token_port, busy_port = free_port(), free_port()
        blocker = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.addCleanup(blocker.close)
        blocker.bind(("127.0.0.1", busy_port))
        blocker.listen(1)

        environ = {**override("TokenService", token_port), **override("ItemService", busy_port),
                   **override("NoteService", free_port())}
        code, _, err = run_tool(mock_server, "--config", str(ws.config_path), environ=environ)
        self.assertEqual(code, 2)
        self.assertIn(f"cannot listen on 127.0.0.1:{busy_port} for ItemService", err)
        self.assertFalse(is_listening(token_port))

    def test_mock_serves_the_profile_and_the_smoke_runner_passes_against_it(self):
        ws = Workspace(self).standard()
        ws.profile("small", {"Profile": {"Services": ["TokenService", "ItemService"]},
                             "Tenant": {"Value": "acme"}})
        ports = {name: free_port() for name in ("TokenService", "ItemService", "NoteService")}
        environ = {"TEST_PROFILE": "small"}
        for name, port in ports.items():
            environ.update(override(name, port))
        seen: dict = {}

        def while_the_mock_runs() -> None:
            seen["listening"] = {name: is_listening(port) for name, port in ports.items()}
            seen["smoke"] = run_tool(smoke_runner, "--config", str(ws.config_path), environ=environ)
            public = common.http_request(
                "GET", f"http://localhost:{ports['ItemService']}/api/v1/items/public")
            protected = common.http_request(
                "GET", f"http://localhost:{ports['ItemService']}/api/v1/items")
            seen["statuses"] = (public.status, protected.status)
            raise KeyboardInterrupt

        with mock.patch.object(mock_server, "wait_for_interrupt", while_the_mock_runs):
            code, out, err = run_tool(mock_server, "--config", str(ws.config_path), environ=environ)

        self.assertEqual((code, err), (0, ""), out)
        self.assertIn("NoteService skipped: not part of customer profile 'small'", out)
        self.assertIn("[mock] ready - 2 service(s) listening", out)   # the line scripts wait for
        self.assertEqual(seen["listening"],
                         {"TokenService": True, "ItemService": True, "NoteService": False})
        smoke_code, smoke_out, smoke_err = seen["smoke"]
        self.assertEqual((smoke_code, smoke_err), (0, ""), smoke_out)
        self.assertIn("0 failed", smoke_out)
        self.assertEqual(seen["statuses"], (200, 401))      # security: [] vs. protected
        self.assertFalse(is_listening(ports["ItemService"]))  # stopped on Ctrl+C


if __name__ == "__main__":
    unittest.main()
