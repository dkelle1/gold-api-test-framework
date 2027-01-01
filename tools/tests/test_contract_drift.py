"""Contract drift: classification of differences and the command-line behaviour."""

from __future__ import annotations

import copy
import json
import unittest

from support import StubServer, Workspace, items_spec, run_tool

import contract_drift
from contract_drift import BREAKING, NON_BREAKING, compare_specs


def order_spec() -> dict:
    """A contract with nested objects, arrays, enums, parameters and a secured operation."""
    return {
        "openapi": "3.0.1",
        "info": {"title": "orders", "version": "1"},
        "paths": {
            "/orders": {
                "get": {
                    "description": "List orders",
                    "parameters": [{"name": "state", "in": "query",
                                    "schema": {"type": "string", "enum": ["open", "closed"]}}],
                    "responses": {
                        "200": {"description": "ok", "content": {"application/json": {
                            "schema": {"type": "array",
                                       "items": {"$ref": "#/components/schemas/Order"}}}}},
                        "401": {"description": "unauthorized"}},
                    "security": [{"bearer": []}],
                },
                "post": {
                    "requestBody": {"required": True, "content": {"application/json": {
                        "schema": {"$ref": "#/components/schemas/NewOrder"}}}},
                    "responses": {"201": {"description": "created", "content": {"application/json": {
                        "schema": {"$ref": "#/components/schemas/Order"}}}}},
                },
            },
            "/orders/{id}": {
                "get": {
                    "parameters": [{"name": "id", "in": "path", "required": True,
                                    "schema": {"type": "integer"}}],
                    "responses": {"200": {"description": "ok", "content": {"application/json": {
                        "schema": {"$ref": "#/components/schemas/Order"}}}},
                                  "404": {"description": "missing"}},
                },
            },
        },
        "components": {"schemas": {
            "Order": {"type": "object", "required": ["id"], "properties": {
                "id": {"type": "integer"},
                "state": {"type": "string", "enum": ["open", "closed"]},
                "buyer": {"$ref": "#/components/schemas/Buyer"},
                "lines": {"type": "array", "items": {"$ref": "#/components/schemas/Line"}},
            }},
            "Buyer": {"type": "object", "properties": {
                "name": {"type": "string"}, "email": {"type": "string"}}},
            "Line": {"type": "object", "properties": {
                "sku": {"type": "string"}, "count": {"type": "integer"}}},
            "NewOrder": {"type": "object", "required": ["buyer"], "properties": {
                "buyer": {"$ref": "#/components/schemas/Buyer"},
                "priority": {"type": "string", "enum": ["low", "high"]},
                "note": {"type": "string"},
            }},
        }},
    }


