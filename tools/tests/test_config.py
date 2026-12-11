"""Tools config discovery, service catalog, customer profiles and environment overrides."""

from __future__ import annotations

import json
import unittest

from support import REPO_ROOT, Workspace, items_spec, token_spec

import openapi_common as common
from openapi_common import ToolError


class JsonWithCommentsTests(unittest.TestCase):
    def test_full_line_comments_are_stripped(self):
        text = '{\n  // registry\n  "a": 1,\n    // indented comment\n  "b": 2\n}'
        self.assertEqual(json.loads(common.strip_json_comments(text)), {"a": 1, "b": 2})

    def test_double_slash_inside_strings_is_kept(self):
        text = '{\n  // comment\n  "url": "http://localhost:5000/a//b", "note": "x // y"\n}'
        parsed = json.loads(common.strip_json_comments(text))
        self.assertEqual(parsed["url"], "http://localhost:5000/a//b")
        self.assertEqual(parsed["note"], "x // y")

    def test_escaped_quote_does_not_end_the_string(self):
        text = '{ "a": "say \\"hi\\" // not a comment" } // real comment'
        self.assertEqual(json.loads(common.strip_json_comments(text))["a"], 'say "hi" // not a comment')

    def test_block_comments_and_trailing_commas(self):
        text = '{ /* block\n comment */ "a": [1, 2, ], "b": { "c": 1, }, }'
        self.assertEqual(json.loads(common.strip_json_comments(text)), {"a": [1, 2], "b": {"c": 1}})

    def test_line_numbers_survive_for_error_messages(self):
        ws = Workspace(self)
        path = ws.write("broken.json", '{\n  // one\n  /* two\n  three */\n  "a": oops\n}')
        with self.assertRaises(ToolError) as raised:
            common.load_json_file(path, "fixture")
        self.assertIn("line 5", str(raised.exception))

    def test_keys_are_read_case_insensitively(self):
        self.assertEqual(common.ci_get({"BaseUrl": "x"}, "baseurl"), "x")
        self.assertEqual(common.ci_get({"baseUrl": "x"}, "BASEURL"), "x")
        self.assertIsNone(common.ci_get({"BaseUrl": "x"}, "missing"))


