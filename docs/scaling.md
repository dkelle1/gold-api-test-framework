# Running at scale — many services, many customers

This page is for a product with dozens of microservices where every customer deployment has its own
subset of them. It describes how to organize repositories, ownership, configuration and CI so that
adding service number 81 or customer number 12 is a small, local change.

The mechanisms it relies on are described in
[Service catalog and customer profiles](framework/catalog-and-profiles.md).

- [The model](#the-model)
- [Repository layout](#repository-layout)
- [Ownership](#ownership)
- [Adding a service](#adding-a-service)
- [Adding a customer](#adding-a-customer)
- [Running a subset](#running-a-subset)
- [CI per customer](#ci-per-customer)
- [Parallel execution](#parallel-execution)
- [Test data in shared environments](#test-data-in-shared-environments)
- [Reports](#reports)
- [Limits](#limits)

---

## The model

| Thing | Lives in | One per |
|-------|----------|---------|
| Service registration (name, contract, versions) | `services.catalog.json` | product |
| Customer deployment (services, versions, URLs, tenant) | `profiles/<customer>.json` | customer |
| Deployment stage (URLs, timeouts) | `appsettings.test.<Environment>.json` | stage (Dev, Staging, …) |
| Secrets | `TEST_…` variables: `.env` locally, a secret store in CI | customer × stage |
| What a test needs | `[RequiresServices(...)]`, `[RequiresServiceVersion(...)]` | fixture or test |

One test run covers one customer profile. A test that needs a service the profile does not have is
skipped with the reason, so a run for a customer with 35 of 80 services is green or red for those 35.

## Repository layout

Two layouts work. Choose by who writes the tests.

| | One test repository | Test projects next to the services |
|---|---------------------|-----------------------------------|
| Who writes tests | a QA team, or service teams in one place | each service team in its own repository |
| Framework comes from | NuGet packages (or the `framework/` folder of this repository) | NuGet packages |
| Catalog and profiles | in the repository | in one shared repository, consumed as a git submodule or a package of files |
| End-to-end flows | same repository | a separate repository that references the step packages of the services |
| Suits | flows across many services, one release train | independent service releases |

In both cases **consume the framework as packages** once more than one repository uses it:
`ApiTestFramework.Core`, `ApiTestFramework.Contracts`, `ApiTestFramework.OpenApi` and the tool
`ApiTestFramework.Generator.Cli` (`apitest-gen`). Copying `framework/` into several repositories ends
in forks. Packaging and releases: [ci.md](ci.md#release).

A layout for one repository with many services:

```
services.catalog.json            the one place a service is registered
profiles/                        one file per customer
generator.json                   "catalog": "services.catalog.json"
openapi-tools.json               "catalog": "services.catalog.json"
MyProduct.Clients/
  swagger/                       committed contracts, one per service (and per supported version)
  <Service>/                     DTOs and routes
MyProduct.Steps/<Service>/       one step class per service, builders
MyProduct.Tests.<Domain>/        API tests of the services of one domain
MyProduct.Tests.EndToEnd/        business flows across services
```

Split the test projects by domain, not by service: 80 test projects are slow to build, one project
with thousands of tests is slow to run and hard to own. Every test project links the same catalog and
profiles ([project file](framework/catalog-and-profiles.md#project-file)).

## Ownership

| Path | Owner | Review needed from |
|------|-------|--------------------|
| framework packages, CI workflows | platform / QA tooling team | — |
| `services.catalog.json` | platform team | the service team |
| `profiles/<customer>.json` | delivery / DevOps of that customer | platform team |
| contract, DTOs, steps, tests of a service | the service team | — |
| end-to-end flows | QA, or the teams of the services involved | the teams whose steps are used |

Put it into `.github/CODEOWNERS`; a commented template is in this repository. Steps are the public API
of a service's tests: other teams' flows call them, so changing a step signature is a breaking change
for those teams.

## Adding a service

1. Commit its contract to `MyProduct.Clients/swagger/` (JSON; convert YAML once with
   `apitest-gen normalize`).
2. Add one entry to `services.catalog.json`.
3. Add DTOs and routes, run the generator, write the step class.
4. Mark the fixtures with `[RequiresServices("<Name>")]` — generated scaffolds already carry it.
5. Add the service to the profiles of the customers that have it.

Nothing else lists services: runtime configuration, contract validation, the generator, the Python
tools and the CI workflows read the catalog. Step by step: [tutorial chapter 2](tutorial/02-onboard-a-service.md).

## Adding a customer

1. Create `profiles/<customer>.json`: services, versions, URL template, tenant.
2. Store the customer's credentials as a secret (the content of a `.env` file).
3. Add the customer to the CI matrix.

No test changes.

## Running a subset

```bash
TEST_PROFILE=acme dotnet test MyProduct.Tests.Ordering                       # one customer
dotnet test MyProduct.Tests.Ordering --filter "TestCategory=OrderService"    # everything that touches one service
dotnet test MyProduct.Tests.EndToEnd --filter "TestCategory=OrderService&TestCategory=BillingService"
TEST_Profile__Services=IdentityService,OrderService dotnet test ...          # ad-hoc selection without a profile file
```

Every service named in `[RequiresServices]` is an NUnit category. A pull request to one service can
therefore run that service's tests and the flows it takes part in, instead of the whole suite.

## CI per customer

`.github/workflows/api-tests.yml` is a reusable workflow: one test project, one deployment, one
profile. Call it from a matrix.

```yaml
jobs:
  api-tests:
    strategy:
      fail-fast: false
      matrix:
        include:
          - { profile: acme,   environment: Staging }
          - { profile: globex, environment: Staging }
    uses: <owner>/<repo>/.github/workflows/api-tests.yml@<tag>
    with:
      test-project: MyProduct.Tests.Ordering/MyProduct.Tests.Ordering.csproj
      profile: ${{ matrix.profile }}
      environment: ${{ matrix.environment }}
      runs-on: self-hosted                    # when the deployment is only reachable from your network
    secrets:
      TEST_ENV_FILE: ${{ secrets[format('ENV_{0}', matrix.profile)] }}
```

- **Secrets:** the secret `TEST_ENV_FILE` holds the content of a `.env` file
  (`TEST_Authentication__OAuth2__ClientSecret=…`). The workflow writes it to a temporary file outside
  the workspace and points `TEST_ENV_FILE` at it. Nothing secret is committed, and one secret per
  customer is enough.
- **Guard:** `expect-skipped: true` fails a profile run in which no test was skipped. It catches a
  profile that silently became "everything".
- **Artifacts:** `api-tests-<profile>-<environment>` with TRX results, a single-file Allure report and
  service logs.
- **Inputs** and the Jenkins equivalent (`PROFILE`, `FILTER`, `AGENT_LABEL`): [ci.md](ci.md).

Before a customer run, compare the deployed services with the committed contracts:

```bash
TEST_PROFILE=acme python tools/contract_drift.py --fail-on breaking
```

## Parallel execution

Fixtures run one after another by default. To run them in parallel add once per test assembly:

```csharp
[assembly: Parallelizable(ParallelScope.Fixtures)]
[assembly: LevelOfParallelism(4)]
```

What makes this safe:

- `BaseTest` keeps cleanup actions per test, so `ParallelScope.Fixtures` and `ParallelScope.All` do
  not mix them up.
- `ApiClient` instances are shared singletons and safe for concurrent requests; tokens live in a
  concurrent store.
- Tests create their own data with unique values and never rely on another fixture's data.

What to keep sequential with `[NonParallelizable]`:

- tests that change process-wide state — `AuthenticationContext.Provider`, the default token
  (`TokenProvider.SetToken(token)`), `ApiJson.Configure(...)`, `ContractValidation.Enable/Disable`;
- tests that assert on global counts or lists ("there are exactly 3 products");
- tests that depend on rate limits or quotas of the environment.

The demo shop suite passes with `ParallelScope.Fixtures` and with `ParallelScope.All` at four workers.
It is a small suite (35 tests), so treat that as a smoke test of the mechanism, and switch a large
suite over fixture by fixture.

Parallel runs for **different customers** are separate processes (a CI matrix). The selected profile is
process-wide.

## Test data in shared environments

Customer environments are shared and never reset, so tests must leave them as they found them.

- **Unique values** per test (GUID fragments in names, e-mails, codes). Never a fixed name.
- **Register cleanup right after creating data:** `RegisterCleanup(() => steps.DeleteAsync(id))`.
- **Make failed cleanup visible:** `CleanupFailureMode=Warn` or `Fail` in customer environments. The
  default `Log` only writes a log line and an Allure attachment.
- **Tenant:** set `Tenant:Value` in the profile so test data stays in the test tenant; use
  `WithTenant(other)` only in isolation tests.
- **Identities:** create per-run users in the global setup or use dedicated test accounts from the
  secret store. Do not share personal accounts.
- **Retries:** POST and PATCH are retried only when no response arrived at all, or on 429, so a retry
  does not create data twice. Keep `RetryCount` at 0 for suites that assert on failures.
- **Production-like environments:** run only what is safe to repeat. The Python smoke runner has
  `--read-only` (GET, HEAD and OPTIONS only) for a quick check that touches nothing.

## Reports

A run with thousands of tests attaches a lot. In `appsettings.test.json` or per run:

| Setting | Effect |
|---------|--------|
| `Reporting:MaskSecrets` (default `true`) | credentials in headers, URLs and bodies are replaced with `***` |
| `Reporting:SensitiveHeaders`, `SensitiveFields` | additional names to mask (your tenant key, customer ids, …) |
| `Reporting:Attachments=OnFailure` | request and response attachments are kept only for tests that did not pass |
| `Reporting:MaxBodyChars=20000` | long bodies are truncated in attachments |

Masking covers what the framework attaches. Values that a test writes to the log or attaches itself
are not masked. Treat reports from customer environments as confidential. More: [SECURITY.md](../SECURITY.md).

## Limits

- **One profile per process.** Configuration, tokens, the container and contract validation are static.
- **One default authentication provider** plus per-service overrides. Flows other than session token,
  static token, API key and OAuth2 client credentials need a custom `IAuthenticationProvider`.
- **DTOs are not generated by the framework.** Use NSwag or write them; builders have to match their
  types (`typeMappings`, `propertyNaming` in `generator.json`).
- **Builders and scaffolds come from the default contract** of a service. Versioned contracts are used
  for validation at run time.
- **The Python tools read JSON contracts** and support the authentication modes listed in
  [python-tooling.md](framework/python-tooling.md); per-service authentication overrides are .NET only.

## See also

- [Service catalog and customer profiles](framework/catalog-and-profiles.md)
- [CI](ci.md) · [Adopting the framework](tutorial/10-adopt-for-your-product.md)
- [Scale-readiness review](scale-readiness-review.md) (Polish) — the review these features answer
