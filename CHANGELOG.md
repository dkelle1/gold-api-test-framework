# Changelog

All notable changes to the framework packages (`ApiTestFramework.Core`, `.Contracts`, `.OpenApi`,
`.Generator.Cli`) and the Python tools. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow [Semantic Versioning](https://semver.org/). All packages of a release share one version
(`framework/Directory.Build.props`).

Before 1.0.0 a minor version may contain breaking changes - they are always listed under **Changed**.

## [Unreleased]

## [0.9.0]

First packaged version. Makes the framework usable for a large estate of microservices where every
customer runs a different subset (and version) of the services.

### Added

- **Service catalog** (`services.catalog.json`): the one place a service is registered - read by the
  tests, the C# generator and the Python tools.
- **Customer profiles** (`TEST_PROFILE`, `profiles/<name>.json`): which services a deployment has, in
  which version, under which URLs (`BaseUrlTemplate`), with which tenant and headers.
- `[RequiresServices]` / `[RequiresServiceVersion]`: tests of services a profile does not have are
  **skipped with a reason** instead of failing; `ServiceNotAvailableException` for the rest.
- **Per-service client settings**: authentication, default headers, tenant header, correlation id,
  timeout, retries, TLS / client certificate, JSON serialization (`ApiClientOptions`).
- OAuth2 token endpoint of a catalog service (`Authentication:OAuth2:Service` + `TokenPath`), tenant
  header on the token request. A per-service `Authentication` override in OAuth2 mode inherits both.
- **Preflight** (`Preflight:Mode` = `Off | Report | Skip | Fail`): one health check per service before
  the run instead of an avalanche of identical failures.
- **Secret masking** in Allure attachments and logs (`Reporting:*`), attachment modes `All | OnFailure | None`,
  body size limit.
- `CleanupFailureMode` (`Log | Warn | Fail`) and per-test cleanup that is safe with parallel tests;
  `OnFixtureSetUpAsync()`.
- `RequestBuilder`: `WithPathSegment` (percent-encoded), `AddQueryParameter` (repeatable), `WithTenant`,
  `WithoutTenant`, `WithoutDefaultHeader(s)`, `WithoutRetry`.
- Contract validation takes the contracts of the enabled services (and their profile version) from
  the catalog. `ContractValidation:StrictContracts=false` loads a contract the OpenAPI reader
  complains about and logs the problems instead of stopping the run (default: `true`).
- **Generator**: OpenAPI 3.1 and YAML, `allOf`, `security: []`, `default`/`4XX` responses, path-level
  parameters, valid C# names, `typeMappings`, `propertyNaming`, defaults that honour formats and
  constraints, cycle detection, product rules (`builders.defaults`), `catalog`, `--service`, `--check`,
  `--strict`, `normalize`.
- **Python tools**: catalog and profiles, `--check` for the generators, `contract_drift.py`,
  `--read-only` smoke runs, more authentication modes, unit tests (`tools/tests`).
- **Packaging**: NuGet metadata, central package versions, the generator as a .NET tool
  (`dotnet apitest-gen`), `Release` workflow.
- **CI**: reusable workflow `api-tests.yml` (one call per customer / environment), profile run in
  `Tests`, Jenkins parameters `AGENT_LABEL`, `PROFILE`, `FILTER`; shell versions of the scripts.

### Changed

- Secrets are **masked by default** in Allure attachments (`Authorization`, tokens, passwords, API keys).
  Set `Reporting:MaskSecrets=false` to get the raw values back.
- An **enabled service without a `BaseUrl` is a configuration error** at start-up (it used to be
  dropped silently and fail later in every step class).
- A profile named in `TEST_PROFILE` **must exist** - a typo fails the run instead of testing defaults.
- `RequestBuilder` path segments are percent-encoded; header names are case-insensitive.
- Retries (when enabled) also cover `429 Too Many Requests` and honour `Retry-After`.
- `BaseTest.FixtureSetUp` returns `Task`; `WithoutAuth()` and `AsIdentity()` no longer call the
  default authentication provider; `AsIdentity()` uses the configured header name and scheme.
- Generator: a missing contract file is an **error** (exit code 1), not a skipped service; scaffolds
  have no timestamp and carry `[RequiresServices]`; collection `Add…` / `Clear…` methods are null-safe;
  generated builders start with `using System;` / `using System.Collections.Generic;`.
- Generator: shop-specific default values (product names, categories, stock, role) left the framework.
  Products that relied on them add `builders.defaults` rules to their `generator.json`.
- `GeneratorConfig` moved from `ApiTestFramework.Generator.Cli` to `ApiTestFramework.OpenApi.Generator`.
- Python tools no longer default to a product config: they use `--config`, `OPENAPI_TOOLS_CONFIG` or the
  nearest `openapi-tools.json`.
- Example scripts: `refresh-swagger` no longer overwrites the committed contracts - it reports the
  drift and saves the live specs next to them (`swagger/.live/`, git-ignored). The NSwag configs emit
  `System.Text.Json` DTOs and no longer pass `/runtime:` (rejected by NSwag 14).

### Fixed

- The CI test summary (`scripts/ci/trx-summary.py`) counts skipped tests. The TRX logger leaves
  `notExecuted` at 0 and reports skips only as `total - executed`, so the column always showed 0.

### Security

- `Microsoft.OpenApi.Readers` 1.6.14 -> 1.6.31 (GHSA-7pxr-59rr-hqj2).

### Migration from the unversioned framework

1. Move `Services` (and `ContractValidation:Specs`) from `appsettings.test.json` to
   `services.catalog.json`; copy it and `profiles/*.json` to the test output (see the tutorial, chapter 10).
2. Add `[RequiresServices("<Service>")]` to fixtures and flows.
3. `generator.json`: `"catalog": "services.catalog.json"` instead of `swaggerDir` + `services`
   (the old form still works); regenerate and commit.
4. `openapi-tools.json`: reference the same catalog (the old form still works).