class ClassificationTests(unittest.TestCase):
    def diff(self, mutate) -> list:
        live = order_spec()
        mutate(live)
        return compare_specs(order_spec(), live)

    def assert_single(self, findings, severity: str, kind: str, operation: str, detail: str = ""):
        self.assertEqual(len(findings), 1, [f.text() for f in findings])
        finding = findings[0]
        self.assertEqual((finding.severity, finding.kind, finding.operation),
                         (severity, kind, operation))
        if detail:
            self.assertIn(detail, finding.detail)

    def test_identical_documents_have_no_findings(self):
        self.assertEqual(compare_specs(order_spec(), order_spec()), [])

    def test_description_only_changes_are_ignored(self):
        def mutate(live):
            live["info"]["description"] = "reworded"
            live["paths"]["/orders"]["get"]["description"] = "All orders"
            live["paths"]["/orders"]["get"]["summary"] = "new"
            live["paths"]["/orders"]["get"]["operationId"] = "listOrders"
            live["paths"]["/orders"]["get"]["responses"]["200"]["description"] = "fine"
            live["components"]["schemas"]["Buyer"]["description"] = "who buys"
            live["components"]["schemas"]["Buyer"]["properties"]["name"]["example"] = "Ann"
        self.assertEqual(self.diff(mutate), [])

    # ── breaking ──
    def test_operation_removed_is_breaking(self):
        findings = self.diff(lambda live: live["paths"].pop("/orders/{id}"))
        self.assert_single(findings, BREAKING, "operation removed", "GET /orders/{id}")

    def test_response_status_removed_is_breaking(self):
        findings = self.diff(lambda live: live["paths"]["/orders/{id}"]["get"]["responses"].pop("404"))
        self.assert_single(findings, BREAKING, "response status removed", "GET /orders/{id}", "404")

    def test_response_property_removed_is_breaking(self):
        findings = self.diff(lambda live: live["components"]["schemas"]["Line"]["properties"].pop("sku"))
        self.assertEqual({(f.severity, f.kind) for f in findings},
                         {(BREAKING, "response property removed")})
        self.assertEqual(sorted(f.operation for f in findings),
                         ["GET /orders", "GET /orders/{id}", "POST /orders"])
        self.assertIn("response 200: [].lines[].sku",
                      next(f.detail for f in findings if f.operation == "GET /orders"))

    def test_removed_object_is_reported_once_not_per_child(self):
        def mutate(live):
            live["components"]["schemas"]["Order"]["properties"].pop("buyer")
        findings = [f for f in self.diff(mutate) if f.operation == "GET /orders/{id}"]
        self.assertEqual([f.detail for f in findings], ["response 200: buyer"])

    def test_response_property_type_changed_is_breaking(self):
        def mutate(live):
            live["components"]["schemas"]["Order"]["properties"]["id"] = {"type": "string"}
        findings = [f for f in self.diff(mutate) if f.operation == "GET /orders/{id}"]
        self.assert_single(findings, BREAKING, "response property type changed",
                           "GET /orders/{id}", "id (integer -> string)")

    def test_new_required_request_property_is_breaking(self):
        def mutate(live):
            schema = live["components"]["schemas"]["NewOrder"]
            schema["properties"]["channel"] = {"type": "string"}
            schema["required"].append("channel")
        self.assert_single(self.diff(mutate), BREAKING, "new required request property",
                           "POST /orders", "request body: channel")

    def test_existing_request_property_becoming_required_is_breaking(self):
        findings = self.diff(
            lambda live: live["components"]["schemas"]["NewOrder"]["required"].append("note"))
        self.assert_single(findings, BREAKING, "request property became required", "POST /orders")

    def test_request_property_removed_is_breaking(self):
        findings = self.diff(
            lambda live: live["components"]["schemas"]["NewOrder"]["properties"].pop("note"))
        self.assert_single(findings, BREAKING, "request property removed", "POST /orders",
                           "request body: note")

    def test_new_required_parameter_is_breaking(self):
        def mutate(live):
            live["paths"]["/orders"]["get"]["parameters"].append(
                {"name": "tenant", "in": "query", "required": True, "schema": {"type": "string"}})
        self.assert_single(self.diff(mutate), BREAKING, "new required request parameter",
                           "GET /orders", "query parameter 'tenant'")

    def test_request_parameter_removed_is_breaking(self):
        findings = self.diff(lambda live: live["paths"]["/orders"]["get"].pop("parameters"))
        self.assert_single(findings, BREAKING, "request parameter removed", "GET /orders",
                           "query parameter 'state'")

    def test_response_enum_value_removed_is_breaking(self):
        def mutate(live):
            live["components"]["schemas"]["Order"]["properties"]["state"]["enum"] = ["open"]
        findings = [f for f in self.diff(mutate) if f.operation == "GET /orders/{id}"]
        self.assert_single(findings, BREAKING, "response enum value removed",
                           "GET /orders/{id}", '"closed"')

    def test_request_enum_restriction_is_breaking(self):
        def remove_value(live):
            live["components"]["schemas"]["NewOrder"]["properties"]["priority"]["enum"] = ["low"]
        self.assert_single(self.diff(remove_value), BREAKING, "request enum value removed",
                           "POST /orders", '"high"')

        def add_enum(live):
            live["components"]["schemas"]["NewOrder"]["properties"]["note"]["enum"] = ["a", "b"]
        self.assert_single(self.diff(add_enum), BREAKING, "request enum restriction added",
                           "POST /orders", "request body: note")

    def test_authentication_requirement_added_is_breaking(self):
        def mutate(live):
            live["paths"]["/orders"]["post"]["security"] = [{"bearer": []}]
        self.assert_single(self.diff(mutate), BREAKING, "authentication requirement added",
                           "POST /orders")

    def test_global_security_counts_as_added_authentication(self):
        findings = self.diff(lambda live: live.update(security=[{"bearer": []}]))
        self.assertEqual({(f.severity, f.kind) for f in findings},
                         {(BREAKING, "authentication requirement added")})
        self.assertEqual(sorted(f.operation for f in findings), ["GET /orders/{id}", "POST /orders"])

    def test_request_body_removed_is_breaking(self):
        findings = self.diff(lambda live: live["paths"]["/orders"]["post"].pop("requestBody"))
        self.assert_single(findings, BREAKING, "request body removed", "POST /orders")

    # ── non-breaking ──
    def test_operation_added_is_non_breaking(self):
        def mutate(live):
            live["paths"]["/orders/{id}"]["delete"] = {"responses": {"204": {"description": "gone"}}}
        self.assert_single(self.diff(mutate), NON_BREAKING, "operation added", "DELETE /orders/{id}")

    def test_optional_request_property_added_is_non_breaking(self):
        def mutate(live):
            live["components"]["schemas"]["NewOrder"]["properties"]["coupon"] = {"type": "string"}
        self.assert_single(self.diff(mutate), NON_BREAKING, "optional request property added",
                           "POST /orders", "request body: coupon")

    def test_response_property_added_is_non_breaking(self):
        def mutate(live):
            live["components"]["schemas"]["Buyer"]["properties"]["phone"] = {"type": "string"}
        findings = self.diff(mutate)
        self.assertEqual({f.severity for f in findings}, {NON_BREAKING})
        self.assertEqual({f.kind for f in findings},
                         {"response property added", "optional request property added"})

    def test_response_status_added_is_non_breaking(self):
        def mutate(live):
            live["paths"]["/orders"]["post"]["responses"]["409"] = {"description": "conflict"}
        self.assert_single(self.diff(mutate), NON_BREAKING, "response status added",
                           "POST /orders", "409")

    def test_optional_parameter_and_enum_value_added_are_non_breaking(self):
        def mutate(live):
            live["paths"]["/orders"]["get"]["parameters"].append(
                {"name": "page", "in": "query", "schema": {"type": "integer"}})
            live["components"]["schemas"]["NewOrder"]["properties"]["priority"]["enum"].append("urgent")
        findings = self.diff(mutate)
        self.assertEqual({f.severity for f in findings}, {NON_BREAKING})
        self.assertEqual({f.kind for f in findings},
                         {"optional request parameter added", "request enum value added"})

    def test_authentication_removed_and_relaxed_requirements_are_non_breaking(self):
        def mutate(live):
            live["paths"]["/orders"]["get"].pop("security")
            live["components"]["schemas"]["NewOrder"]["required"] = []
            live["components"]["schemas"]["Line"]["properties"]["sku"]["nullable"] = True
            live["components"]["schemas"]["Line"]["properties"]["count"]["format"] = "int64"
        findings = self.diff(mutate)
        self.assertEqual({f.severity for f in findings}, {NON_BREAKING})
        self.assertLessEqual(
            {"authentication requirement removed", "request property no longer required",
             "response property nullability changed", "response property format changed"},
            {f.kind for f in findings})

    # ── robustness ──
    def test_path_parameter_rename_and_path_casing_are_not_removals(self):
        def mutate(live):
            item = live["paths"].pop("/orders/{id}")
            item["get"]["parameters"][0]["name"] = "orderId"
            live["paths"]["/Orders/{orderId}"] = item
        self.assert_single(self.diff(mutate), NON_BREAKING, "path spelling changed",
                           "GET /orders/{id}")

    def test_recursive_schemas_do_not_loop(self):
        spec = {"openapi": "3.0.1", "paths": {"/tree": {"get": {"responses": {"200": {
            "description": "ok", "content": {"application/json": {
                "schema": {"$ref": "#/components/schemas/Node"}}}}}}}},
            "components": {"schemas": {"Node": {"type": "object", "properties": {
                "name": {"type": "string"},
                "parent": {"$ref": "#/components/schemas/Node"},
                "children": {"type": "array", "items": {"$ref": "#/components/schemas/Node"}}}}}}}
        self.assertEqual(compare_specs(spec, copy.deepcopy(spec)), [])
        live = copy.deepcopy(spec)
        live["components"]["schemas"]["Node"]["properties"].pop("name")
        findings = compare_specs(spec, live)
        self.assert_single(findings, BREAKING, "response property removed", "GET /tree",
                           "response 200: name")

    def test_openapi_31_nullable_union_equals_30_nullable(self):
        old = {"openapi": "3.0.1", "paths": {"/a": {"get": {"responses": {"200": {
            "description": "ok", "content": {"application/json": {"schema": {
                "type": "object", "properties": {"note": {"type": "string", "nullable": True}}}}}}}}}}}
        new = copy.deepcopy(old)
        new["openapi"] = "3.1.0"
        new["paths"]["/a"]["get"]["responses"]["200"]["content"]["application/json"]["schema"][
            "properties"]["note"] = {"type": ["string", "null"]}
        self.assertEqual(compare_specs(old, new), [])

    def test_findings_are_sorted_breaking_first_then_by_path_and_method(self):
        def mutate(live):
            live["paths"]["/orders"]["post"]["responses"]["409"] = {"description": "conflict"}
            live["paths"]["/orders/{id}"]["get"]["responses"].pop("404")
            live["paths"]["/orders"]["get"]["responses"].pop("401")
            live["paths"]["/audit"] = {"get": {"responses": {"200": {"description": "ok"}}}}
        findings = self.diff(mutate)
        self.assertEqual([(f.severity, f.operation) for f in findings], [
            (BREAKING, "GET /orders"), (BREAKING, "GET /orders/{id}"),
            (NON_BREAKING, "GET /audit"), (NON_BREAKING, "POST /orders")])
        shuffled = copy.deepcopy(order_spec())
        shuffled["paths"] = dict(reversed(list(shuffled["paths"].items())))
        mutate(shuffled)
        self.assertEqual(compare_specs(order_spec(), shuffled), findings)


