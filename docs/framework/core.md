# ApiTestFramework.Core — reference

`framework/src/ApiTestFramework.Core` is everything a test needs at runtime: configuration,
named HTTP clients, a fluent request builder, authentication, assertions, Allure logging and
the `BaseTest` lifecycle. It contains no knowledge of any concrete service.

- [Configuration](#configuration)
- [Clients and dependency injection](#clients-and-dependency-injection)
- [Building and sending requests](#building-and-sending-requests)
- [Timeouts and retries](#timeouts-and-retries)
- [JSON serialization](#json-serialization)
- [TLS](#tls)
- [Assertions](#assertions)
- [Allure reporting and logging](#allure-reporting-and-logging)
- [Test lifecycle — `BaseTest`](#test-lifecycle--basetest)
- [Response validators](#response-validators)
- [Waiting for eventual consistency](#waiting-for-eventual-consistency)
- [Service catalog and customer profiles](catalog-and-profiles.md), [authentication](authentication.md)
  and [contract validation](contracts.md) (separate pages)

---

## Configuration

`ConfigurationProvider` builds an `IConfiguration` from, in order of precedence (last wins):

1. `services.catalog.json` next to the test assembly (optional; another path: `TEST_CATALOG_FILE`),
2. `appsettings.test.json` next to the test assembly (**required** — the defaults),
3. `appsettings.test.{TEST_ENVIRONMENT}.json` (optional; `TEST_ENVIRONMENT` defaults to `Development`),
4. the customer profile `profiles/{TEST_PROFILE}.json` (**required once `TEST_PROFILE` is set**),
5. environment variables prefixed with `TEST_` (`__` separates sections) — **including the values of a
   `.env` file**; variables set in the real environment win over the file.

The catalog and profiles are described in [catalog-and-profiles.md](catalog-and-profiles.md).

`ConfigurationProvider.Sources.Describe()` lists these layers and whether each was found. Log it at
the start of a run: an overlay that is named in `TEST_ENVIRONMENT` but not copied to the output
directory is reported there instead of silently leaving the defaults in place.

| Member | Use |
|--------|-----|
| `ConfigurationProvider.Current` | the bound `TestConfiguration`, cached for the process |
| `GetTestConfiguration()` | a fresh copy you may modify |
| `Sources` | the layers the configuration was built from (`Describe()`, `Missing`) |
| `Load(ConfigurationLoadOptions)` | builds a configuration from explicit options without touching the process-wide one |
| `Use(configuration)` / `Reset()` | replace or drop the process-wide configuration |

### `.env`

Everything can be set in one git-ignored `.env` file; the repository root has a complete, commented
template: [`.env.example`](../../.env.example) (`cp .env.example .env`). `DotEnv` loads it before the
configuration is built:

- **which file:** the path in `TEST_ENV_FILE`, otherwise the nearest `.env` walking up from the test
  assembly directory (so the repository root's `.env` is found);
- **keys:** exactly the environment-variable names — `TEST_Services__OrderService__BaseUrl=…`,
  `TEST_Identities__0__Name=admin`, `TEST_Authentication__OAuth2__ClientSecret=…`;
- **syntax:** `KEY=value`, `#` comments, optional `export`, `"double"` (with `\n` escapes) or
  `'single'` quotes, trailing ` # comment` on unquoted values;
- **precedence:** a variable already present in the environment (CI secret, `$env:` override) is not
  replaced — so the same suite runs from `.env` locally and from secrets in CI.

`DotEnv.LoadedFrom` / `LoadedKeys` tell which file and keys were applied (values are never logged).
The Python tools read the same file ([python-tooling.md](python-tooling.md#configuration--openapi-toolsjson)).

The result binds to `TestConfiguration`:

```jsonc
{
  "Services": {                       // usually from services.catalog.json; one named ApiClient per entry
    "OrderService": {
      "BaseUrl": "http://localhost:5200",
      "Name": "Orders",               // label in logs/Allure (default: the key)
      "TimeoutSeconds": 60,           // per-service overrides of the two defaults below
      "RetryCount": 2,
      "Headers": { "X-Api-Version": "2" }
    }
  },
  "Profile": { "Services": [] },      // set by profiles/<TEST_PROFILE>.json
  "Tenant": { "HeaderName": "X-Tenant-Id", "Value": "" },   // sent when Value is set
  "DefaultHeaders": {},               // sent to every service
  "CorrelationIdHeader": "",          // e.g. "X-Correlation-Id": a fresh GUID per request
  "Identities": [                     // optional; your GlobalSetup decides what to do with them
    { "Name": "admin", "Role": "Admin" }
  ],
  "Authentication": { "Mode": "SessionToken" },   // see authentication.md
  "Serialization": { "EnumsAsStrings": false, "IgnoreNullValues": false, "NamingPolicy": "CamelCase" },
  "Reporting": { "MaskSecrets": true, "Attachments": "All", "MaxBodyChars": 0 },
  "Preflight": { "Mode": "Off", "HealthPath": "", "TimeoutSeconds": 5 },
  "CleanupFailureMode": "Log",        // Log | Warn | Fail
  "IgnoreCertificateErrors": false,
  "DefaultTimeoutSeconds": 30,        // per-request timeout of every ApiClient
  "RetryCount": 0,                    // transient-failure retries (0 = off)
  "Environment": "Development"        // free-form label, logged by the example GlobalSetup
}
```

Every per-service field is listed in
[catalog-and-profiles.md](catalog-and-profiles.md#the-service-catalog).

| Override | Example |
|----------|---------|
| Service URL in CI | `TEST_Services__OrderService__BaseUrl=http://order-service:8080` |
| Leave a service out | `TEST_Services__OrderService__Enabled=false` |
| Customer | `TEST_PROFILE=acme` → loads `profiles/acme.json` |
| Secret | `TEST_Authentication__OAuth2__ClientSecret=...` |
| Environment file | `TEST_ENVIRONMENT=Staging` → loads `appsettings.test.Staging.json` |

Lists are overridden by index: `TEST_Identities__0__Role=Admin` changes the first entry and leaves the
others as they are. `Profile:Services` also accepts one comma-separated value
(`TEST_Profile__Services=A,B`).

> `Identities` and `Environment` are conventions used by the consumer's `GlobalSetup`; the framework
> itself does not act on them.

## Clients and dependency injection

`ContainerProvider` is a static facade over an Autofac container that your `[SetUpFixture]`
initializes once:

```csharp
var config = ConfigurationProvider.GetTestConfiguration();
ContainerProvider.Initialize(builder => builder.RegisterModule(new ApiClientModule(config)));
```

`ApiClientModule` registers, for every entry of `Services`, a singleton `ApiClient` named after
the entry key, plus the `TestConfiguration` and the `ServiceCatalog`. Clients are created on first
use. Resolve a client by name (case-insensitive):

```csharp
var orders = ContainerProvider.ResolveNamed<ApiClient>("OrderService");
```

| The name is… | `ResolveNamed` |
|--------------|----------------|
| an enabled service | returns the client |
| in the catalog but not part of the run (customer profile, `Enabled=false`, unreachable in preflight `Skip` mode) | throws `ServiceNotAvailableException` — in fixture setup `BaseTest` reports the tests as skipped |
| not in the catalog | throws `InvalidOperationException` listing the known services |
| enabled but without a `BaseUrl` | throws `InvalidOperationException` naming the setting to add |

Each client is built from `ApiClientOptions.FromConfiguration(config, service)`: per-service values
where set, the global defaults otherwise. For a client outside the catalog construct the options
yourself:

```csharp
var client = new ApiClient(new ApiClientOptions
{
    BaseUrl = "https://partner.example.com",
    ServiceName = "Partner",
    TimeoutSeconds = 10,
    DefaultHeaders = new Dictionary<string, string> { ["X-Client"] = "api-tests" },
    ConfigureRestClient = options => options.FollowRedirects = false   // last word on the RestSharp options
});
```

You can register your own components in the same `Initialize` callback. Dispose the container in
`[OneTimeTearDown]` with `ContainerProvider.Dispose()`.

## Building and sending requests

`ApiClient` wraps a RestSharp client bound to one base URL:

| Method | Returns |
|--------|---------|
| `SendAsync(RequestBuilder)` | `RestResponse` |
| `SendAsync<T>(RequestBuilder)` | `RestResponse<T>` (JSON deserialized into `T`) |
| `ExecuteAsync(RestRequest)` / `ExecuteAsync<T>(RestRequest)` | same, for a hand-made `RestRequest` (e.g. multipart uploads) |

Responses are returned for **every** status code — nothing throws on 4xx/5xx, so negative tests
assert the status themselves.

`RequestFactory` covers the common shapes; `RequestBuilder` gives full control:

```csharp
// shortcuts
RequestFactory.Get("/api/orders");
RequestFactory.Post("/api/orders", body);          // also Put, Patch, Delete

// full builder
RequestBuilder.Create()
    .WithMethod(Method.Get)
    .WithPath("/api/orders/customer/{email}")
    .WithPathSegment("email", "jane@example.com")   // replaces {email}, percent-encoded
    .WithQueryParameter("page", "2")                // sets (replaces) a parameter
    .AddQueryParameter("tag", "a")                  // repeatable: ?tag=a&tag=b
    .AddQueryParameter("tag", "b")
    .WithHeader("X-Correlation-Id", "abc")
    .WithTimeout(10)                                // seconds, this request only
    .WithBody(body)                                 // serialized as JSON
    .WithContentType("application/merge-patch+json");
```

Path segment values are percent-encoded, so `a/b` or `50%` cannot change the route. Characters that
are legal in a segment (`@`, `:`, `-`, …) stay readable. `WithPathSegment(name, value, encode: false)`
inserts a value as it is.

Authentication per request — `.AsIdentity("admin")`, `.WithBearerToken(raw)`, `.WithoutAuth()` —
is described in [authentication.md](authentication.md#per-request-control).

Configured headers (`DefaultHeaders`, `Services:<Name>:Headers`, the tenant header, the correlation id)
are added when the client sends the request. A header set on the request wins. Per request:
`.WithTenant("other")`, `.WithoutTenant()`, `.WithoutDefaultHeader("X-Api-Version")`,
`.WithoutDefaultHeaders()` — see
[catalog-and-profiles.md](catalog-and-profiles.md#tenant-and-default-headers).

Keep route templates in the consumer project as constants (the example uses
`DemoShop.Clients.ProductServiceRoutes`), so a renamed route is a one-line change.

## Timeouts and retries

- **Timeout:** `DefaultTimeoutSeconds` applies to every client, `Services:<Name>:TimeoutSeconds` to
  one service; `RequestBuilder.WithTimeout(s)` overrides both for one request.
- **Retries:** with `RetryCount > 0` (or `Services:<Name>:RetryCount`), `ApiClient` retries transient
  failures with exponential back-off (200 ms, 400 ms, 800 ms, …). The final response is returned and
  attached to Allure; every retry is logged as a warning.

| Method | Retried on |
|--------|-----------|
| GET, HEAD, OPTIONS, PUT, DELETE (idempotent) | network errors, timeouts, 5xx |
| POST, PATCH | only when **no HTTP response** was received (e.g. connection refused) — a 5xx or timeout may mean the change was applied |
| any | **429 Too Many Requests** — after the time in `Retry-After` (seconds or an HTTP date, at most `ApiClientOptions.MaxRetryAfterSeconds`, default 30 s) |
| any | other 4xx responses are never retried |

`RequestBuilder.WithoutRetry()` sends a request exactly once whatever the retry count — for tests that
expect the failure itself (rate limiting, fault injection).

Keep `RetryCount` at `0` for suites that assert on 5xx behaviour; raise it (e.g. `TEST_RetryCount=2`)
for e2e runs against shared, flaky environments.

## JSON serialization

Request and response bodies use System.Text.Json with web defaults (camelCase, case-insensitive
reading). The `Serialization` section adjusts them for every client:

| Setting | Effect |
|---------|--------|
| `EnumsAsStrings` | enums are written and read as strings (`"Pending"`) instead of numbers |
| `IgnoreNullValues` | null properties are left out of request bodies |
| `NamingPolicy` | `CamelCase` (default), `SnakeCase`, `KebabCase` or `None` (names as declared) |

For anything else, such as custom converters:

```csharp
ApiJson.Configure(options => options.Converters.Add(new MyDateConverter()));    // every client; global setup
new ApiClientOptions { JsonOptions = new JsonSerializerOptions(...) };          // one client
```

DTOs generated by NSwag must be generated for System.Text.Json (`"jsonLibrary": "SystemTextJson"` in
the `.nswag` file); Newtonsoft attributes are ignored by this serializer.

## TLS

| Setting | Effect |
|---------|--------|
| `IgnoreCertificateErrors`, `Services:<Name>:IgnoreCertificateErrors` | accept any server certificate — for self-signed test environments only |
| `Services:<Name>:ClientCertificate:Path` / `Password` | PFX/PKCS#12 client certificate for mutual TLS; the path is relative to the test assembly directory |

Keep the certificate password in the environment (`TEST_Services__<Name>__ClientCertificate__Password`).

## Assertions

Extension methods on RestSharp responses (`ApiTestFramework.Core.Assertions`). On failure they
attach a readable summary of the response to Allure before throwing.

| Method | Checks |
|--------|--------|
| `ShouldHaveStatusCode(HttpStatusCode)` | exact status (generic and non-generic responses) |
| `ShouldBeSuccessful()` | 2xx |
| `ShouldHaveData()` | body deserialized to non-null `T`; **returns `T`** |
| `ShouldHaveContent()` | non-empty raw body |
| `ShouldMatchDto(expected, label, config?)` | deep structural equality (FluentAssertions `BeEquivalentTo`), both sides attached to Allure |
| `ShouldMatchDtoExcluding(expected, params paths)` | same, ignoring server-generated members such as `"Id"` or `"Audit.CreatedAt"` |

```csharp
var response = await steps.GetProductAsync(id);
var product = response.ShouldHaveStatusCode(HttpStatusCode.OK).ShouldHaveData();
product.Price.Amount.Should().Be(19.99m);
```

## Allure reporting and logging

Every `ApiClient` call attaches the request (method, URL, headers, query, body as JSON) and the
response (status, headers, pretty-printed body) to the current Allure step. Steps marked with
`[AllureStep("...")]` become nested steps in the report. `AllureRequestLogger` also exposes
`AttachJson`, `AttachText`, `AttachDtoComparison` and `AttachFailureSummary` for custom attachments.

The `Reporting` section controls what ends up in the report:

| Setting | Default | Effect |
|---------|---------|--------|
| `MaskSecrets` | `true` | credentials are replaced with `***`: the headers `Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`, `Api-Key`, `X-Auth-Token` and the header of the active authentication provider; JSON properties and query parameters such as `password`, `secret`, `clientSecret`, `token`, `accessToken`, `refreshToken`, `apiKey` (names compared without case, `_` and `-`) |
| `SensitiveHeaders`, `SensitiveFields` | empty | additional names to mask |
| `Attachments` | `All` | `OnFailure` keeps request/response attachments only for tests that did not pass; `None` attaches nothing |
| `MaxBodyChars` | `0` (unlimited) | longer bodies are truncated in attachments |

> Masking covers what the framework attaches. A token that a test logs or attaches itself is not
> masked, and response data can be confidential for other reasons. Treat reports from customer
> environments accordingly.

`Allure.NUnit` 2.12 writes results next to the test assembly
(`bin/<Configuration>/net8.0/allure-results`); the CI pipelines copy them to the workspace —
see [CI](../ci.md). Locally: `allure serve <that folder>`, or
`allure generate <that folder> -o allure-report --single-file` for one self-contained HTML file.

Logging uses Serilog's static `Log`. Configure `Log.Logger` in your `GlobalSetup`; `BaseTest`
logs fixture and test start/finish with the test name.

## Test lifecycle — `BaseTest`

Inherit every fixture from `BaseTest` (it also applies `[AllureNUnit]`).

```csharp
public class OrderTests : BaseTest
{
    private OrderServiceSteps _orders = null!;

    // Fixture setup goes here — not into your own [OneTimeSetUp]
    protected override void OnFixtureSetUp() => _orders = new OrderServiceSteps();

    [Test]
    public async Task Something()
    {
        var order = await _orders.CreateOrderAsync(request);
        RegisterCleanup(() => _orders.DeleteOrderAsync(order.Id));   // runs in TearDown
        // ...
    }
}
```

| Hook | Behaviour |
|------|-----------|
| `OnFixtureSetUp()` | Called from BaseTest's `[OneTimeSetUp]`. If it throws, every test of the fixture is reported as **broken** in Allure with the root cause, and test bodies do not run. (A throwing plain `[OneTimeSetUp]` makes the tests disappear from the Allure report.) |
| `OnFixtureSetUpAsync()` | Async counterpart, runs after `OnFixtureSetUp()` — for fixture data created through the API. |
| `SetUp()` / `TearDown()` | Virtual; call `base.` when overriding. |
| `RegisterCleanup(Func<Task>)` | Called from a test it runs after that test, whatever the outcome; called from fixture setup it runs once after the last test of the fixture. **LIFO** order; a failing action does not stop the others. |
| `OneTimeTearDown()` | Virtual; logs fixture end. |
| `Logger` | Serilog logger scoped to the fixture type. |

**Skipped instead of failed.** A fixture or test marked `[RequiresServices("X")]` is skipped with the
reason when service `X` is not part of the run; so is a fixture whose setup throws
`ServiceNotAvailableException`. See
[catalog-and-profiles.md](catalog-and-profiles.md#declaring-what-a-test-needs).

**Failed cleanup.** `CleanupFailureMode` decides what happens when a cleanup action throws:

| Mode | Result |
|------|--------|
| `Log` (default) | a warning in the log and a `CLEANUP FAILURES` attachment; the test result is unchanged |
| `Warn` | the test gets an NUnit warning |
| `Fail` | the test fails with `CleanupFailedException` |

Use `Warn` or `Fail` in shared environments, where data left behind accumulates.

**Parallelism.** Fixtures run sequentially by default. Cleanup actions are tracked per test, so
`[assembly: Parallelizable(ParallelScope.Fixtures)]` is safe for fixtures that do not change global
state (`TokenProvider`'s default token, `AuthenticationContext`, `ApiJson`, `ContractValidation`).
Recipe and limits: [scaling.md](../scaling.md#parallel-execution).

## Response validators

Every `ApiClient` response is passed to the validators registered in `ResponseValidators`
(`IResponseValidator`) after Allure logging. A validator that throws fails the test at that request.
[Contract validation](contracts.md) is one; register your own for other cross-cutting checks:

```csharp
public sealed class NoServerErrors : IResponseValidator
{
    public void Validate(ResponseValidationContext context)
    {
        if ((int)context.Response.StatusCode >= 500)
            throw new AssertionException($"{context.ServiceName} {context.Request.Method} {context.PathTemplate}: {(int)context.Response.StatusCode}");
    }
}

ResponseValidators.Register(new NoServerErrors());   // in the global setup
```

The context carries the service name, the request, the route template (for requests built with
`RequestBuilder`) and the response. `RequestBuilder.WithoutResponseValidation()` skips all validators
for one request.

## Waiting for eventual consistency

`Eventually` (`ApiTestFramework.Core.Waiting`) replaces `Thread.Sleep` when an effect appears
asynchronously:

| Method | Behaviour |
|--------|-----------|
| `UntilAsync(probe, condition, expectation, timeout?, pollInterval?)` | calls `probe` until `condition` holds and returns that value; probe exceptions count as "not yet" |
| `SatisfiesAsync(assertion, expectation, timeout?, pollInterval?)` | re-runs an assertion block (use FluentAssertions inside) until it passes |

Defaults: 10 s budget, 250 ms interval (`Eventually.DefaultTimeout`, `DefaultPollInterval`). A timeout
fails with an `AssertionException` naming the expectation, the attempts and the last observed value.

## See also

- [Service catalog and customer profiles](catalog-and-profiles.md) — which services a run covers
- [Contract validation](contracts.md) — every response checked against OpenAPI
- [Authentication](authentication.md) — providers, identities, per-request control
- [Generators](generators.md) — builders and test scaffolds from OpenAPI
- [Tutorial](../tutorial/README.md) — all of this used end to end
