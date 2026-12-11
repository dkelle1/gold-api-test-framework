"""Spec parsing: security, OpenAPI 3.1, YAML contracts, example values, resources, masking."""

from __future__ import annotations

import copy
import unittest

from support import Workspace, items_spec, run_tool

import openapi_common as common
import smoke_runner
from openapi_common import ExampleHints, SecretMasker, ToolError


def _spec(paths: dict, **extra) -> dict:
    return {"openapi": "3.0.1", "info": {"title": "t", "version": "1"}, "paths": paths, **extra}


def _op(**extra) -> dict:
    return {"responses": {"200": {"description": "ok"}}, **extra}


class SecurityTests(unittest.TestCase):
    def test_explicit_empty_security_means_anonymous(self):
        spec = _spec({
            "/inherits": {"get": _op()},
            "/anonymous": {"get": _op(security=[])},
            "/optional": {"get": _op(security=[{}, {"bearer": []}])},
            "/own": {"get": _op(security=[{"apiKey": []}])},
        }, security=[{"bearer": []}])
        auth = {e.path: e.requires_auth for e in common.extract_endpoints(spec)}
        self.assertEqual(auth, {"/inherits": True, "/anonymous": False,
                                "/optional": False, "/own": True})

    def test_without_global_security_only_marked_operations_need_auth(self):
        spec = _spec({"/open": {"get": _op()}, "/closed": {"get": _op(security=[{"bearer": []}])},
                      "/empty": {"get": _op(security=[])}})
        auth = {e.path: e.requires_auth for e in common.extract_endpoints(spec)}
        self.assertEqual(auth, {"/open": False, "/closed": True, "/empty": False})

    def test_list_output_shows_the_anonymous_operation(self):
        ws = Workspace(self).standard()
        code, out, _ = run_tool(smoke_runner, "--config", str(ws.config_path), "--list",
                                "--service", "items")
        self.assertEqual(code, 0)
        lines = {line.split()[1]: line for line in out.splitlines() if line.startswith("  GET")}
        self.assertIn("[anon]", lines["/api/v1/items/public"])
        self.assertIn("[auth]", lines["/api/v1/items"])


class OpenApi31Tests(unittest.TestCase):
    def test_type_given_as_a_list(self):
        self.assertEqual(common.schema_type({"type": ["string", "null"]}), "string")
        self.assertEqual(common.schema_type({"type": ["null", "integer"]}), "integer")
        self.assertEqual(common.schema_type({"type": "number"}), "number")
        self.assertIsNone(common.schema_type({}))
        self.assertTrue(common.is_nullable({"type": ["string", "null"]}))
        self.assertTrue(common.is_nullable({"nullable": True, "type": "string"}))
        self.assertTrue(common.is_nullable({"anyOf": [{"type": "string"}, {"type": "null"}]}))
        self.assertFalse(common.is_nullable({"type": "string"}))

    def test_example_values_for_31_schemas(self):
        schema = {"type": ["object", "null"], "properties": {
            "name": {"type": ["string", "null"]},
            "count": {"type": ["integer", "null"]},
            "ratio": {"type": ["null", "number"]},
            "kind": {"const": "fixed"},
            "label": {"type": "string", "examples": ["first", "second"]},
            "owner": {"anyOf": [{"$ref": "#/components/schemas/Owner"}, {"type": "null"}]},
        }}
        spec = {"components": {"schemas": {"Owner": {"type": "object", "properties": {
            "email": {"type": "string"}}}}}}
        self.assertEqual(common.example_value(spec, schema), {
            "name": "Sample Name", "count": 1, "ratio": 10.5, "kind": "fixed", "label": "first",
            "owner": {"email": "qa.tester@example.com"}})

    def test_endpoints_and_validation_of_a_31_document(self):
        spec = {
            "openapi": "3.1.0", "info": {"title": "t", "version": "1"},
            "paths": {"/things/{id}": {"get": {
                "parameters": [{"name": "id", "in": "path", "required": True,
                                "schema": {"type": ["integer"]}}],
                "responses": {"200": {"description": "ok", "content": {"application/json": {
                    "schema": {"$ref": "#/components/schemas/Thing"}}}}}}}},
            "components": {"schemas": {"Thing": {"type": "object", "properties": {
                "id": {"type": "integer"},
                "note": {"type": ["string", "null"]},
                "parent": {"anyOf": [{"$ref": "#/components/schemas/Thing"}, {"type": "null"}]},
                "title": {"type": "string"}}}}},
        }
        endpoint = common.extract_endpoints(spec)[0]
        schema = endpoint.responses[200]
        valid = {"id": 1, "note": None, "parent": None, "title": "x"}
        self.assertEqual(smoke_runner.validate_against_schema(spec, schema, valid), [])
        problems = smoke_runner.validate_against_schema(
            spec, schema, {"id": "1", "note": 5, "parent": None, "title": None})
        self.assertEqual(len(problems), 3)
        self.assertTrue(any("$.title: null but schema is not nullable" in p for p in problems))

    def test_reference_loops_and_all_of_are_resolved_safely(self):
        spec = {"components": {"schemas": {
            "A": {"$ref": "#/components/schemas/B"}, "B": {"$ref": "#/components/schemas/A"},
            "Base": {"type": "object", "required": ["id"], "properties": {"id": {"type": "integer"}}},
            "Derived": {"allOf": [{"$ref": "#/components/schemas/Base"},
                                  {"type": "object", "required": ["name"],
                                   "properties": {"name": {"type": "string"}}}]},
        }}}
        self.assertEqual(common.resolve_schema(spec, {"$ref": "#/components/schemas/A"}), {})
        derived = common.resolve_schema(spec, {"$ref": "#/components/schemas/Derived"})
        self.assertEqual(sorted(derived["properties"]), ["id", "name"])
        self.assertEqual(derived["required"], ["id", "name"])
        with self.assertRaises(ToolError):
            common.resolve_schema(spec, {"$ref": "#/components/schemas/Missing"})


