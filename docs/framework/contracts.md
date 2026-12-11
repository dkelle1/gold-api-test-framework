# Contract validation — every response checked against OpenAPI

`framework/src/ApiTestFramework.Contracts` checks API responses against the committed OpenAPI
contracts: the **operation** must be documented, the **status code** must be documented for it, and
the **body** must match the documented schema (or be empty when no body is documented).

Typed deserialization cannot do this: a DTO silently ignores extra fields, fills in missing ones with
defaults and happily accepts an enum as a number when the contract says string. The validator does
not — and once enabled it turns **every existing API and e2e test into a contract test** without
writing a line of test code.

- [Enabling it](#enabling-it)
- [Contracts per service version](#contracts-per-service-version)
- [Modes](#modes)
- [What is checked](#what-is-checked)
- [Explicit assertion](#explicit-assertion)
- [Opting a request out](#opting-a-request-out)
- [Coverage report](#coverage-report)
- [Limits](#limits)

---

## Enabling it

1. Reference `ApiTestFramework.Contracts` from the test project and copy the contracts to the test
   output (the demo shop links them from the Clients project):

   ```xml
   <ProjectReference Include="..\..\..\..\framework\src\ApiTestFramework.Contracts\ApiTestFramework.Contracts.csproj" />
   <Content Include="..\DemoShop.Clients\swagger\*.json" LinkBase="swagger" CopyToOutputDirectory="PreserveNewest" />
   ```

2. Configure it in `appsettings.test.json`:

   ```json
   "ContractValidation": {
     "Mode": "Fail",
     "ContractsDirectory": "swagger",
     "StrictObjects": true,
     "StrictContracts": true,
     "ReportDirectory": "contract-coverage"
   }
   ```

   The contracts come from the [service catalog](catalog-and-profiles.md): every **enabled** service
   with a `Contract` is validated against `ContractsDirectory/<contract file>`. Services outside the
   customer profile are left out, so their contract files need not even be present. Responses of
   services without a contract are not checked. Override per run with
   `TEST_ContractValidation__Mode=Warn`.

   | Key | Meaning |
   |-----|---------|
   | `Mode` | `Off`, `Warn` or `Fail` — see [Modes](#modes) |
   | `ContractsDirectory` | where the contract files are, relative to the test assembly directory (default `swagger`) |
   | `Specs` | optional explicit entries `"<ApiClient name>": "<path>"`; they win over the catalog. For projects without a catalog |
   | `StrictObjects` | reject undeclared properties and missing non-nullable properties (default `true`) |
   | `StrictContracts` | `true` (default): a contract the OpenAPI reader reports problems in stops the run. `false`: it is used as far as it could be read and the problems are logged as warnings |
   | `ReportDirectory` | where the coverage report is written |

3. Turn it on in the global setup, after the container, before the first request:

   ```csharp
   ContractValidation.EnableFromConfiguration();   // [OneTimeSetUp]
   // ...
   ContractValidation.WriteCoverageReport();        // [OneTimeTearDown]
   ContractValidation.Disable();
   ```

## Contracts per service version

When customers run different versions of a service, list one contract per version in the catalog and
set the deployed version in the customer profile:

```jsonc
// services.catalog.json
"OrderService": { "Contract": "orders-v2.json", "Contracts": { "1.8": "orders-v1.json", "2.0": "orders-v2.json" } }
// profiles/acme.json
"Services": { "OrderService": { "Version": "1.8" } }
```

Responses are then checked against `orders-v1.json` for that customer. Without a matching entry the
default `Contract` is used, and `ServiceCatalog.Validate()` reports the gap. The test project has to
copy every listed contract to its output directory.

## Modes

| Mode | Automatic checks of every response | On violation |
|------|-----------------------------------|--------------|
| `Off` | no | — (`ShouldMatchContract()` still works) |
| `Warn` | yes | logged as a warning, attached to Allure, recorded in the coverage report |
| `Fail` | yes | the test fails **at the request** with every violation listed |

Start a new product with `Warn` to see how far contract and services are apart, fix the contracts,
then switch to `Fail`. While contracts are still being cleaned up, `StrictContracts=false` keeps one
contract with reader problems from stopping the run for every other service.

A failure looks like this:

```
Contract violations for GET /api/orders/{id} (/api/orders/7) → 200 [OrderService]:
  - $.status: value 'Shipped' not in enum [0, 1, 2, 3, 4]
  - $.shipping.notes: property is not declared in the schema
```

## What is checked

| Check | Rule |
|-------|------|
| Operation | method + path must exist. Requests built with `RequestBuilder` are matched by their route template (exact); other paths by the most specific template (`/api/products/category/{category}` beats `/api/products/{id}`) |
| Status code | exact code, else an `NXX` range, else `default`; otherwise "status N is not documented (documented: …)" |
| Body presence | documented schema → a JSON body is required; no documented content → the body must be empty |
| Content type | a body checked against a JSON schema must be sent as JSON |
| Types | `object`, `array`, `string`, `integer` (no fractions, `int32` range), `number`, `boolean` |
| Nullability | `null` only where `nullable: true` (also through `nullable` + `oneOf` wrappers) |
| Enums | value **and JSON kind** must match: `0` is not `"Pending"` and `"Pending"` is not `0` |
| Objects | `required` properties present; with `StrictObjects` (default) also no undeclared properties (unless `additionalProperties` is a schema) and no missing non-nullable properties |
| Composition | `allOf` (merged), `oneOf` (exactly one; `discriminator` mapping honoured), `anyOf`, `not` |
| Formats & limits | `date-time`, `date`, `uuid`, `email`, `uri`; `minLength`/`maxLength`/`pattern`; `minimum`/`maximum` (incl. exclusive); `minItems`/`maxItems` |

Error responses are part of the contract: if a service returns `{"message": "..."}` with 400, document
it (the demo shop's `ErrorResponse` schema) — otherwise the check reports
"a response body is not documented for 400".

## Explicit assertion

When automatic checks are off, or to make the intent visible in a contract-focused test:

```csharp
var response = await _products.GetProductAsync(id);
response.ShouldHaveStatusCode(HttpStatusCode.OK)
        .ShouldMatchContract();                 // contract found by request path
response.ShouldMatchContract("ProductService"); // or by name
```

Requires `ContractValidation.Enable…` (any mode) so the contracts are loaded.

## Opting a request out

For requests that deliberately provoke undocumented behaviour (e.g. probing an unspecified error):

```csharp
RequestFactory.Post("/api/orders", "not json").WithContentType("text/plain").WithoutResponseValidation();
```

Prefer documenting the behaviour in the contract; an opt-out is a statement that the behaviour is
intentionally outside it.

## Coverage report

`WriteCoverageReport()` writes `contract-coverage.md` and `.json` (default: `contract-coverage/` next
to the test assembly): every documented operation × status code with the number of calls, violations
and the first violation, plus responses with undocumented status codes. CI appends the Markdown to the
run summary and uploads it as part of the `integration-test-results` artifact. "not exercised" rows are
the list of responses no test has produced yet — a ready-made backlog for
[tutorial chapter 5](../tutorial/05-scaffold-and-promote-tests.md).

## Limits

- Provider-side conformance: it proves the service matches **its** contract, not that a change keeps
  existing consumers working — combine it with a breaking-change diff of the contract or
  consumer-driven contract tests.
- As precise as the contract: a contract with everything nullable and no `required` lists validates
  little. Curate it ([tutorial chapter 2](../tutorial/02-onboard-a-service.md)).
- Contracts may be JSON or YAML, OpenAPI 3.0 or 3.1. A 3.1 document is converted to 3.0 when it is
  loaded: type arrays, `const`, numeric exclusive bounds and `examples` are translated, keywords with
  no 3.0 equivalent are dropped.
- Not supported: `readOnly`/`writeOnly`, `uniqueItems`, `multipleOf`, XML bodies. Unsupported keywords
  are ignored (they never produce violations).
- `ContractValidation` is process-wide static state, like `TokenProvider`.

## Under the hood

`ApiClient` runs every registered `IResponseValidator` (Core extension point, `ResponseValidators`)
after each response; `ContractValidation` registers one. You can register your own validators for
other cross-cutting response checks (headers, latency budgets, …).