class CommandLineTests(unittest.TestCase):
    def setUp(self):
        self.live_docs: dict[str, object] = {}
        self.stub = StubServer(self, self._respond)
        self.ws = Workspace(self)
        self.ws.contract("orders.json", order_spec())
        self.ws.contract("items.json", items_spec())
        self.ws.catalog({
            "OrderService": {"Key": "orders", "BaseUrl": self.stub.url + "/orders-svc",
                             "Contract": "orders.json", "Headers": {"X-Svc": "orders"}},
            "ItemService": {"Key": "items", "BaseUrl": self.stub.url + "/items-svc",
                            "Contract": "items.json", "SpecPath": "/openapi.json"},
        })
        self.ws.config(tenant={"value": "acme"})
        self.live_docs["/orders-svc/swagger/v1/swagger.json"] = order_spec()
        self.live_docs["/items-svc/openapi.json"] = items_spec()
        self.report = self.ws.dir / "out" / "reports" / "contract-drift.md"

    def _respond(self, request):
        document = self.live_docs.get(request.path)
        return (404, {"error": "no document"}) if document is None else (200, document)

    def run_drift(self, *argv: str, environ: dict | None = None):
        return run_tool(contract_drift, "--config", str(self.ws.config_path), *argv, environ=environ)

    def _break_orders(self) -> None:
        live = order_spec()
        live["paths"].pop("/orders/{id}")
        self.live_docs["/orders-svc/swagger/v1/swagger.json"] = live

    def _extend_orders(self) -> None:
        live = order_spec()
        live["paths"]["/orders"]["post"]["responses"]["409"] = {"description": "conflict"}
        self.live_docs["/orders-svc/swagger/v1/swagger.json"] = live

    def test_in_sync_is_exit_code_0_and_writes_the_report(self):
        code, out, err = self.run_drift()
        self.assertEqual((code, err), (0, ""), out)
        self.assertIn("OrderService: in sync", out)
        self.assertIn("ItemService: in sync", out)
        text = self.report.read_text(encoding="utf-8")
        self.assertIn("| OrderService | in sync | 0 | 0 |", text)
        # spec path (default and per service), tenant and per-service headers are used for the fetch
        self.assertEqual(sorted(r.path for r in self.stub.requests),
                         ["/items-svc/openapi.json", "/orders-svc/swagger/v1/swagger.json"])
        self.assertTrue(all(r.header("x-tenant-id") == "acme" for r in self.stub.requests))
        orders_request = next(r for r in self.stub.requests if r.path.startswith("/orders-svc"))
        self.assertEqual(orders_request.header("x-svc"), "orders")

    def test_fail_on_levels(self):
        self._extend_orders()                       # non-breaking drift only
        self.assertEqual(self.run_drift()[0], 0)
        self.assertEqual(self.run_drift("--fail-on", "any")[0], 1)
        self.assertEqual(self.run_drift("--fail-on", "none")[0], 0)

        self._break_orders()                        # breaking drift
        code, out, _ = self.run_drift()
        self.assertEqual(code, 1)
        self.assertIn("OrderService: 1 breaking, 0 non-breaking", out)
        self.assertIn("BREAKING  GET /orders/{id} - operation removed", out)
        self.assertEqual(self.run_drift("--fail-on", "any")[0], 1)
        self.assertEqual(self.run_drift("--fail-on", "none")[0], 0)

    def test_report_is_deterministic_and_lists_findings(self):
        self._break_orders()
        self.run_drift()
        first = self.report.read_text(encoding="utf-8")
        self.run_drift()
        self.assertEqual(self.report.read_text(encoding="utf-8"), first)
        self.assertIn("### Breaking (1)", first)
        self.assertIn("- `GET /orders/{id}` - operation removed", first)
        self.assertIn("Contract: `contracts/orders.json`", first)
        self.assertLess(first.index("## OrderService"), first.index("## ItemService"))   # catalog order

    def test_json_report(self):
        self._break_orders()
        target = self.ws.dir / "results" / "drift.json"                 # folders are created
        self.run_drift("--json", str(target))
        data = json.loads(target.read_text(encoding="utf-8"))
        self.assertEqual((data["breaking"], data["nonBreaking"], data["failOn"]), (1, 0, "breaking"))
        orders = data["services"][0]
        self.assertEqual((orders["service"], orders["status"], orders["breaking"]),
                         ("OrderService", "compared", 1))
        self.assertEqual(orders["findings"], [{"severity": "breaking", "operation": "GET /orders/{id}",
                                               "kind": "operation removed", "detail": ""}])

    def test_save_live_writes_copies_and_leaves_the_contract_alone(self):
        self._break_orders()
        contract = self.ws.dir / "contracts" / "orders.json"
        before = contract.read_bytes()
        target = self.ws.dir / "live"
        self.run_drift("--save-live", str(target))
        saved = json.loads((target / "orders.live.json").read_text(encoding="utf-8"))
        self.assertNotIn("/orders/{id}", saved["paths"])
        self.assertTrue((target / "items.live.json").is_file())
        self.assertEqual(contract.read_bytes(), before)
        # even pointing --save-live at the contracts directory cannot overwrite a contract
        self.run_drift("--save-live", str(contract.parent))
        self.assertEqual(contract.read_bytes(), before)

    def test_unreachable_service_is_exit_code_2_unless_allowed(self):
        self.live_docs.pop("/items-svc/openapi.json")          # the stub answers 404
        code, out, err = self.run_drift()
        self.assertEqual(code, 2)
        self.assertIn("ItemService: live document not available - HTTP 404", out)
        self.assertIn("could not be fetched", err)
        self.assertIn("| ItemService | unreachable: HTTP 404", self.report.read_text(encoding="utf-8"))

        code, out, err = self.run_drift("--allow-unreachable")
        self.assertEqual((code, err), (0, ""))

        down = {"TEST_Services__ItemService__BaseUrl": "http://127.0.0.1:9"}
        code, out, _ = self.run_drift(environ=down)
        self.assertEqual(code, 2)
        self.assertIn("unreachable", out)

    def test_live_document_that_is_not_json_is_a_fetch_error(self):
        self.live_docs["/items-svc/openapi.json"] = "openapi: 3.0.1\npaths: {}\n"
        code, out, _ = self.run_drift()
        self.assertEqual(code, 2)
        self.assertIn("is not JSON", out)

    def test_profile_and_service_selection(self):
        self._break_orders()
        self.ws.profile("items-only", {"Profile": {"Services": ["ItemService"]}})
        code, out, _ = self.run_drift("--profile", "items-only")
        self.assertEqual(code, 0)                              # the broken service is not part of the run
        self.assertIn("OrderService: skipped - not part of customer profile 'items-only'", out)
        self.assertEqual([r.path for r in self.stub.requests], ["/items-svc/openapi.json"])
        self.assertIn("| OrderService | skipped: not part of customer profile 'items-only' |",
                      self.report.read_text(encoding="utf-8"))

        self.stub.requests.clear()
        code, _, _ = self.run_drift("--service", "items", "--service", "orders")
        self.assertEqual(code, 1)
        self.assertEqual(len(self.stub.requests), 2)
        self.assertEqual(self.run_drift("--service", "items")[0], 0)

    def test_version_selects_the_committed_contract(self):
        v2 = order_spec()
        v2["paths"].pop("/orders/{id}")
        self.ws.contract("orders-v2.json", v2)
        self.ws.catalog({"OrderService": {
            "Key": "orders", "BaseUrl": self.stub.url + "/orders-svc", "Contract": "orders.json",
            "Contracts": {"2.0": "orders-v2.json"}}})
        self._break_orders()                                    # live == the v2 contract
        self.assertEqual(self.run_drift()[0], 1)
        code, out, _ = self.run_drift(environ={"TEST_Services__OrderService__Version": "2.0"})
        self.assertEqual(code, 0, out)
        self.assertIn("OrderService v2.0: in sync", out)


if __name__ == "__main__":
    unittest.main()
