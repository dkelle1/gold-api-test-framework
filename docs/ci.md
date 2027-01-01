# Continuous integration

The repository ships three GitHub Actions workflows and a Jenkins pipeline.

| File | Purpose |
|------|---------|
| `.github/workflows/tests.yml` | everything in this repository, on every pull request |
| `.github/workflows/api-tests.yml` | **reusable**: one test project for one customer profile / environment — the one a product calls |
| `.github/workflows/release.yml` | builds and publishes the framework packages |
| `Jenkinsfile` | the same checks as `tests.yml` on a Docker-capable agent |

- [GitHub Actions — `tests.yml`](#github-actions--githubworkflowstestsyml)
- [Reusable workflow — `api-tests.yml`](#reusable-workflow--githubworkflowsapi-testsyml)
- [Release](#release)
- [Jenkins](#jenkins--jenkinsfile)
- [Configuration in CI](#configuration-in-ci)
- [Running your own product's tests in CI](#running-your-own-products-tests-in-ci)

## GitHub Actions — `.github/workflows/tests.yml`

Triggers: every pull request and push to `develop`, plus **manual runs** (Actions → *Tests* →
*Run workflow*) with two inputs: an NUnit `filter` for the example suite
(e.g. `FullyQualifiedName~EndToEnd`) and whether to run the live smoke checks.

| Job (id) | Steps | Needs Docker |
|----------|-------|--------------|
| **Build, framework unit tests & generated code** (`unit`) | build the solution · `ApiTestFramework.Framework.Tests` · Python tooling unit tests · **generated code is up to date** · `dotnet pack` of the framework projects · Python smoke runner against the in-memory mock | no |
| **Example API tests (demo-shop stack)** (`integration`) | `docker compose up --wait` (SQL Server, Redis, 3 services) · contract drift report (live services vs committed contracts) · `DemoShop.Tests` (API + e2e) · smoke & contract checks against the live stack (`--role Admin`) · Allure HTML report | yes |
| **Customer profile** (`profiles`) | calls the reusable workflow for the profile `catalog-only`: the same suite for a customer without the order service. Tests of that service must be skipped, not failed (`expect-skipped`) | yes |

Each run publishes a Markdown summary (totals and failed test names, from TRX via
[`scripts/ci/trx-summary.py`](../scripts/ci/trx-summary.py)) and uploads artifacts:

| Artifact | Contents |
|----------|----------|
| `unit-test-results` | framework TRX, mock smoke report, the packed `.nupkg` files |
| **`allure-report`** | the Allure report as **one self-contained `index.html`** (attachments embedded) — unzip and open it in a browser, no server or Allure CLI needed; the run summary links to it |
| `integration-test-results` | example TRX, raw `allure-results/`, `contract-coverage/` (also appended to the run summary), smoke JSON, `contract-drift.json` and `live-swagger/` (what the running services expose, compared with the curated contracts), `service-logs.txt` |
| `api-tests-<profile>` | results of the profile run: TRX, single-file Allure report, service logs |

The contract drift step is informational (`--fail-on none`): the committed contracts are curated and
more precise than what the services emit. Use `--fail-on breaking` against a deployment whose contract
must match.

### The "generated code is up to date" gate

Generated output is deterministic, so every generator has a `--check` mode: it writes nothing and
exits 1 when a generated file is missing, different or left over. The gate runs

```bash
dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- --config <generator.json> --check
python tools/generate_collections.py --check
python tools/generate_k6.py --check
```

for the example's `generator.json` and for the generator fixture of the framework's own tests. If the
gate fails, regenerate locally and commit the result:

```bash
./examples/demo-shop/api-tests/scripts/regenerate-all.sh        # Windows: regenerate-all.ps1
```

### Protecting the branch

Make the jobs required status checks of `develop` (Settings → Branches → branch protection rule),
so nothing merges without passing the whole suite.

## Reusable workflow — `.github/workflows/api-tests.yml`

Runs one test project against one deployment, optionally for one customer profile. It contains no
product-specific step and uses no script of this repository, so another repository can call it:

```yaml
jobs:
  api-tests:
    strategy:
      fail-fast: false
      matrix:
        include:
          - { profile: acme,   environment: Staging }
          - { profile: globex, environment: Staging }
    uses: <owner>/<repo>/.github/workflows/api-tests.yml@<tag>     # same repository: ./.github/workflows/api-tests.yml
    with:
      test-project: tests/MyProduct.Tests/MyProduct.Tests.csproj
      profile: ${{ matrix.profile }}
      environment: ${{ matrix.environment }}
    secrets:
      TEST_ENV_FILE: ${{ secrets[format('ENV_{0}', matrix.profile)] }}
```

| Input | Default | Meaning |
|-------|---------|---------|
| `test-project` | — (required) | the `.csproj` to run |
| `solution` | the test project | what to build first |
| `profile` | empty | customer profile (`TEST_PROFILE`); empty = the whole catalog |
| `environment` | empty | deployment (`TEST_ENVIRONMENT`) |
| `filter` | empty | NUnit filter, e.g. `TestCategory=OrderService` |
| `compose-file` | empty | docker compose file started before and removed after the run; empty = an already running deployment |
| `github-environment` | empty | GitHub environment of the job (approvals, environment-scoped secrets) |
| `runs-on` | `ubuntu-latest` | runner label — a self-hosted runner when the deployment is only reachable from your network |
| `dotnet-version` | `8.0.x` | SDK version |
| `timeout-minutes` | `45` | job timeout |
| `allure-report` | `true` | build and upload a single-file Allure report |
| `expect-skipped` | `false` | fail when no test was skipped — a guard for profile runs that must leave services out |

| Secret | Meaning |
|--------|---------|
| `TEST_ENV_FILE` | content of a `.env` file for this run (`TEST_…` settings and credentials). The workflow writes it to a file outside the workspace and points `TEST_ENV_FILE` at it |

Each run writes a summary (total, passed, failed, skipped) and uploads the artifact
`api-tests-<profile>-<environment>`. How to organize a matrix of customers: [scaling.md](scaling.md#ci-per-customer).

## Release

`.github/workflows/release.yml` builds the solution, runs the framework unit tests and packs

| Package | Contents |
|---------|----------|
| `ApiTestFramework.Core` | runtime: configuration, clients, authentication, assertions, `BaseTest` |
| `ApiTestFramework.Contracts` | contract validation |
| `ApiTestFramework.OpenApi` | the generator library |
| `ApiTestFramework.Generator.Cli` | the generator as a .NET tool (`apitest-gen`) |

- **Trigger:** a tag `vX.Y.Z` (or `vX.Y.Z-rc.1`), or a manual run with a version.
- **Publishing:** only when the repository variable `NUGET_SOURCE` is set (the v3 index URL of your
  feed), with the secret `NUGET_API_KEY`. Without the variable the packages are attached to the run.
- **Version:** all packages share `VersionPrefix` in `framework/Directory.Build.props`; dependency
  versions are in `framework/Directory.Packages.props`.

Release steps: [CONTRIBUTING.md](../CONTRIBUTING.md#releasing).

## Jenkins — `Jenkinsfile`

Same shape on a Docker-capable agent: build → `docker compose up --wait` (with
`COMPOSE_FILE=examples/demo-shop/docker-compose.yml` and a per-build `COMPOSE_PROJECT_NAME`) →
framework tests + example tests in an SDK container joined to the compose network → Allure +
JUnit publishing → `docker compose down -v`.

| Parameter | Meaning |
|-----------|---------|
| `AGENT_LABEL` | agent to run on (default `built-in`) — set a dedicated agent when several teams or customer networks are involved |
| `PROFILE` | customer profile for the example suite (`TEST_PROFILE`); empty = the whole catalog |
| `FILTER` | NUnit filter for the example suite, e.g. `TestCategory=OrderService` |

Inside the compose network the tests address services by name, overriding the localhost URLs from
the service catalog:

```bash
export TEST_Services__AuthService__BaseUrl=http://auth-service:8080
export TEST_Services__ProductService__BaseUrl=http://product-service:8080
export TEST_Services__OrderService__BaseUrl=http://order-service:8080
```

## Configuration in CI

`tests.yml` needs no `.env`: the defaults in the service catalog and `appsettings.test.json` match
the compose stack. To point a run somewhere else, set the same keys as environment variables or
repository secrets in the workflow (`TEST_Services__OrderService__BaseUrl`,
`TEST_Authentication__OAuth2__ClientSecret`, …) — they take precedence over any `.env`. Locally, put
the same keys into `.env` ([`.env.example`](../.env.example)).

For many customers, one secret per customer holding a whole `.env` file is easier to manage than one
secret per setting; the reusable workflow takes it as `TEST_ENV_FILE`.

## Running your own product's tests in CI

On GitHub Actions call the [reusable workflow](#reusable-workflow--githubworkflowsapi-testsyml).
Elsewhere the framework needs nothing CI-specific:

```bash
TEST_PROFILE=acme TEST_ENVIRONMENT=Staging \
  dotnet test path/to/MyProduct.Tests --logger "trx;LogFileName=results.trx"
```

- Select the customer with `TEST_PROFILE=<name>` (loads `profiles/<name>.json`; a missing file stops
  the run) and the environment with `TEST_ENVIRONMENT=<name>` (loads `appsettings.test.<name>.json`),
  or set individual `TEST_...` variables.
- Keep the generated code honest: run the generator and the Python generators with `--check`.
- Pass secrets as `TEST_Authentication__...` variables from the CI secret store.
- Collect Allure results from `bin/<Configuration>/net8.0/allure-results` (Allure.NUnit 2.12
  ignores `ALLURE_RESULTS_DIRECTORY`).
- Keep `RetryCount` at 0 for API suites; consider `TEST_RetryCount=2` for e2e runs against shared
  environments.
