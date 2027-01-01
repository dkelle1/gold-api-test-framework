# API Test Framework

[![Tests](https://github.com/dkelle1/gold-api-test-framework/actions/workflows/tests.yml/badge.svg?branch=develop)](https://github.com/dkelle1/gold-api-test-framework/actions/workflows/tests.yml)

A product-agnostic .NET 8 framework for **generating and maintaining API tests from OpenAPI
contracts** — and for reusing the same building blocks in **end-to-end business flows** across
services. A complete example product (three microservices) shows every feature and runs in CI.

```
OpenAPI contract ─► DTOs + routes ─► generated test-data builders ─► steps ─► API tests + e2e flows ─► CI + Allure
        └─► generated test scaffolds · Postman/Bruno · k6 · smoke & contract checks · fuzzing · mock server
```

**Status:** version 0.9.0 — the API can still change before 1.0; changes are listed in
[CHANGELOG.md](CHANGELOG.md). What the framework does not do is listed under [Limitations](#limitations).

## Highlights

- **Generated from the contract** — fluent builders for nested request DTOs (customizable via
  partial classes) and a test checklist per documented response code; CI fails when generated
  code is stale.
- **Steps, not HTTP calls** — tests and e2e flows read as business operations; one place per
  endpoint to change.
- **Pluggable authentication** — session token, OAuth2 client credentials, API key, static token
  or custom; **multiple identities** per suite and per request (`AsIdentity("admin")`, `WithoutAuth()`).
- **Allure reporting** of every request and response, retries for transient failures, a test
  lifecycle that keeps setup failures visible.
- **One contract, many tools** — Postman/Bruno collections, k6 load scripts, a schema-validating
  smoke runner, schemathesis fuzzing and a mock server, all generated from the same specs.
- **One service catalog, one profile per customer** — every service is registered once; a customer
  profile says which services (and versions) a deployment has. Tests declare what they need with
  `[RequiresServices]` and are **skipped, not failed**, where a service is absent.
- **Configuration, not forks** — services, generators and tools are configured per product; the
  framework never references a concrete service. It ships as NuGet packages and a .NET tool.

## Repository layout

```
framework/              the reusable framework (Core, Contracts, OpenApi generators, Generator.Cli) + its unit tests
tools/                  reusable Python tooling driven by openapi-tools.json + its unit tests
examples/demo-shop/     the example: services under test + their API tests and e2e flows
docs/                   architecture, tutorial (A to Z), reference
```

## Requirements

| Tool | Needed for |
|------|-----------|
| .NET 8 SDK | everything (required) |
| Docker with Compose v2 | the example stack; not needed for the framework tests, the generators or the mock |
| Python 3.10+ (standard library only) | `tools/`: Postman/Bruno collections, k6 scripts, smoke runner, contract drift, mock server |
| Bash or PowerShell 5.1+ | the regeneration scripts (`.sh` and `.ps1` variants) |
| NSwag CLI (`dotnet tool install -g NSwag.ConsoleCore`) | optional: generating DTOs instead of writing them |
| Allure CLI | optional: viewing the report locally (CI produces a single HTML file) |
| k6 | optional: running the generated load scripts |
| schemathesis (`pip install -r tools/requirements.txt`) | optional: fuzzing |

## Quick start

```bash
# 1. framework unit tests (no services needed)
dotnet test framework/tests/ApiTestFramework.Framework.Tests

# 2. start the example system under test
docker compose -f examples/demo-shop/docker-compose.yml up -d --build --wait

# 3. run the example API tests and end-to-end flows
dotnet test examples/demo-shop/api-tests/DemoShop.Tests

# 4. stop it
docker compose -f examples/demo-shop/docker-compose.yml down -v
```

The same runs on every pull request in GitHub Actions, and on demand via *Actions → Tests → Run workflow*.

## Configuration in one minute

Settings are layered, lowest to highest precedence:

```
services.catalog.json  →  appsettings.test.json  →  appsettings.test.<TEST_ENVIRONMENT>.json
                       →  profiles/<TEST_PROFILE>.json  →  TEST_* environment variables (.env)
```

```bash
cp .env.example .env                              # every setting, commented; .env is git-ignored
TEST_ENVIRONMENT=Staging dotnet test ...          # another deployment
TEST_PROFILE=catalog-only dotnet test ...         # one customer's set of services
TEST_Services__OrderService__BaseUrl=http://host:8080 dotnet test ...   # a single value
```

Run a subset:

```bash
dotnet test examples/demo-shop/api-tests/DemoShop.Tests --filter "TestCategory=OrderService"      # one service
dotnet test examples/demo-shop/api-tests/DemoShop.Tests --filter "FullyQualifiedName~EndToEnd"    # the e2e flows
```

Details: [core reference](docs/framework/core.md#configuration),
[service catalog and customer profiles](docs/framework/catalog-and-profiles.md).

## Many services, many customers

For a product with dozens of services where each customer runs a different subset:

1. Register every service once in `services.catalog.json` — the .NET tests, the generator and the
   Python tools read it.
2. Describe each customer in `profiles/<customer>.json`: services, versions, URL template, tenant.
3. Mark fixtures with `[RequiresServices("OrderService", "BillingService")]`.
4. Run `TEST_PROFILE=<customer> dotnet test`, or the reusable CI workflow once per customer.

[Running at scale](docs/scaling.md) covers repository layout, ownership, CI per customer, parallel
execution and test data in shared environments.

## Documentation

| | |
|---|---|
| [Architecture](docs/architecture.md) | how the framework, the example and the tools fit together |
| [Tutorial: API test generation, A to Z](docs/tutorial/README.md) | ten chapters from a contract to e2e flows in CI, on the example product |
| [Adopting the framework](docs/tutorial/10-adopt-for-your-product.md) | set it up for your own services |
| [Service catalog and customer profiles](docs/framework/catalog-and-profiles.md) | one registry of services, one profile per customer, `[RequiresServices]` |
| [Running at scale](docs/scaling.md) | many services, many customers: layout, ownership, CI matrix, parallelism |
| [Reference](docs/README.md) | core, authentication, generators, contract validation, Python tooling, CI |
| [Example system](examples/demo-shop/README.md) | the demo services and their APIs |
| [AI assistants](docs/ai-assistants.md) | `AGENTS.md`, `CLAUDE.md`, skills and guardrails for Claude, Codex, Copilot, Cursor, Gemini |

## Testing policy

Functional, integration and end-to-end tests are written in .NET (NUnit). k6 is used only for load
testing; the Python tools are supporting utilities (generators, smoke/contract gate, mock), not a
test layer.

## Limitations

- **One customer profile per test process.** Configuration, tokens and contract validation are
  process-wide; several customers are several runs (a CI matrix).
- **Fixtures run sequentially by default.** Parallel fixtures are supported for tests that do not
  change global state ([recipe](docs/scaling.md#parallel-execution)).
- **Authentication:** session token, static token, API key and OAuth2 client credentials are built in,
  globally and per service. Other flows need a small custom provider.
- **DTOs are not generated by the framework** — use NSwag or write them by hand.
- **OpenAPI:** 3.0 is the working format. 3.1 and YAML are converted when read by the .NET side; the
  Python tools read JSON only. XML bodies are not validated.
- **Reports:** credentials are masked in what the framework attaches to Allure, not in what a test
  logs or attaches itself.

## Contributing and security

[CONTRIBUTING.md](CONTRIBUTING.md) · [SECURITY.md](SECURITY.md) · [CHANGELOG.md](CHANGELOG.md)

## License

Licensed under the [Apache License, Version 2.0](LICENSE). See [NOTICE](NOTICE) for copyright information.

`FluentAssertions` is pinned to 7.x (Apache 2.0); versions 8.0+ require a commercial license for commercial use.