class CatalogTests(unittest.TestCase):
    def test_catalog_format_loads_services_in_file_order(self):
        ws = Workspace(self).standard()
        ctx = ws.context()
        self.assertEqual(list(ctx.services), ["token", "items", "notes"])
        items = ctx.services["items"]
        self.assertEqual(items.name, "ItemService")
        self.assertEqual(items.base_url, "http://localhost:7002")
        self.assertEqual(items.contract_path, ws.dir / "contracts" / "items.json")
        self.assertTrue(ctx.services["token"].is_auth_issuer)
        self.assertTrue(all(s.enabled for s in ctx.services.values()))

    def test_catalog_with_comments_and_any_key_casing(self):
        ws = Workspace(self)
        ws.contract("a.json", items_spec())
        ws.write("services.catalog.json", """{
          // the registry - comments are allowed
          "contractsdir": "contracts",
          "SERVICES": {
            // key defaults to the lower-cased name
            "StockService": { "baseurl": "http://localhost:7100/", "CONTRACT": "a.json", "authIssuer": true }
          }
        }""")
        ws.config()
        service = ws.context().services["stockservice"]
        self.assertEqual(service.key, "stockservice")
        self.assertEqual(service.base_url, "http://localhost:7100")
        self.assertTrue(service.is_auth_issuer)
        self.assertEqual(service.contract_path, ws.dir / "contracts" / "a.json")

    def test_legacy_format_still_loads(self):
        ws = Workspace(self)
        ws.write("swagger/items.json", items_spec())
        ws.write("swagger/token.json", token_spec())
        ws.write("openapi-tools.json", {
            "swaggerDir": "swagger",
            "collectionName": "Legacy",
            "services": [
                {"key": "token", "name": "TokenService", "swagger": "token.json",
                 "baseUrl": "http://localhost:7001", "envVar": "TOKEN_URL", "authIssuer": True},
                {"key": "items", "name": "ItemService", "swagger": "items.json",
                 "baseUrl": "http://localhost:7002"},
            ]})
        ctx = ws.context()
        self.assertEqual(list(ctx.services), ["token", "items"])
        self.assertEqual(ctx.services["items"].contract_path, ws.dir / "swagger" / "items.json")
        self.assertEqual(ctx.services["token"].env_var, "TOKEN_URL")
        self.assertEqual(ctx.services["items"].env_var, "ITEMS_BASE_URL")
        self.assertTrue(ctx.services["token"].is_auth_issuer)
        self.assertEqual(ctx.config.collection_name, "Legacy")
        self.assertEqual(len(ctx.load_all()), 2)

    def test_legacy_env_var_wins_over_test_services_variable(self):
        ws = Workspace(self)
        ws.write("swagger/items.json", items_spec())
        ws.write("openapi-tools.json", {"swaggerDir": "swagger", "services": [
            {"key": "items", "name": "ItemService", "swagger": "items.json",
             "baseUrl": "http://localhost:7002"}]})
        env = {"TEST_Services__ItemService__BaseUrl": "http://from-test-var:1"}
        self.assertEqual(ws.context(env).services["items"].base_url, "http://from-test-var:1")
        env["ITEMS_BASE_URL"] = "http://from-legacy-var:2/"
        service = ws.context(env).services["items"]
        self.assertEqual(service.base_url, "http://from-legacy-var:2")
        self.assertIn("ITEMS_BASE_URL", service.base_url_source)

    def test_catalog_and_legacy_list_together_is_an_error(self):
        ws = Workspace(self).standard(services=[])
        with self.assertRaises(ToolError) as raised:
            ws.context()
        self.assertIn("not both", str(raised.exception))

    def test_config_without_services_is_an_error(self):
        ws = Workspace(self)
        ws.write("openapi-tools.json", {"collectionName": "Empty"})
        with self.assertRaises(ToolError) as raised:
            ws.context()
        self.assertIn("catalog", str(raised.exception))

    def test_missing_catalog_file_is_an_error(self):
        ws = Workspace(self)
        ws.config()
        with self.assertRaises(ToolError) as raised:
            ws.context()
        self.assertIn("service catalog not found", str(raised.exception))

    def test_duplicate_keys_are_rejected(self):
        ws = Workspace(self)
        ws.catalog({"A": {"Key": "same", "BaseUrl": "http://localhost:1"},
                    "B": {"Key": "SAME", "BaseUrl": "http://localhost:2"}})
        ws.config()
        with self.assertRaises(ToolError) as raised:
            ws.context()
        self.assertIn("share the key", str(raised.exception))

    def test_service_without_contract_is_not_part_of_the_run(self):
        ws = Workspace(self)
        ws.catalog({"External": {"BaseUrl": "http://localhost:1"}})
        ws.config()
        service = ws.context().services["external"]
        self.assertFalse(service.enabled)
        self.assertEqual(service.skip_reason, "no contract registered")

    def test_version_selects_the_contract(self):
        ws = Workspace(self)
        ws.contract("v1.json", items_spec())
        ws.contract("v2.json", items_spec())
        ws.catalog({"ItemService": {
            "BaseUrl": "http://localhost:1", "Contract": "v1.json",
            "Contracts": {"2.0": "v2.json"}}})
        ws.config()
        self.assertEqual(ws.context().services["itemservice"].contract_path.name, "v1.json")

        ws.profile("acme", {"Services": {"ItemService": {"Version": "2.0"}}})
        service = ws.context(profile="acme").services["itemservice"]
        self.assertEqual((service.version, service.contract_path.name), ("2.0", "v2.json"))

        env = {"TEST_Services__ItemService__Version": "3.0"}
        service = ws.context(env, profile="acme").services["itemservice"]
        self.assertEqual((service.version, service.contract_path.name), ("3.0", "v1.json"))
        self.assertIn("using the default contract", service.notes[0])

    def test_select_services_by_key_or_name_repeated_or_comma_separated(self):
        ctx = Workspace(self).standard().context()
        chosen = ctx.select_services(["notes,TokenService", "ITEMS"])
        self.assertEqual([s.key for s in chosen], ["token", "items", "notes"])   # catalog order
        self.assertEqual([s.key for s in ctx.select_services(["items"])], ["items"])
        self.assertEqual(len(ctx.select_services([])), 3)
        with self.assertRaises(ToolError) as raised:
            ctx.select_services(["nope"])
        self.assertIn("Known services: token (TokenService)", str(raised.exception))


