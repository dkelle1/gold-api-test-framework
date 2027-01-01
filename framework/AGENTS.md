# AGENTS.md — framework/

The reusable framework. It is consumed by any product's test projects, so every change here is a
library change. Read the root `AGENTS.md` first; these rules add to it.

## Layout

| Project | Responsibility |
|---------|----------------|
| `src/ApiTestFramework.Core` | config (`ConfigurationProvider`, `TestConfiguration`, `ServiceCatalog`, profiles), DI (`ContainerProvider`, `ApiClientModule`), HTTP (`ApiClient`, `ApiClientOptions`, `RequestBuilder`, `RequestFactory`), auth (`TokenProvider`, `IAuthenticationProvider`, `AuthenticationContext`), `[RequiresServices]`, `ServicePreflight`, assertions, Allure logging with `SecretMasker`, `BaseTest` |
| `src/ApiTestFramework.OpenApi` | `OpenApiSpecNormalizer`, `OpenApiSpecLoader`, `SchemaExtractor`, `BuilderScaffolder`, `TestCaseScaffolder` — pure functions from OpenAPI to C# source; `GeneratorConfig` + `GeneratorRunner` (what a `generator.json` describes) |
| `src/ApiTestFramework.Generator.Cli` | thin console front-end of `GeneratorRunner`; packed as the tool `apitest-gen` |
| `src/ApiTestFramework.Contracts` | `ContractValidation` (config, modes), `ContractValidator`, `JsonSchemaValidator`, `ShouldMatchContract()`, coverage report; plugs into `ResponseValidators` |
| `tests/ApiTestFramework.Framework.Tests` | offline NUnit tests of all of the above |

## Rules

- **Product-agnostic.** No service names, routes, ports, DTO types or `DemoShop` references —
  not in code, defaults, comments or generated headers. Anything product-specific becomes a
  parameter, a config field or an extension point.
- **Every behaviour change gets an offline unit test** in `tests/ApiTestFramework.Framework.Tests`
  (no network except in-process stubs such as `HttpListener`/`TcpListener`, see `ApiClientRetryTests`).
- **Generators stay deterministic** — no timestamps, random values or machine paths in builders or
  scaffolds. CI runs every generator with `--check`.
- **Generator behaviour is pinned by a fixture:** `tests/.../GeneratorFixture` holds deliberately
  awkward contracts; their generated builders are committed and compiled into the unit tests. After a
  generator change regenerate it (the command is in its `generator.json`) and commit the result.
- **Static state** (`TokenProvider`, `AuthenticationContext`, `ContainerProvider`) is shared by all
  tests in a run: tests that change it must restore it and must not run in parallel.
- **Public API is a contract** for consumer projects. Additive changes are fine; renames, removals
  or changed defaults need an entry under "Breaking changes" in the PR and doc updates.
- Package versions of the framework projects live in `Directory.Packages.props` (central package
  management) — no `Version` attributes in the csproj files. NUnit 4.2.2, RestSharp 112.1.0,
  Allure.NUnit 2.12.1, FluentAssertions 7.0.0 — never 8.x. The package version is `VersionPrefix` in
  `Directory.Build.props`.
- **New setting:** a default in code, a commented line in `.env.example`, and a row in the docs.

## Verify

```bash
dotnet build ApiTestFramework.sln
dotnet test framework/tests/ApiTestFramework.Framework.Tests
# generator changes: output must still compile and match the commit
dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- --config examples/demo-shop/api-tests/generator.json --check
dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- --config framework/tests/ApiTestFramework.Framework.Tests/GeneratorFixture/generator.json --check
# packaging changes
for p in framework/src/*/*.csproj; do dotnet pack "$p" -c Release -o artifacts/packages; done
```

## Document

Behaviour or API changes update `docs/framework/core.md`, `catalog-and-profiles.md`, `authentication.md`,
`generators.md` or `contracts.md` and `CHANGELOG.md` in the same PR.