class YamlContractTests(unittest.TestCase):
    NORMALIZE = ("dotnet run --project framework/src/ApiTestFramework.Generator.Cli "
                 "-- normalize <input> [<output.json>]")

    def _workspace(self, contract_file: str, content: str) -> Workspace:
        ws = Workspace(self)
        ws.write(f"contracts/{contract_file}", content)
        ws.catalog({"ItemService": {"BaseUrl": "http://localhost:1", "Contract": contract_file}})
        ws.config()
        return ws

    def test_yaml_contract_gives_a_conversion_hint_instead_of_a_traceback(self):
        ws = self._workspace("items.yaml", "openapi: 3.0.1\npaths: {}\n")
        code, out, err = run_tool(smoke_runner, "--config", str(ws.config_path), "--list")
        self.assertEqual(code, 2)
        self.assertIn("YAML", err)
        self.assertIn(self.NORMALIZE, err)
        self.assertNotIn("Traceback", err + out)

    def test_contract_that_is_not_json_gives_the_same_hint(self):
        ws = self._workspace("items.json", "openapi: 3.1.0\ninfo:\n  title: yaml in disguise\n")
        code, _, err = run_tool(smoke_runner, "--config", str(ws.config_path), "--list")
        self.assertEqual(code, 2)
        self.assertIn("is not JSON", err)
        self.assertIn(self.NORMALIZE, err)

    def test_missing_contract_file_is_a_clear_error(self):
        ws = Workspace(self)
        ws.catalog({"ItemService": {"BaseUrl": "http://localhost:1", "Contract": "gone.json",
                                    "Version": "2.1"}})
        ws.config()
        code, _, err = run_tool(smoke_runner, "--config", str(ws.config_path), "--list")
        self.assertEqual(code, 2)
        self.assertIn("contract of ItemService (version 2.1) not found", err)


