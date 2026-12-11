# Service catalog and customer profiles

A product with many services is rarely deployed whole. Each customer (or environment) runs a subset,
often in different versions. Two files describe that:

| File | Answers | Changes when |
|------|---------|--------------|
| `services.catalog.json` | which services exist, where their contracts are | a service is added or renamed |
| `profiles/<name>.json` | which of them one customer has, in which version, at which address | a customer is onboarded or upgraded |

Tests declare what they need with `[RequiresServices]`. A test that needs a service the selected
profile does not have is reported as **skipped with the reason**, not failed.

- [The service catalog](#the-service-catalog)
- [Customer profiles](#customer-profiles)
- [Declaring what a test needs](#declaring-what-a-test-needs)
- [Service versions and contracts](#service-versions-and-contracts)
- [Tenant and default headers](#tenant-and-default-headers)
- [Preflight](#preflight)
- [Global setup](#global-setup)
- [Project file](#project-file)
- [Troubleshooting](#troubleshooting)

---

## The service catalog

One file is the only place a service is registered. Three readers use it:

| Reader | How it finds the catalog |
|--------|--------------------------|
| .NET tests | `services.catalog.json` next to the test assembly (lowest configuration layer); another path with `TEST_CATALOG_FILE` |
| C# generator | `"catalog": "services.catalog.json"` in `generator.json` ([generators](generators.md)) |
| Python tools | `"catalog": "services.catalog.json"` in `openapi-tools.json` ([Python tooling](python-tooling.md)) |

```jsonc
{
  // paths are relative to this file; "//" comments are allowed
  "ContractsDir": "MyProduct.Clients/swagger",
  "Services": {
    "IdentityService": { "Key": "identity", "BaseUrl": "http://localhost:6000", "Contract": "identity.json", "AuthIssuer": true },
    "OrderService": {
      "Key": "orders",
      "BaseUrl": "http://localhost:6100",
      "Contract": "orders-v2.json",                              // default contract
      "Contracts": { "1.8": "orders-v1.json", "2.0": "orders-v2.json" },
      "Owner": "team-checkout",
      "HealthPath": "/health"
    },
    "BillingService": { "Key": "billing", "BaseUrl": "http://localhost:6200", "Contract": "billing.json" }
  }
}
```

The `Services` section has the same shape as `Services` in `appsettings.test.json`, so every field
can also be set or overridden there, in an environment overlay, in a profile or with
`TEST_Services__<Name>__<Field>`.

| Field | Meaning |
|-------|---------|
| `BaseUrl` | address of the service; usually overridden per environment or derived from a profile template |
| `Key` | short name used by the tooling and by `{key}` in `Profile:BaseUrlTemplate` (default: the name in lower case) |
| `Contract` | default OpenAPI file, relative to `ContractsDir` |
| `Contracts` | OpenAPI file per service version; `Version` selects one |
| `Version` | version deployed in the environment under test — normally set by the profile |
| `Enabled` | `false` removes the service from the run |
| `AuthIssuer` | the service that issues tokens (used by the Python tools) |
| `Owner` | owning team (documentation, reports) |
| `HealthPath` | path probed by the preflight check |
| `TimeoutSeconds`, `RetryCount` | per-service overrides of `DefaultTimeoutSeconds` / `RetryCount` |
| `Headers` | headers sent with every request to this service |
| `SendTenantHeader` | `false` keeps the tenant header away from this service (an external dependency) |
| `Authentication` | per-service authentication override ([authentication](authentication.md#per-service-authentication)) |
| `IgnoreCertificateErrors`, `ClientCertificate` | TLS settings ([core](core.md#tls)) |
| `Name` | label in logs and Allure (default: the key in `Services`) |

Commit contracts as JSON. The .NET side also reads YAML and OpenAPI 3.1, the Python tools read JSON
only; `apitest-gen normalize contract.yaml contract.json` converts once ([generators](generators.md#normalize)).

`ContractsDir` is read by the generator and the Python tools. The .NET tests look for contracts in
`ContractValidation:ContractsDirectory` next to the test assembly (default `swagger`), where the test
project copies them.

## Customer profiles

A profile is a configuration layer selected with `TEST_PROFILE`:

```bash
TEST_PROFILE=acme dotnet test MyProduct.Tests
```

loads `profiles/acme.json` from the test output directory (another directory: `TEST_PROFILES_DIR`).

```jsonc
// profiles/acme.json
{
  "Profile": {
    "Description": "ACME: ordering without billing",
    "Services": [ "IdentityService", "OrderService" ],          // empty or missing = the whole catalog
    "BaseUrlTemplate": "https://{key}.acme.example.com"         // {service} {key} {tenant} {profile}
  },
  "Tenant": { "HeaderName": "X-Tenant-Id", "Value": "acme" },
  "Services": {
    "OrderService": { "Version": "1.8" },                        // selects Contracts["1.8"]
    "IdentityService": { "BaseUrl": "https://login.acme.example.com" }   // explicit URL wins over the template
  }
}
```

A profile can set anything `appsettings.test.json` can. Precedence, lowest to highest:

1. `services.catalog.json`
2. `appsettings.test.json`
3. `appsettings.test.{TEST_ENVIRONMENT}.json`
4. URLs derived from `Profile:BaseUrlTemplate`
5. `profiles/{TEST_PROFILE}.json`
6. `TEST_*` environment variables, including a `.env` file

So the template replaces the URLs of the catalog and the appsettings files, and an explicit
`Services:<Name>:BaseUrl` in the profile or in a `TEST_` variable still wins.

Rules:

- **A profile that is named must exist.** `TEST_PROFILE=acmee` stops the run with
  `ProfileNotFoundException`, which lists the available profiles. A run never falls back to "test
  everything" silently.
- **Profile names** use letters, digits, `.`, `_` and `-`.
- **No profile** means every catalog service is enabled.
- **One-off selection without a file:** `TEST_Profile__Services=IdentityService,OrderService`.
- **Secrets do not belong in profiles.** Client secrets, API keys and certificate passwords come from
  `TEST_…` variables: a `.env` file locally, a secret store in CI ([scaling](../scaling.md#ci-per-customer)).

## Declaring what a test needs

```csharp
[RequiresServices("OrderService", "BillingService")]
public class InvoiceAfterOrderTests : BaseTest { ... }

[Test]
[RequiresServices("NotificationService")]             // on top of the fixture's requirements
public async Task Order_Shipped_SendsNotification() { ... }
```

The attribute goes on a fixture, a test method or the assembly (`[assembly: RequiresServices("IdentityService")]`
for a service everything depends on). It may be repeated; requirements add up.

| Situation | Result |
|-----------|--------|
| every required service is part of the run | the test runs |
| a required service is outside the profile, or `Enabled=false` | **skipped**, reason e.g. `Service 'BillingService' is not part of customer profile 'acme'.` |
| a required service was found unreachable by the preflight check in `Skip` mode | **skipped** with the probe result |
| a required name is not in the catalog | the test is **invalid** (a typo is a configuration error, not a skip) |

In fixtures derived from `BaseTest` the skip happens when the test starts. No fixture setup runs, and
the skipped tests appear in the Allure report with their reason.

Every required service also becomes an NUnit category, so a subset is one filter away:

```bash
dotnet test MyProduct.Tests --filter "TestCategory=OrderService"
dotnet test MyProduct.Tests --filter "TestCategory=OrderService&TestCategory!=BillingService"
```

### Without the attribute

A step class usually resolves its client in the constructor:

```csharp
_client = ContainerProvider.ResolveNamed<ApiClient>("BillingService");
```

For a service that is in the catalog but not part of the run this throws
`ServiceNotAvailableException`. Thrown during `OnFixtureSetUp()` / `OnFixtureSetUpAsync()`, `BaseTest`
turns it into a skip of the whole fixture. Thrown inside a test body it fails the test, and its message
names the attribute to add. Declare requirements up front: the attribute skips before any setup runs
and gives the test its category.

## Service versions and contracts

When customers run different versions of a service:

1. Commit one contract per supported version and list them under `Contracts` in the catalog.
2. Set `Services:<Name>:Version` in each profile.
3. Contract validation then checks responses against the contract of the deployed version
   (`ServiceCatalog.GetContractFile`); without a matching entry the default `Contract` is used and
   `ServiceCatalog.Validate()` reports the gap.
4. Limit tests of version-specific behaviour:

```csharp
[RequiresServiceVersion("OrderService", MinVersion = "2.0")]
public async Task CreateOrder_WithGiftCard_ReturnsCreated() { ... }

[RequiresServiceVersion("OrderService", MaxVersion = "1.9")]
public async Task CreateOrder_LegacyPayload_ReturnsCreated() { ... }
```

Bounds are inclusive. Versions compare segment by segment (`2.10` is newer than `2.9`, `v2` equals
`2.0`). A test runs when no version is configured for the service. `[RequiresServiceVersion]` implies
`[RequiresServices]` for that service.

Builders and scaffolds are generated from the default `Contract`. The versioned `Contracts` are used
at run time, for validation.

## Tenant and default headers

```jsonc
{
  "Tenant": { "HeaderName": "X-Tenant-Id", "Value": "acme" },     // sent when Value is set
  "DefaultHeaders": { "X-Client": "api-tests" },                  // every service
  "CorrelationIdHeader": "X-Correlation-Id",                      // fresh GUID per request
  "Services": { "OrderService": { "Headers": { "X-Api-Version": "2" } } }
}
```

A header set on the request wins over a configured one. Per request:

```csharp
RequestFactory.Get("/api/orders").WithTenant("other-tenant");     // cross-tenant isolation test
RequestFactory.Get("/api/orders").WithoutTenant();
RequestFactory.Get("/api/orders").WithoutDefaultHeader("X-Api-Version");
RequestFactory.Get("/api/orders").WithoutDefaultHeaders();         // also drops tenant and correlation id
```

The tenant header is also sent with the OAuth2 token request and with preflight probes.

## Preflight

One probe per enabled service before the first test turns "the environment is down" into one clear
line instead of hundreds of failed tests.

```jsonc
"Preflight": { "Mode": "Skip", "HealthPath": "/health", "TimeoutSeconds": 5 }
```

| Mode | Behaviour |
|------|-----------|
| `Off` (default) | no probes |
| `Report` | the result is logged; the run continues |
| `Skip` | tests that declare an unreachable service with `[RequiresServices]` are skipped |
| `Fail` | the run stops with `PreflightFailedException` before the first test |

A service counts as reachable when it answers with any status below 500. A 401 or 404 on the probe
path still proves it is up.

## Global setup

```csharp
[OneTimeSetUp]
public async Task RunBeforeAllTests()
{
    var config = ConfigurationProvider.Current;
    Log.Information("{Sources}", ConfigurationProvider.Sources.Describe());   // which files were found

    var catalog = ServiceCatalog.Current;
    catalog.EnsureValid();                                                     // typos, missing URLs, duplicate keys
    Log.Information("{Services}", catalog.Describe());

    ContainerProvider.Initialize(b => b.RegisterModule(new ApiClientModule(config)));
    await ServicePreflight.RunAsync();
    ContractValidation.EnableFromConfiguration();
}
```

The log of a run then starts with what is under test:

```
Configuration sources (lowest to highest precedence):
  [x] catalog     .../services.catalog.json
  [x] settings    .../appsettings.test.json
  [ ] environment .../appsettings.test.Staging.json  (TEST_ENVIRONMENT=Staging but the file does not exist - no overlay applied)
  [x] profile     .../profiles/acme.json  (TEST_PROFILE=acme)
  [x] variables   TEST_*  (.env: /repo/.env)
Services: 2 of 3 enabled for customer profile 'acme'
  [ ] BillingService  (NotInProfile)
  [x] IdentityService  https://login.acme.example.com
  [x] OrderService v1.8  https://orders.acme.example.com
```

`ConfigurationProvider.Sources.Missing` lists sources that were asked for but not found. Log them as
warnings: a missing overlay is the usual reason for a run that tests `localhost` by accident.

## Project file

The catalog, the profiles and the overlays have to reach the test output directory:

```xml
<ItemGroup>
  <Content Include="appsettings.test*.json" CopyToOutputDirectory="PreserveNewest" />
  <Content Include="..\services.catalog.json" Link="services.catalog.json" CopyToOutputDirectory="PreserveNewest" />
  <Content Include="..\profiles\*.json" LinkBase="profiles" CopyToOutputDirectory="PreserveNewest" />
  <Content Include="..\MyProduct.Clients\swagger\*" LinkBase="swagger" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## Troubleshooting

| Symptom | Cause |
|---------|-------|
| `Customer profile 'x' was not found` | typo in `TEST_PROFILE`, or `profiles/*.json` is not copied to the output |
| every test of a fixture is skipped | the fixture requires a service outside the profile — the skip reason names it |
| test is invalid: `Service 'X' is not in the service catalog` | typo in `[RequiresServices]`, or the service is not registered |
| `Service 'X' is enabled but has no BaseUrl` | no URL in the catalog, the profile, a `TEST_` variable or the template |
| the run tests `localhost` | the environment overlay was not found — check the configuration sources at the top of the log |
| contract violations only for one customer | the profile's `Version` has no entry under `Contracts` — the default contract is used |

## See also

- [Running at scale](../scaling.md) — repository layout, ownership, CI per customer
- [Core reference](core.md) · [Authentication](authentication.md) · [Contract validation](contracts.md)
- The demo shop's [`services.catalog.json`](../../examples/demo-shop/api-tests/services.catalog.json)
  and [`profiles/catalog-only.json`](../../examples/demo-shop/api-tests/profiles/catalog-only.json)
