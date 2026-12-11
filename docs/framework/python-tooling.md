# Python tooling (`tools/`)

> **Scope:** these are *supporting utilities*, not a test layer. Functional, integration and
> end-to-end tests are written in .NET (NUnit). k6 (JavaScript) is used only for load testing.
> The smoke runner is a fast diagnostic gate ("is the environment up and roughly
> contract-compliant?") that complements — never replaces — the .NET suites.

Everything is driven by the committed OpenAPI contracts; nothing is written per endpoint and the
tools know no product. Python 3.10+, standard library only (schemathesis is optional).

| Tool | Purpose |
|------|---------|
| `generate_collections.py` | Postman + Bruno collections with the token flow pre-wired |
| `generate_k6.py` | k6 load-test scripts (smoke / load / stress profiles) |
| `smoke_runner.py` | live smoke + response-contract validation against running services |
| `contract_drift.py` | committed contracts vs the live OpenAPI documents: breaking / non-breaking report |
| `run_schemathesis.py` | property-based fuzzing (needs `pip install -r tools/requirements.txt`) |
| `mock_server.py` | in-memory mock of the services, behaviour derived from the contracts |
| `openapi_common.py` | shared library: config, catalog, profiles, auth, spec parsing, example payloads |
| `tests/` | offline unit tests of the tools (`python3 -m unittest discover -s tools/tests`) |

What a run targets is resolved the same way for every tool:

```
tools config (openapi-tools.json)  ->  service catalog (services.catalog.json)
        ->  customer profile (TEST_PROFILE / --profile, optional)  ->  environment (TEST_*)
```

The catalog and the profiles are the files the .NET tests use
([catalog-and-profiles.md](catalog-and-profiles.md)); the tools read them, they do not own them.

## Configuration — `openapi-tools.json`

**Lookup.** There is no built-in default. The first match wins:

1. `--config FILE` (every tool)
2. the `OPENAPI_TOOLS_CONFIG` environment variable
3. the nearest `openapi-tools.json` at or above the current directory

No config found → exit code 2. A config that contains only `"config"` is a **redirect** to another
config (path relative to the redirecting file). The repository root has one pointing at the example
product, so `python3 tools/smoke_runner.py` works from the root; a product repository puts its own
config (or a redirect) at its root.

```jsonc
// <repo>/openapi-tools.json
{ "config": "my-product/api-tests/openapi-tools.json" }
```

**Content.** Paths are relative to the config file. Keys are read case-insensitively, and full-line
`//` comments are allowed here, in the catalog and in profiles.

```jsonc
{
  "catalog": "services.catalog.json",              // the service registry (see below)
  "collectionName": "MyProduct",                   // Postman file / collection name
  "output": {
    "collections": "../collections",               // Postman + Bruno output
    "k6": "../perf/k6",                            // k6 scripts output
    "reports": "../TestResults"                    // contract-drift.md, schemathesis JUnit XML
  },
  "exampleHints": { "currency": "EUR", "quantity": 1 },   // sample values for generated payloads
  "tenant": { "headerName": "X-Tenant-Id", "value": "acme" },   // optional default tenant
  "defaultHeaders": { "X-Api-Version": "2" },      // optional, sent with every request
  "liveSpecPath": "/swagger/v1/swagger.json",      // where services publish their OpenAPI document
  "auth": { "mode": "SessionToken" }               // optional, see Authentication (never secrets)
}
```

| Key | Default | Used by |
|-----|---------|---------|
| `catalog` | — (required, or the legacy `services` list) | all |
| `collectionName` | `ApiTests` | collections |
| `output.collections` / `output.k6` / `output.reports` | `collections` / `perf/k6` / `TestResults` | generators / drift, fuzzing |
| `exampleHints` | — | generators, smoke runner, mock |
| `tenant.headerName` / `tenant.value` | `X-Tenant-Id` / none | every tool that sends requests |
| `defaultHeaders` | none | every tool that sends requests |
| `liveSpecPath` | `/swagger/v1/swagger.json` | `contract_drift.py` |
| `auth` | `{ "mode": "SessionToken" }` | smoke runner, fuzzing, drift, mock |

**Example hints.** Generated payloads take sample values from the schema (`example`, `default`,
`enum`, `format`) and otherwise from name-based hints: a hint applies to a property whose name
*contains* the key (case-insensitive) and whose type fits the value; the longest key wins
(`stockQuantity` beats `quantity`). Product vocabulary (`currency`, `status`, …) belongs in
`exampleHints`; the code only knows `email`, `password`, `username`, `description` and `name`.

**Legacy format.** A config with `swaggerDir` and a `services` list (`key`, `name`, `swagger`,
`baseUrl`, `envVar`, `authIssuer`) instead of `catalog` still works; its `envVar` (for example
`BILLING_BASE_URL`) overrides the base URL with the highest precedence. Profiles then live in
`profiles/` next to the config. `catalog` and `services` together are an error.

## Service catalog and customer profiles

The tools read these catalog fields per service (`Services.<Name>`, insertion order = processing
order, so the token issuer and dependencies come first):

| Field | Meaning for the tools |
|-------|-----------------------|
| `Key` | short name for `--service`, file names and variables (default: the name lower-cased) |
| `BaseUrl` | default target; what the generators write |
| `Contract` | contract file below `ContractsDir` |
| `Version` + `Contracts` | `Contracts[Version]` is the effective contract when present, else `Contract` |
| `AuthIssuer` | the service whose register/login operation issues session tokens |
| `Enabled` | `false` takes the service out of every run |
| `Headers` | sent with every request to the service |
| `SendTenantHeader` | `false` = no tenant header for this service |
| `SpecPath` | path (or absolute URL) of the live OpenAPI document; default `liveSpecPath` |

A **customer profile** (`profiles/<name>.json` next to the catalog, or `TEST_PROFILES_DIR`) is
selected with `--profile NAME` or `TEST_PROFILE`. It narrows and re-targets a run:

- `Profile.Services` — the enabled set (empty or missing = whole catalog); other services are
  reported as skipped with the reason, never called.
- `Profile.BaseUrlTemplate` — `https://{key}.acme.example.com`; placeholders `{service}`, `{key}`,
  `{tenant}`, `{profile}`.
- `Tenant`, `DefaultHeaders`, `Services.<Name>` (`BaseUrl`, `Version`, `Enabled`, `Headers`, …) and
  the non-secret `Authentication` settings.

A selected profile that does not exist, or one that lists a service missing from the catalog, is an
error (exit code 2, the message lists the available profiles / known services) — a run never falls
back silently to "all services". The generators ignore profiles: they always cover the whole catalog.

### Precedence and environment overrides

| Setting | Highest → lowest |
|---------|------------------|
| Base URL | legacy `envVar` → `TEST_Services__<Name>__BaseUrl` → profile `Services.<Name>.BaseUrl` → `Profile.BaseUrlTemplate` → catalog `BaseUrl` |
| Enabled | `TEST_Services__<Name>__Enabled` → profile `Services.<Name>.Enabled` → catalog `Enabled`; then the profile's service list |
| Version | `TEST_Services__<Name>__Version` → profile → catalog |
| Tenant | `TEST_Tenant__Value` / `TEST_Tenant__HeaderName` → profile `Tenant` → config `tenant` → none |
| Headers | default headers (config → profile → `TEST_DefaultHeaders__<Header>`), then the service's `Headers` (catalog → profile → `TEST_Services__<Name>__Headers__<Header>`), then the tenant header unless one of them already sets it |

`TEST_Profile__Services` (comma-separated) and `TEST_Profile__BaseUrlTemplate` override the
profile's values, as in the .NET configuration.

**`.env`:** the tools load the same `.env` as the .NET tests (`TEST_ENV_FILE`, else the nearest
`.env` from the current directory upwards, else the repository root) without overriding real
environment variables — one `.env` line points both the C# suite and the tools at an environment.

```bash
TEST_PROFILE=acme python3 tools/smoke_runner.py --list
TEST_Services__BillingService__BaseUrl=https://billing.staging.example.com python3 tools/smoke_runner.py --service billing
```

## Authentication

The mode comes from `TEST_Authentication__Mode`, else the profile's `Authentication.Mode`, else
`auth.mode` in the tools config, else `SessionToken`. Names match the .NET side
([authentication.md](authentication.md)) and are case-insensitive.

| Mode | Credential | Settings |
|------|------------|----------|
| `SessionToken` (default) | registers a unique user on the `AuthIssuer` service and captures the token from the response (operation discovered from its contract) | `--role` / `SMOKE_ROLE` |
| `StaticToken` | an existing token | `TEST_Authentication__Token` |
| `OAuth2ClientCredentials` | `POST` token endpoint, form-encoded `grant_type=client_credentials`; the tenant header is included | `TEST_Authentication__OAuth2__TokenUrl`, or `auth.service` + `auth.tokenPath` (default `/connect/token`) = `{BaseUrl of the service}{tokenPath}`; `…__OAuth2__ClientId`, `…__ClientSecret`, `…__Scope`, `…__Audience`, `…__Headers__<Header>` |
| `ApiKey` | a key sent as-is | `TEST_Authentication__ApiKey`; header `TEST_Authentication__HeaderName` (default `X-Api-Key`) |
| `None` | nothing is sent | — |

Token modes send `<HeaderName>: <Scheme> <token>`: `TEST_Authentication__HeaderName` (default
`Authorization`) and `TEST_Authentication__Scheme` (default `Bearer`, empty = token only).
Non-secret settings may also be written in the config: `"auth": { "mode", "headerName", "scheme",
"tokenUrl", "service", "tokenPath", "clientId", "scope", "audience" }`.

**Secrets** (token, API key, client secret) are read from the environment only — a secret in
`auth` is rejected — and never appear on the console or in a report (`***`). The .NET mode `Custom`
has no Python equivalent: run the tools with `StaticToken`.

```bash
export TEST_Authentication__Mode=OAuth2ClientCredentials
export TEST_Authentication__OAuth2__TokenUrl=https://login.example.com/connect/token
export TEST_Authentication__OAuth2__ClientId=api-tests
export TEST_Authentication__OAuth2__ClientSecret=...        # CI secret
python3 tools/smoke_runner.py --profile acme --read-only
```

## Contracts: JSON, OpenAPI 3.0 and 3.1

The tools read JSON contracts. OpenAPI 3.1 documents work (`type` lists such as
`["string", "null"]`, `const`, `examples`); an operation with an explicit `security: []` is
anonymous even when the document has a global `security` requirement. A `.yaml` / `.yml` contract —
or a file that is not valid JSON — stops the tool with exit code 2 and the conversion command:

```bash
dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- normalize <input> [<output.json>]
```

## Postman / Bruno collections — `generate_collections.py`

```bash
python3 tools/generate_collections.py            # both formats
python3 tools/generate_collections.py --postman  # Postman only
python3 tools/generate_collections.py --bruno    # Bruno only
python3 tools/generate_collections.py --check    # write nothing; exit 1 when files are stale
```

Output (committed, deterministic): `<collections>/postman/<collectionName>.postman_collection.json`
+ `Local.postman_environment.json`, and `<collections>/bruno/` (open the folder in Bruno).

Pre-wired: collection-level Bearer auth reading `{{accessToken}}`; the token issuer's
register/login requests store the token automatically (unique usernames per send, so register never
409s); schema-derived bodies; path parameters as variables; one `{{<key>BaseUrl}}` variable per
service. Import → send the register request once → everything else is authorized.

Both generators always cover the **whole catalog** with the catalog's base URLs — `TEST_PROFILE`
and `TEST_*` overrides are ignored, so the output does not depend on who runs them.

## k6 load tests — `generate_k6.py`

```bash
python3 tools/generate_k6.py
python3 tools/generate_k6.py --check                            # exit 1 when scripts are stale
k6 run <k6 dir>/billing-service.js                              # smoke profile (default)
k6 run -e PROFILE=load <k6 dir>/all-services.js                 # ramp to 20 VUs
k6 run -e PROFILE=stress -e BILLING_BASE_URL=https://... <k6 dir>/billing-service.js
```

One script per service (chained CRUD: create → read → update → delete) plus `all-services.js`.
`setup()` registers a perf user on the token issuer and shares the token across VUs; **foreign keys
are seeded automatically at any nesting depth**. Thresholds fail the run at p95 ≥ 500 ms or error
rate ≥ 1 %. Without a token issuer that has a register/login operation the scripts take the token
from `k6 run -e TOKEN=<token>`. Generated collections and scripts do not send tenant or default
headers — add them in Postman/Bruno or extend the script when the target needs them.

## Smoke & contract runner — `smoke_runner.py`

```bash
python3 tools/smoke_runner.py                  # every enabled service, exit 1 on failure
python3 tools/smoke_runner.py --profile acme   # only the services of a customer profile
python3 tools/smoke_runner.py --service billing --service stock,pricing
python3 tools/smoke_runner.py --list           # print the plan, no requests
python3 tools/smoke_runner.py --read-only      # GET/HEAD/OPTIONS only
python3 tools/smoke_runner.py --json report.json
python3 tools/smoke_runner.py --role Admin     # register the smoke user with a role (or SMOKE_ROLE)
python3 tools/smoke_runner.py --no-auth-checks
```

Per run it authenticates (see above), executes every endpoint of the enabled services in CRUD
order with schema-derived payloads (chaining created ids into paths and foreign keys), asserts the
documented success code, **validates every response body against its schema** (types, enums,
non-nullable fields) and checks that protected GETs return 401 without credentials. Every request
carries the tenant header and the default / per-service headers.

- `--list` shows each operation as `[auth]` or `[anon]` and every service outside the run as
  `skipped` with the reason (not in the profile, disabled, no contract).
- `--service` takes a key or a name, may be repeated and accepts comma-separated values. The token
  issuer is exercised by the token acquisition; select it with `--service` to run its endpoints.
- `--read-only` sends only `GET` / `HEAD` / `OPTIONS` — safe against a customer environment.
  Operations that would write, and reads whose path parameters cannot be filled from existing data
  (taken from the collection responses), are **reported and counted as skipped**; skips do not
  affect the exit code. `SessionToken` would register a user, so `--read-only` refuses it (exit
  code 2) when protected operations are part of the run: use `StaticToken`,
  `OAuth2ClientCredentials`, `ApiKey` or `None`.
- `--json` writes the checks, the skips, the profile, tenant, authentication mode and the status of
  every service; credentials are masked.

## Contract drift — `contract_drift.py`

```bash
python3 tools/contract_drift.py                       # every enabled service
python3 tools/contract_drift.py --profile acme --service billing --service stock
python3 tools/contract_drift.py --fail-on any         # breaking (default) | any | none
python3 tools/contract_drift.py --save-live live-specs --json drift.json
python3 tools/contract_drift.py --allow-unreachable   # a service that is down is reported, not an error
```

For every enabled service it fetches the live OpenAPI document from `{BaseUrl}{SpecPath}` and
compares it structurally (`$ref`s resolved) with the committed contract of the configured version.
Operations are matched by method and path, ignoring parameter names.

| Breaking | Non-breaking |
|----------|--------------|
| operation removed | operation added |
| response status removed; response body schema removed | response status or body schema added |
| response property removed or type changed | response property added |
| request property / parameter removed or type changed | optional request property / parameter / body added |
| new required request property / parameter / body; existing one became required | request property / parameter / body no longer required |
| enum value removed; enum restriction added to a request | enum value added; enum restriction removed |
| request content type changed | format or nullability changed; `required` of a response property changed |
| authentication requirement added | authentication requirement removed |

Descriptions, summaries, examples, tags and operation ids are ignored. Output: a console summary
per service, the Markdown report `<reports>/contract-drift.md` (deterministic order) and, with
`--json`, a machine-readable report. `--save-live DIR` writes the fetched documents as
`<key>.live.json` for review — **the committed contract is curated and never overwritten**; copy
over by hand what you want to keep. Tenant and default headers are sent; a credential only when one
exists already (`StaticToken`, `ApiKey`, `OAuth2ClientCredentials`).

Exit code: `1` when differences at the `--fail-on` level exist, `2` when a live document cannot be
fetched (unless `--allow-unreachable`).

## Fuzzing — `run_schemathesis.py`

```bash
pip install -r tools/requirements.txt
python3 tools/run_schemathesis.py                    # every enabled service
python3 tools/run_schemathesis.py --profile acme --service billing --max-examples 200
```

Schemathesis generates boundary and malformed inputs per endpoint and checks the API never
returns 500, matches its response schemas and documented status codes. The wrapper selects the
services (catalog, profile, `--service`), maps each contract to its base URL, passes the tenant /
default / per-service headers and the credential of the configured authentication mode, and writes
JUnit XML to `<reports>/schemathesis/`. Exit code 2 when schemathesis is not installed.

## Mock server — `mock_server.py`

```bash
python3 tools/mock_server.py                 # every enabled service on the port of its base URL
python3 tools/mock_server.py --profile acme --service billing
TEST_Services__BillingService__BaseUrl=http://localhost:6100 python3 tools/mock_server.py
```

Behaviour comes from the contracts: 401 without the credential header on protected operations,
in-memory CRUD with incrementing ids, schema-conformant responses echoing the request. Roles and
cross-service rules are **not** enforced. Use it to develop collections, k6 scripts or new tooling
without the real stack; the smoke runner passes against it (the CI unit job does exactly this).

Each mock listens on `127.0.0.1` at the port of the service's effective base URL (a path in the
base URL becomes the route prefix), so the same `TEST_Services__<Name>__BaseUrl` moves the mock and
the tool that calls it. Services outside the profile are not served. A base URL that is not local,
two services resolving to the same port, or a port that is already in use stop the mock with exit
code 2 and a message naming the variable to set. Once every service is listening it prints one
`[mock] ready` line.

## Exit codes

| Code | Meaning |
|------|---------|
| `0` | success (skipped services / operations do not count as failures) |
| `1` | the tool ran and found something: failed checks, stale generated files, drift, fuzzing findings |
| `2` | usage, configuration or environment error: no config, unknown profile or service, YAML contract, missing credential, port conflict, unreachable live document |

## Keeping generated artifacts fresh

The committed contracts are the source of truth. After a contract change:

```bash
python3 tools/generate_collections.py && python3 tools/generate_k6.py
```

CI runs both generators with `--check` and fails when a committed collection or k6 script is
missing or differs, or when the Bruno folder holds a file that is no longer generated
([CI](../ci.md)). `--check` writes nothing and needs no output paths — they come from the config.
Line endings are ignored, so a CRLF checkout is not stale.

## Tests of the tools

```bash
python3 -m unittest discover -s tools/tests -v
```

Standard-library `unittest`, offline: every test builds its own config, catalog, profiles and
contracts in a temporary directory and talks only to `http.server` stubs on `127.0.0.1` with an
ephemeral port. A change to a tool comes with a test there.