class ProfileTests(unittest.TestCase):
    def setUp(self):
        self.ws = Workspace(self).standard()

    def test_profile_enables_only_its_services(self):
        self.ws.profile("small", {"Profile": {"Description": "two services",
                                              "Services": ["TokenService", "itemservice"]}})
        ctx = self.ws.context({"TEST_PROFILE": "small"})
        self.assertEqual([s.key for s in ctx.enabled_services()], ["token", "items"])
        self.assertEqual(ctx.services["notes"].skip_reason, "not part of customer profile 'small'")
        self.assertEqual(ctx.profile_name, "small")
        self.assertIn("two services", ctx.describe_profile())

    def test_profile_flag_wins_over_environment(self):
        self.ws.profile("small", {"Profile": {"Services": ["ItemService"]}})
        self.ws.profile("other", {"Profile": {"Services": ["NoteService"]}})
        ctx = self.ws.context({"TEST_PROFILE": "small"}, profile="other")
        self.assertEqual([s.key for s in ctx.enabled_services()], ["notes"])

    def test_profile_without_service_list_enables_everything(self):
        self.ws.profile("all", {"Profile": {"Description": "everything"}})
        self.assertEqual(len(self.ws.context(profile="all").enabled_services()), 3)

    def test_missing_profile_is_an_error_that_lists_the_available_ones(self):
        self.ws.profile("small", {"Profile": {}})
        self.ws.profile("big", {"Profile": {}})
        with self.assertRaises(ToolError) as raised:
            self.ws.context({"TEST_PROFILE": "nope"})
        message = str(raised.exception)
        self.assertIn("customer profile 'nope' was not found", message)
        self.assertIn("Available profiles: big, small", message)

    def test_profile_listing_an_unknown_service_is_an_error(self):
        self.ws.profile("typo", {"Profile": {"Services": ["ItemService", "ItemServise"]}})
        with self.assertRaises(ToolError) as raised:
            self.ws.context(profile="typo")
        self.assertIn("ItemServise", str(raised.exception))
        self.assertIn("Known services", str(raised.exception))

    def test_profile_overriding_an_unknown_service_is_an_error(self):
        self.ws.profile("typo", {"Services": {"Ghost": {"Version": "1"}}})
        with self.assertRaises(ToolError):
            self.ws.context(profile="typo")

    def test_invalid_profile_name_is_rejected(self):
        with self.assertRaises(ToolError) as raised:
            self.ws.context(profile="../secrets")
        self.assertIn("invalid customer profile name", str(raised.exception))

    def test_profiles_dir_can_be_moved_with_the_environment(self):
        self.ws.write("customers/acme.json", {"Profile": {"Services": ["ItemService"]}})
        ctx = self.ws.context({"TEST_PROFILE": "acme", "TEST_PROFILES_DIR": "customers"})
        self.assertEqual([s.key for s in ctx.enabled_services()], ["items"])

    def test_base_url_precedence(self):
        self.ws.profile("acme", {
            "Profile": {"BaseUrlTemplate": "https://{key}.{tenant}.{profile}.example.test/{service}"},
            "Tenant": {"Value": "t1"},
            "Services": {"NoteService": {"BaseUrl": "https://notes.explicit.test/"}}})

        # no profile: catalog value
        self.assertEqual(self.ws.context().services["items"].base_url, "http://localhost:7002")

        ctx = self.ws.context(profile="acme")
        # template beats the catalog ...
        self.assertEqual(ctx.services["items"].base_url,
                         "https://items.t1.acme.example.test/ItemService")
        self.assertEqual(ctx.services["items"].base_url_source, "Profile.BaseUrlTemplate")
        # ... an explicit profile value beats the template ...
        self.assertEqual(ctx.services["notes"].base_url, "https://notes.explicit.test")
        # ... and the environment beats both
        ctx = self.ws.context({"TEST_Services__NoteService__BaseUrl": "http://localhost:9",
                               "test_services__itemservice__baseurl": "http://localhost:8"},
                              profile="acme")
        self.assertEqual(ctx.services["notes"].base_url, "http://localhost:9")
        self.assertEqual(ctx.services["items"].base_url, "http://localhost:8")
        # generators see the catalog value regardless
        self.assertEqual(ctx.services["items"].default_base_url, "http://localhost:7002")

    def test_enabled_can_be_switched_by_profile_and_environment(self):
        self.ws.profile("acme", {"Services": {"NoteService": {"Enabled": False}}})
        ctx = self.ws.context(profile="acme")
        self.assertFalse(ctx.services["notes"].enabled)
        self.assertIn("disabled in customer profile 'acme'", ctx.services["notes"].skip_reason)

        ctx = self.ws.context({"TEST_Services__ItemService__Enabled": "false"})
        self.assertFalse(ctx.services["items"].enabled)
        self.assertIn("TEST_Services__ItemService__Enabled=false", ctx.services["items"].skip_reason)

    def test_profile_services_can_come_from_the_environment(self):
        ctx = self.ws.context({"TEST_Profile__Services": "TokenService, NoteService"})
        self.assertEqual([s.key for s in ctx.enabled_services()], ["token", "notes"])
        with self.assertRaises(ToolError):
            self.ws.context({"TEST_Profile__Services": "Ghost"})

    def test_catalog_only_ignores_profile_and_environment(self):
        self.ws.profile("small", {"Profile": {"Services": ["ItemService"]},
                                  "Services": {"ItemService": {"BaseUrl": "https://elsewhere.test"}}})
        env = {"TEST_PROFILE": "small", "TEST_Services__NoteService__BaseUrl": "http://localhost:9"}
        ctx = self.ws.context(env, catalog_only=True)
        self.assertEqual(len(ctx.enabled_services()), 3)
        self.assertEqual(ctx.services["items"].base_url, "http://localhost:7002")
        self.assertEqual(ctx.services["notes"].base_url, "http://localhost:7003")
        self.assertEqual(ctx.profile_name, "")


