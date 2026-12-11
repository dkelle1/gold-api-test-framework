"""Collection and k6 generators: whole catalog, deterministic output, --check."""

from __future__ import annotations

import json
import unittest
from pathlib import Path

from support import Workspace, items_spec, run_tool

import generate_collections
import generate_k6


def snapshot(directory: Path) -> dict[str, bytes]:
    return {p.relative_to(directory).as_posix(): p.read_bytes()
            for p in sorted(directory.rglob("*")) if p.is_file()}


class GeneratorCase(unittest.TestCase):
    module = None

    def setUp(self):
        self.ws = Workspace(self).standard(exampleHints={"colour": "teal"})
        self.collections = self.ws.dir / "out" / "collections"
        self.k6 = self.ws.dir / "out" / "k6"

    def run_generator(self, *argv: str, environ: dict | None = None) -> tuple[int, str, str]:
        return run_tool(self.module, "--config", str(self.ws.config_path), *argv, environ=environ)


class CollectionGeneratorTests(GeneratorCase):
    module = generate_collections

    def test_generates_the_whole_catalog(self):
        code, out, err = self.run_generator()
        self.assertEqual((code, err), (0, ""), out)

        collection = json.loads(
            (self.collections / "postman" / "Fixture.postman_collection.json").read_text("utf-8"))
        self.assertEqual([folder["name"] for folder in collection["item"]],
                         ["TokenService", "ItemService", "NoteService"])
        environment = json.loads(
            (self.collections / "postman" / "Local.postman_environment.json").read_text("utf-8"))
        values = {entry["key"]: entry["value"] for entry in environment["values"]}
        self.assertEqual(values["itemsBaseUrl"], "http://localhost:7002")
        self.assertEqual(values["notesBaseUrl"], "http://localhost:7003")

        requests = {item["name"]: item["request"] for item in collection["item"][1]["item"]}
        # security: [] -> anonymous request; everything else inherits the bearer token
        self.assertEqual(requests["GET /api/v1/items/public"]["auth"], {"type": "noauth"})
        self.assertNotIn("auth", requests["GET /api/v1/items"])
        # "exampleHints" of the tools config feed the sample payloads
        self.assertEqual(json.loads(requests["POST /api/v1/items"]["body"]["raw"])["colour"], "teal")

        bruno = snapshot(self.collections / "bruno")
        self.assertIn("bruno.json", bruno)
        self.assertIn("environments/Local.bru", bruno)
        self.assertEqual(sum(1 for name in bruno if name.startswith("ItemService/")), 6)
        self.assertEqual(sum(1 for name in bruno if name.startswith("TokenService/")), 2)

    def test_output_is_deterministic(self):
        self.run_generator()
        first = snapshot(self.collections)
        self.run_generator()
        self.assertEqual(snapshot(self.collections), first)

    def test_profile_and_environment_overrides_are_ignored(self):
        self.run_generator()
        baseline = snapshot(self.collections)
        self.ws.profile("small", {"Profile": {"Services": ["TokenService"]}})
        environ = {"TEST_PROFILE": "small",
                   "TEST_Services__ItemService__BaseUrl": "http://elsewhere.example:1",
                   "TEST_Services__NoteService__Enabled": "false"}
        code, _, _ = self.run_generator(environ=environ)
        self.assertEqual(code, 0)
        self.assertEqual(snapshot(self.collections), baseline)
        # a profile that does not exist is not even looked at
        self.assertEqual(self.run_generator("--check", environ={"TEST_PROFILE": "ghost"})[0], 0)

    def test_check_passes_when_up_to_date(self):
        self.run_generator()
        before = snapshot(self.collections)
        code, out, err = self.run_generator("--check")
        self.assertEqual((code, err), (0, ""))
        self.assertIn("generated file(s) are up to date", out)
        self.assertEqual(snapshot(self.collections), before)

    def test_check_does_not_write_anything(self):
        code, out, _ = self.run_generator("--check")
        self.assertEqual(code, 1)
        self.assertIn("(missing)", out)
        self.assertFalse(self.collections.exists())

    def test_check_lists_changed_missing_and_obsolete_files(self):
        self.run_generator()
        collection = self.collections / "postman" / "Fixture.postman_collection.json"
        collection.write_text(collection.read_text("utf-8").replace("teal", "pink"), "utf-8")
        (self.collections / "bruno" / "ItemService" / "GET-api-v1-items.bru").unlink()
        (self.collections / "bruno" / "ItemService" / "left-over.bru").write_text("old", "utf-8")
        edited = snapshot(self.collections)

        code, out, _ = self.run_generator("--check")
        self.assertEqual(code, 1)
        self.assertIn("Fixture.postman_collection.json (differs)", out)
        self.assertIn("GET-api-v1-items.bru (missing)", out)
        self.assertIn("left-over.bru (not generated any more)", out)
        self.assertIn("3 of the generated files are stale", out)
        self.assertEqual(snapshot(self.collections), edited)        # still nothing written

        self.assertEqual(self.run_generator()[0], 0)                # regenerate ...
        self.assertEqual(self.run_generator("--check")[0], 0)       # ... and it is clean again
        self.assertFalse((self.collections / "bruno" / "ItemService" / "left-over.bru").exists())

    def test_check_detects_a_contract_change(self):
        self.run_generator()
        spec = items_spec("items")
        del spec["paths"]["/api/v1/items/public"]
        self.ws.contract("items.json", spec)
        code, out, _ = self.run_generator("--check")
        self.assertEqual(code, 1)
        self.assertIn("Fixture.postman_collection.json (differs)", out)
        self.assertIn("GET-api-v1-items-public.bru (not generated any more)", out)

    def test_check_ignores_line_ending_differences(self):
        self.run_generator()
        for path in self.collections.rglob("*"):
            if path.is_file():
                path.write_bytes(path.read_bytes().replace(b"\n", b"\r\n"))
        self.assertEqual(self.run_generator("--check")[0], 0)

    def test_single_format_only_touches_that_format(self):
        code, _, _ = self.run_generator("--postman")
        self.assertEqual(code, 0)
        self.assertTrue((self.collections / "postman").is_dir())
        self.assertFalse((self.collections / "bruno").exists())
        self.assertEqual(self.run_generator("--postman", "--check")[0], 0)
        self.assertEqual(self.run_generator("--check")[0], 1)       # bruno is missing

    def test_legacy_config_generates_the_same_collections(self):
        self.run_generator()
        catalog_based = snapshot(self.collections)
        self.ws.write("openapi-tools.json", {
            "swaggerDir": "contracts", "collectionName": "Fixture",
            "output": {"collections": "out/collections", "k6": "out/k6", "reports": "out/reports"},
            "exampleHints": {"colour": "teal"},
            "services": [
                {"key": "token", "name": "TokenService", "swagger": "token.json",
                 "baseUrl": "http://localhost:7001", "envVar": "TOKEN_URL", "authIssuer": True},
                {"key": "items", "name": "ItemService", "swagger": "items.json",
                 "baseUrl": "http://localhost:7002", "envVar": "ITEMS_URL"},
                {"key": "notes", "name": "NoteService", "swagger": "notes.json",
                 "baseUrl": "http://localhost:7003", "envVar": "NOTES_URL"},
            ]})
        code, _, err = self.run_generator("--check", environ={"ITEMS_URL": "http://elsewhere.example:1"})
        self.assertEqual((code, err), (0, ""))
        self.assertEqual(snapshot(self.collections), catalog_based)