class ExampleHintTests(unittest.TestCase):
    def test_only_neutral_fallbacks_without_configuration(self):
        hints = ExampleHints()
        self.assertEqual(hints.lookup("contactEmail", "string"), (True, "qa.tester@example.com"))
        self.assertEqual(hints.lookup("displayName", "string"), (True, "Sample Name"))
        self.assertEqual(hints.lookup("colour", "string"), (False, None))
        self.assertEqual(hints.lookup("price", "number"), (False, None))

    def test_configured_hints_longest_key_and_type_fit(self):
        hints = ExampleHints({"quantity": 1, "stockQuantity": 50, "price": 19.99,
                              "colour": "green", "name": "Widget", "active": False})
        self.assertEqual(hints.lookup("stockQuantity", "integer"), (True, 50))   # longest key wins
        self.assertEqual(hints.lookup("quantity", "integer"), (True, 1))
        self.assertEqual(hints.lookup("unitPrice", "number"), (True, 19.99))
        self.assertEqual(hints.lookup("unitPrice", "string"), (False, None))     # type must fit
        self.assertEqual(hints.lookup("quantity", "number"), (True, 1))          # an int fits a number
        self.assertEqual(hints.lookup("name", "string"), (True, "Widget"))       # replaces the built-in
        self.assertEqual(hints.lookup("username", "string"), (True, "qa_tester"))
        self.assertEqual(hints.lookup("isActive", "boolean"), (True, False))
        self.assertEqual(hints.lookup("isActive", "integer"), (False, None))     # a bool is not a number

    def test_hints_from_the_tools_config_drive_example_bodies(self):
        ws = Workspace(self).standard(exampleHints={"colour": "teal", "weight": 2.5})
        ctx = ws.context()
        service, spec, endpoints = ctx.load_all([ctx.services["items"]])[0]
        create = next(e for e in endpoints if e.method == "POST")
        self.assertEqual(common.example_body(spec, create, ctx.hints),
                         {"name": "Sample Name", "colour": "teal", "weight": 2.5})
        self.assertEqual(common.example_body(spec, create),
                         {"name": "Sample Name", "colour": "sample-string", "weight": 10.5})

    def test_invalid_hint_value_is_a_config_error(self):
        ws = Workspace(self).standard(exampleHints={"colour": ["a", "b"]})
        with self.assertRaises(ToolError) as raised:
            ws.context()
        self.assertIn("exampleHints.colour", str(raised.exception))


class ResourceTests(unittest.TestCase):
    def test_resource_of_skips_api_prefix_and_version_segments(self):
        cases = {
            "/api/items/{id}": "items",
            "/items/{id}": "items",
            "/api/v1/items": "items",
            "/v2/Items/{id}/parts": "items",
            "/api/v1.2/items/by-colour/{colour}": "items",
            "/api": "api",
            "/api/v3": "v3",
            "/{id}": "root",
            "/": "root",
            "/vendors/{id}": "vendors",          # not a version segment
        }
        for path, expected in cases.items():
            self.assertEqual(common.resource_of(path), expected, path)


class SecretMaskerTests(unittest.TestCase):
    def test_known_secret_values_are_masked_everywhere(self):
        masker = SecretMasker(["s3cr3t-value"])
        masker.add("another-secret")
        text = masker.mask("got HTTP 400: echo s3cr3t-value and another-secret back")
        self.assertEqual(text, "got HTTP 400: echo *** and *** back")

    def test_sensitive_json_fields_form_parameters_and_schemes(self):
        masker = SecretMasker()
        self.assertEqual(
            masker.mask('{"accessToken":"abc.def.ghi","user":"bob","client_secret": "x","password":""}'),
            '{"accessToken":"***","user":"bob","client_secret": "***","password":""}')
        self.assertEqual(masker.mask("grant_type=client_credentials&client_secret=abc123&scope=a"),
                         "grant_type=client_credentials&client_secret=***&scope=a")
        self.assertEqual(masker.mask("Authorization: Bearer eyJhbGciOi.payload.sig"),
                         "Authorization: Bearer ***")

    def test_headers_and_reports(self):
        masker = SecretMasker(["tok-12345"], headers=["X-Custom-Key"])
        self.assertEqual(masker.mask_headers({
            "Authorization": "Bearer tok-12345", "X-Api-Key": "k", "X-Custom-Key": "v",
            "X-Tenant-Id": "acme"}),
            {"Authorization": "Bearer ***", "X-Api-Key": "***", "X-Custom-Key": "***",
             "X-Tenant-Id": "acme"})
        report = {"checks": [{"detail": "body: tok-12345", "passed": False}],
                  "token": "tok-12345", "nested": {"apiKey": "k", "count": 2}}
        self.assertEqual(masker.mask_json(report), {
            "checks": [{"detail": "body: ***", "passed": False}],
            "token": "***", "nested": {"apiKey": "***", "count": 2}})
        self.assertEqual(report["token"], "tok-12345")      # the original is not modified

    def test_auth_settings_never_show_the_credential(self):
        settings = common.AuthSettings(mode="StaticToken", token="tok-12345", client_secret="shh")
        self.assertNotIn("tok-12345", repr(settings) + settings.describe())
        self.assertNotIn("shh", repr(settings))
        self.assertEqual(settings.describe(), "StaticToken (header Authorization: Bearer ***)")


class ContractCopyIsUntouchedTests(unittest.TestCase):
    def test_example_generation_does_not_modify_the_spec(self):
        spec = items_spec()
        before = copy.deepcopy(spec)
        for endpoint in common.extract_endpoints(spec):
            common.example_body(spec, endpoint)
        self.assertEqual(spec, before)


if __name__ == "__main__":
    unittest.main()