class TenantAndHeaderTests(unittest.TestCase):
    def test_tenant_precedence_environment_profile_config(self):
        ws = Workspace(self).standard(tenant={"headerName": "X-Org", "value": "from-config"})
        ctx = ws.context()
        self.assertEqual((ctx.tenant_header, ctx.tenant_value), ("X-Org", "from-config"))

        ws.profile("acme", {"Tenant": {"Value": "from-profile"}})
        ctx = ws.context(profile="acme")
        self.assertEqual((ctx.tenant_header, ctx.tenant_value), ("X-Org", "from-profile"))

        ctx = ws.context({"TEST_Tenant__Value": "from-env", "TEST_Tenant__HeaderName": "X-Env"},
                         profile="acme")
        self.assertEqual((ctx.tenant_header, ctx.tenant_value), ("X-Env", "from-env"))

    def test_no_tenant_no_header_and_default_header_name(self):
        ws = Workspace(self).standard()
        ctx = ws.context()
        self.assertEqual(ctx.headers_for(ctx.services["items"]), {})
        ctx = ws.context({"TEST_Tenant__Value": "t1"})
        self.assertEqual(ctx.headers_for(ctx.services["items"]), {"X-Tenant-Id": "t1"})

    def test_headers_for_merges_default_service_and_tenant_headers(self):
        ws = Workspace(self)
        ws.contract("items.json", items_spec())
        ws.catalog({
            "ItemService": {"BaseUrl": "http://localhost:1", "Contract": "items.json",
                            "Headers": {"X-Api-Version": "1", "X-Source": "catalog"}},
            "External": {"BaseUrl": "http://localhost:2", "Contract": "items.json",
                         "SendTenantHeader": False},
        })
        ws.config(defaultHeaders={"X-Client": "tools", "X-Api-Version": "0"})
        ws.profile("acme", {
            "Tenant": {"Value": "acme"},
            "DefaultHeaders": {"X-Channel": "qa"},
            "Services": {"ItemService": {"Headers": {"x-source": "profile"}}}})
        ctx = ws.context({"TEST_DefaultHeaders__X-Trace": "on"}, profile="acme")

        headers = ctx.headers_for(ctx.services["itemservice"])
        self.assertEqual(headers, {
            "X-Client": "tools",            # tools config
            "X-Channel": "qa",              # profile
            "X-Trace": "on",                # environment
            "X-Api-Version": "1",           # service header beats the default one
            "x-source": "profile",          # profile overrides the catalog (name compared without case)
            "X-Tenant-Id": "acme",
        })
        self.assertNotIn("X-Tenant-Id", ctx.headers_for(ctx.services["external"]))

    def test_explicit_header_wins_over_the_tenant_value(self):
        ws = Workspace(self)
        ws.contract("items.json", items_spec())
        ws.catalog({"ItemService": {"BaseUrl": "http://localhost:1", "Contract": "items.json",
                                    "Headers": {"x-tenant-id": "pinned"}}})
        ws.config(tenant={"value": "acme"})
        ctx = ws.context()
        self.assertEqual(ctx.headers_for(ctx.services["itemservice"]), {"x-tenant-id": "pinned"})


