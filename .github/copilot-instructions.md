# Copilot instructions

The canonical rules for AI agents in this repository are in **`AGENTS.md`** (root) and the nested
`AGENTS.md` files in `framework/`, `examples/demo-shop/` and `tools/`. Read them before changing code;
step-by-step playbooks for recurring tasks are in `.claude/skills/<name>/SKILL.md`. The essentials:

- **Layout:** `framework/` (reusable .NET 8 test framework, knows no concrete service),
  `tools/` (Python tooling driven by `openapi-tools.json`), `examples/demo-shop/` (example services
  under test + `services.catalog.json`, `profiles/`, `DemoShop.Clients/Steps/Tests`), `docs/`
  (architecture, tutorial, reference).
- **Dependency rule:** `framework/`, `tools/` and `scripts/ci/` never reference the example.
- **A service is registered once**, in the product's `services.catalog.json` (runtime config, the
  generator, the Python tools and CI read it). A customer deployment is a `profiles/<name>.json`
  selected with `TEST_PROFILE`; fixtures declare `[RequiresServices("…")]` and are skipped, not
  failed, when a service is outside the profile.
- **Tests call steps, never raw HTTP** (except deliberate anonymous/malformed requests). Fixtures
  inherit `BaseTest`, set up in `OnFixtureSetUp()` / `OnFixtureSetUpAsync()`, own their data (unique values) and
  `RegisterCleanup(...)` right after creating it.
- **Never edit generated files** (`*.g.cs`, `Generated/*.cs.txt`, `examples/*/collections/**`,
  `examples/*/perf/k6/**`): change the committed swagger contract and regenerate
  (`examples/demo-shop/api-tests/scripts/regenerate-all.sh`; `--check` is the CI gate).
- FluentAssertions stays on **7.x**; no new dependencies without asking; no `Thread.Sleep`, `[Ignore]`
  or weakened assertions to get green builds; secrets only via `TEST_…` environment variables.
- Done = `dotnet build ApiTestFramework.sln` clean, `dotnet test framework/tests/ApiTestFramework.Framework.Tests`
  green, `python -m unittest discover -s tools/tests` green for Python changes, affected
  `examples/demo-shop/api-tests/DemoShop.Tests` fixtures green against the stack.
- Commits: conventional (`feat:`, `fix:`, `test:`, `docs:`, `ci:`…); PRs target `develop`.
