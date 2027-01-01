# API Test Framework

A product-agnostic .NET 8 framework for API tests of microservice estates: tests are generated from
OpenAPI contracts, written against step classes, and reused in end-to-end flows.

| Package | What it is |
|---------|------------|
| `ApiTestFramework.Core` | configuration (service catalog, customer profiles, environments), `ApiClient` / `RequestBuilder`, authentication, assertions, `BaseTest`, Allure logging, preflight |
| `ApiTestFramework.Contracts` | validates every response against the committed OpenAPI contract; contract coverage report |
| `ApiTestFramework.OpenApi` | contract loader and the generators (test-data builders, test scaffolds) as a library |
| `ApiTestFramework.Generator.Cli` | the generators as a .NET tool: `dotnet apitest-gen --config generator.json [--check]` |

All packages of one release carry the same version and are meant to be used together.

Test projects reference `ApiTestFramework.Core` (and `ApiTestFramework.Contracts` for contract
validation) and use NUnit 4.2.x, Allure.NUnit 2.12.x and FluentAssertions 7.x (not 8.x, which is
commercially licensed).

Documentation, tutorial and a runnable example live in the source repository (`README.md`, `docs/`).