class ConfigDiscoveryTests(unittest.TestCase):
    def test_nearest_config_above_the_current_directory(self):
        ws = Workspace(self).standard()
        nested = ws.dir / "a" / "b"
        nested.mkdir(parents=True)
        self.assertEqual(common.find_config_file(environ={}, cwd=nested), ws.config_path)

    def test_flag_beats_environment_beats_discovery(self):
        ws = Workspace(self).standard()
        by_env = ws.write("env/openapi-tools.json", {"catalog": "../services.catalog.json"})
        by_flag = ws.write("flag/custom.json", {"catalog": "../services.catalog.json"})
        env = {"OPENAPI_TOOLS_CONFIG": str(by_env)}
        self.assertEqual(common.find_config_file(environ=env, cwd=ws.dir), by_env)
        self.assertEqual(common.find_config_file(str(by_flag), env, ws.dir), by_flag)
        # relative paths are resolved against the current directory; a directory means its openapi-tools.json
        self.assertEqual(common.find_config_file("env", {}, ws.dir), by_env)

    def test_no_config_is_a_clear_error(self):
        ws = Workspace(self)
        with self.assertRaises(ToolError) as raised:
            common.find_config_file(environ={}, cwd=ws.root)
        self.assertIn("--config", str(raised.exception))
        self.assertIn("OPENAPI_TOOLS_CONFIG", str(raised.exception))
        with self.assertRaises(ToolError):
            common.find_config_file("missing.json", {}, ws.root)

    def test_redirect_config_is_followed_relative_to_itself(self):
        ws = Workspace(self).standard()
        redirect = ws.root / "openapi-tools.json"
        redirect.write_text('{\n  // redirect\n  "config": "product/openapi-tools.json"\n}',
                            encoding="utf-8")
        found = common.find_config_file(environ={}, cwd=ws.root)
        self.assertEqual(found, redirect)
        config = common.load_tools_config(found)
        self.assertEqual(config.path, ws.config_path)
        self.assertEqual(config.redirected_from, [redirect])
        ctx = common.load_context(environ={}, cwd=ws.root)
        self.assertEqual(list(ctx.services), ["token", "items", "notes"])
        self.assertEqual(ctx.config.collections_dir, ws.dir / "out" / "collections")

    def test_redirect_loop_and_mixed_redirect_are_errors(self):
        ws = Workspace(self)
        a = ws.write("a.json", {"config": "b.json"})
        ws.write("b.json", {"config": "a.json"})
        with self.assertRaises(ToolError) as raised:
            common.load_tools_config(a)
        self.assertIn("redirect loop", str(raised.exception))

        mixed = ws.write("mixed.json", {"config": "a.json", "collectionName": "x"})
        with self.assertRaises(ToolError) as raised:
            common.load_tools_config(mixed)
        self.assertIn("only key", str(raised.exception))

        dangling = ws.write("dangling.json", {"config": "nowhere.json"})
        with self.assertRaises(ToolError) as raised:
            common.load_tools_config(dangling)
        self.assertIn("missing file", str(raised.exception))

    def test_dotenv_is_applied_without_overriding(self):
        ws = Workspace(self)
        (ws.root / ".env").write_text(
            "# comment\nTEST_PROFILE=from-file\nexport OTHER='quoted value'\nKEPT=file\n",
            encoding="utf-8")
        environ = {"KEPT": "process"}
        self.assertEqual(common.load_dotenv(environ, cwd=ws.dir), ws.root / ".env")
        self.assertEqual(environ, {"KEPT": "process", "TEST_PROFILE": "from-file",
                                   "OTHER": "quoted value"})

    def test_repository_default_config_loads(self):
        """The redirect at the repository root keeps `python tools/<tool>.py` working unchanged."""
        ctx = common.load_context(environ={}, cwd=REPO_ROOT)
        self.assertTrue(ctx.services)
        self.assertGreaterEqual(len(ctx.load_all()), 1)
        self.assertTrue(all(s.base_url for s in ctx.services.values()))


if __name__ == "__main__":
    unittest.main()