class K6GeneratorTests(GeneratorCase):
    module = generate_k6

    def test_generates_one_script_per_service_plus_the_combined_one(self):
        code, out, err = self.run_generator()
        self.assertEqual((code, err), (0, ""), out)
        scripts = snapshot(self.k6)
        self.assertEqual(sorted(scripts), ["all-services.js", "item-service.js", "note-service.js",
                                           "token-service.js"])
        items = scripts["item-service.js"].decode("utf-8")
        self.assertIn("http://localhost:7002", items)
        self.assertIn("/auth/register", items)             # token from the catalog's token issuer
        self.assertIn("perf_user_", items)
        self.assertIn('"colour": "teal"', items)           # "exampleHints"
        self.assertNotIn("return __ENV.TOKEN;", items)

    def test_output_is_deterministic_and_ignores_profile_and_overrides(self):
        self.run_generator()
        first = snapshot(self.k6)
        self.ws.profile("small", {"Profile": {"Services": ["TokenService"]}})
        code, _, _ = self.run_generator(environ={
            "TEST_PROFILE": "small", "TEST_Services__ItemService__BaseUrl": "http://elsewhere.example:1"})
        self.assertEqual(code, 0)
        self.assertEqual(snapshot(self.k6), first)

    def test_check_up_to_date_and_stale(self):
        code, out, _ = self.run_generator("--check")
        self.assertEqual(code, 1)
        self.assertIn("all-services.js (missing)", out)
        self.assertFalse(self.k6.exists())                 # --check writes nothing

        self.run_generator()
        code, out, _ = self.run_generator("--check")
        self.assertEqual(code, 0)
        self.assertIn("4 generated file(s) are up to date", out)

        script = self.k6 / "note-service.js"
        script.write_text(script.read_text("utf-8") + "// local edit\n", "utf-8")
        (self.k6 / "item-service.js").unlink()
        code, out, _ = self.run_generator("--check")
        self.assertEqual(code, 1)
        self.assertIn("note-service.js (differs)", out)
        self.assertIn("item-service.js (missing)", out)
        self.assertNotIn("token-service.js", out)

    def test_without_a_token_issuer_the_token_comes_from_the_k6_environment(self):
        self.ws.catalog({"ItemService": {"BaseUrl": "http://localhost:7002", "Contract": "items.json"}})
        code, _, err = self.run_generator()
        self.assertEqual((code, err), (0, ""))
        scripts = snapshot(self.k6)
        self.assertEqual(sorted(scripts), ["all-services.js", "item-service.js"])
        for content in scripts.values():
            self.assertIn("return __ENV.TOKEN;", content.decode("utf-8"))
            self.assertNotIn("/auth/register", content.decode("utf-8"))

    def test_two_services_with_the_same_script_name_are_rejected(self):
        self.ws.catalog({
            "Item": {"BaseUrl": "http://localhost:7002", "Contract": "items.json"},
            "ItemService": {"BaseUrl": "http://localhost:7004", "Contract": "items.json"},
        })
        code, _, err = self.run_generator()
        self.assertEqual(code, 2)
        self.assertIn("item-service.js", err)
        self.assertFalse(self.k6.exists())


class ConfigErrorTests(unittest.TestCase):
    def test_generators_exit_2_without_a_config(self):
        ws = Workspace(self)
        for module in (generate_collections, generate_k6):
            code, _, err = run_tool(module, "--config", str(ws.dir / "missing.json"))
            self.assertEqual(code, 2, module.__name__)
            self.assertIn("missing.json", err)


if __name__ == "__main__":
    unittest.main()
