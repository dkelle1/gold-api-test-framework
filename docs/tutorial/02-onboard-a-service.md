# Chapter 2 — Onboarding a service

Everything the framework generates starts from one file: the service's OpenAPI contract. In this
chapter you put a service under test — the walkthrough uses the demo shop's **OrderService**, and
every step says what to do for a new service of your own (called *InventoryService* below).

In this chapter:

- [Committing the API contract](#committing-the-api-contract)
- [Getting DTOs](#getting-dtos)
- [Declaring routes](#declaring-routes)
- [Registering the service](#registering-the-service)

---

## Committing the API contract

### Getting ready

You need the service's OpenAPI document — from a running service (`/swagger/v1/swagger.json`
for ASP.NET + Swashbuckle), from the API team, or written by hand. Commit it as OpenAPI 3.0 JSON.
A YAML or OpenAPI 3.1 document is converted once with the generator:
`dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- normalize inventory.yaml inventory-swagger.json`.

### How to do it…

1. Save it next to the DTOs:
   `examples/demo-shop/api-tests/DemoShop.Clients/swagger/order-swagger.json`
   (for your service: `.../DemoShop.Clients/swagger/inventory-swagger.json`).

2. For a service that is already registered and running, the refresh script shows how the live
   document differs from the committed contract and saves it for review. It never overwrites a
   committed contract — copy over by hand what you want to keep:

   ```bash
   ./examples/demo-shop/api-tests/scripts/refresh-swagger.sh        # Windows: refresh-swagger.ps1
   ```

   The live documents go to `DemoShop.Clients/swagger/.live/` (git-ignored).

3. **Review the file before committing.** Make sure it states:
   - `required` properties of request bodies,
   - every response code a caller can get, including `401` on secured operations and `403`
     where roles matter,
   - `nullable` only where the API really returns `null`,
   - enum representation exactly as on the wire,
   - error bodies (e.g. `{"message": "..."}` on 400/404/409) as a schema — contract validation
     rejects undocumented bodies.

### How it works…

The committed file is the **contract** every generator reads: builders, test scaffolds, Postman
collections, k6 scripts, the smoke runner and the mock. A generated framework is only as precise
as its contract — a response code that is not documented gets no scaffolded test.

> **Important:** runtime generators such as Swashbuckle are often *less* precise than a reviewed
> contract (no `required`, no 401s, everything nullable). The demo shop's contracts are curated,
> and CI reports the drift between the live documents and the contracts
> (`tools/contract_drift.py`). When refreshing, keep the curated parts.

### There's more…

The contract is also a test target in its own right. The smoke runner validates live responses
against it ([chapter 8](08-beyond-nunit.md)) — that is how CI found that order enums were
documented as strings while the service sends integers.

---

## Getting DTOs

### Getting ready

The contract is committed.

### How to do it…

Pick one approach per project:

- **Hand-written POCOs** (what the demo shop does): `DemoShop.Clients/Dtos/OrderDtos.cs` mirrors the
  schemas — nested types included (`Order`, `CustomerInfo`, `OrderItemInfo`, `CreateOrderRequest`, …)
  — in namespace `DemoShop.Clients.OrderService`.
- **NSwag**: copy `DemoShop.Clients/nswag-order.nswag`, point `url` at your swagger file, set
  `namespace` and `output`, then run `nswag run nswag-inventory.nswag`.

> **Important:** the demo's NSwag configs write `Generated/*.generated.cs` into the *same* namespaces
> as the hand-written DTOs. If you switch a service to NSwag, delete its hand-written DTO file,
> otherwise the types are defined twice.

### How it works…

The framework only needs classes that (de)serialize to your API's JSON (RestSharp uses
System.Text.Json with web defaults: camelCase, case-insensitive). Builders generated in chapter 3
refer to these classes **by schema name**, so DTO class names must match the schema names.

---

## Declaring routes

### How to do it…

Add one constants class per service to the Clients project
([`DemoShop.Clients/Routes.cs`](../../examples/demo-shop/api-tests/DemoShop.Clients/Routes.cs)):

```csharp
public static class OrderServiceRoutes
{
    public const string Base = "/api/orders";
    public const string ById = "/api/orders/{id}";
    public const string ByCustomerEmail = "/api/orders/customer/{email}";
}
```

### How it works…

Routes are templates: steps fill `{id}`-style placeholders with
`RequestBuilder.WithPathSegment("id", 42)`. When the API renames a route, one constant changes.

---

## Registering the service

### Getting ready

You know the service's name (used everywhere as a key), its local URL, and its swagger file name.

### How to do it…

Add one entry to the service catalog — no framework code changes, and no other file lists services:

1. `examples/demo-shop/api-tests/services.catalog.json`:

   ```jsonc
   "Services": {
     "OrderService":     { "Key": "order",     "BaseUrl": "http://localhost:5200", "Contract": "order-swagger.json" },
     "InventoryService": { "Key": "inventory", "BaseUrl": "http://localhost:6100", "Contract": "inventory-swagger.json" }
   }
   ```

2. If some customers do not have the service, leave it out of their profiles
   (`profiles/<customer>.json`); a profile without a `Services` list has every service.

3. Verify: `dotnet build`, `python tools/smoke_runner.py --list`, and
   `dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- --config examples/demo-shop/api-tests/generator.json --service InventoryService`.

### How it works…

The catalog is read by three consumers:

| Consumer | Uses |
|----------|------|
| the .NET tests | `ApiClientModule` registers a named `ApiClient` per entry, so steps can resolve `ContainerProvider.ResolveNamed<ApiClient>("InventoryService")`; contract validation checks its responses against `Contract` |
| the C# generator (`generator.json` → `"catalog"`) | builders and scaffolds for every service with a `Contract` |
| the Python tools (`openapi-tools.json` → `"catalog"`) | collections, k6 scripts, smoke runner, mock, contract drift |

Each environment overrides URLs without editing JSON:
`TEST_Services__InventoryService__BaseUrl=https://inventory.staging.example.com`.

### There's more…

The service **name** becomes the generated namespaces (`DemoShop.Steps.Builders.InventoryService`),
the fixture names (`InventoryServiceGeneratedTests`) and the value tests use in
`[RequiresServices("InventoryService")]`. The `Key` is the short name used by the tools and by
`{key}` in a profile's URL template.

## See also

- [Service catalog and customer profiles](../framework/catalog-and-profiles.md)
- [Core reference — configuration](../framework/core.md#configuration)
- [Generators — `generator.json`](../framework/generators.md#generatorjson-reference)
- [Python tooling — `openapi-tools.json`](../framework/python-tooling.md#configuration--openapi-toolsjson)
