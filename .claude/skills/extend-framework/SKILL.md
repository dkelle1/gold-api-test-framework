---
name: extend-framework
description: Changes the reusable framework (framework/ or tools/) safely - keeps it product-agnostic, designs the public API first, adds offline unit tests, checks generator determinism and consumer impact, and updates the reference docs. Use for any change to ApiTestFramework.Core, ApiTestFramework.Contracts, ApiTestFramework.OpenApi, ApiTestFramework.Generator.Cli or the Python tools, including bug fixes.
argument-hint: "[capability or bug]"
---

# Extend or fix the framework

`framework/` and `tools/` are libraries for any product. Read `framework/AGENTS.md` (or
`tools/AGENTS.md`) before editing.

## 1. Design before code

- Write down the public surface you will add/change (signatures, config keys, CLI flags) and where it
  hooks in (request pipeline: `RequestBuilder.Build()` → `ApiClient.ExecuteAsync` → Allure logging).
- **Product-agnostic check:** would this make sense for an inventory API that has never heard of the
  demo shop? Anything product-specific becomes a parameter, config field or extension point.
- Prefer **additive and opt-in** (new method, new config key with a backward-compatible default).
  Breaking public API or the `generator.json` / `openapi-tools.json` / service catalog / profile
  schema → **ask first**.
- A new setting gets a default in code, a commented line in `.env.example` and a row in the docs.

## 2. Test first, offline

Add or extend a test in `framework/tests/ApiTestFramework.Framework.Tests`:

| Area | Pattern to copy |
|------|-----------------|
| request building | `RequestBuilderTests` (inspect the built `RestRequest`) |
| HTTP behaviour (retries, timeouts) | `ApiClientRetryTests` (in-process `HttpListener` / `TcpListener` stubs) |
| auth providers / precedence | `AuthenticationProviderTests` (restore `AuthenticationContext` / `TokenProvider` afterwards) |
| test lifecycle | `BaseTestCleanupTests` |
| configuration layers, catalog, profiles | `ConfigurationLayersTests`, `ServiceCatalogTests` |
| generator | `GeneratorFixture/` (awkward contracts; generated builders are committed and compiled), `GeneratorTests`, `GeneratedBuilderFixtureTests` |

For bugs, the test must fail before the fix. Python tools: add a test in `tools/tests/` (stdlib
`unittest`, offline) and verify with the mock server
(`python tools/mock_server.py & python tools/smoke_runner.py`).

## 3. Implement

- Match the surrounding style; XML doc comments on public members.
- Generators must stay deterministic (no timestamps/random/machine paths in generated output).
- New NuGet references go through `framework/Directory.Packages.props` (ask first).
- Static state must be restorable; don't introduce new global singletons without a reset.

## 4. Verify consumer impact

```bash
dotnet build ApiTestFramework.sln                                   # consumers still compile
dotnet test framework/tests/ApiTestFramework.Framework.Tests
python -m unittest discover -s tools/tests                          # Python tooling changes
./examples/demo-shop/api-tests/scripts/regenerate-all.sh --check    # generated output unchanged unless intended
dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- --config framework/tests/ApiTestFramework.Framework.Tests/GeneratorFixture/generator.json --check
```

If generated output changes on purpose, regenerate (the same commands without `--check`), commit it
with the change and explain why in the PR.
Run the example suite against the stack when the runtime behaviour changed.

## 5. Document

Update the reference page in the same PR: `docs/framework/core.md`, `catalog-and-profiles.md`,
`authentication.md`, `generators.md`, `contracts.md` or `python-tooling.md`; tutorial chapters if a
workflow changed; an entry in `CHANGELOG.md`; "Breaking changes" section in the PR description for
any incompatible change.

## Done when

- [ ] No product knowledge in `framework/` / `tools/`
- [ ] Offline test covers the behaviour (fails without the change)
- [ ] Whole solution builds; framework tests green; generated output intentional
- [ ] Docs and `CHANGELOG.md` updated; breaking changes called out
