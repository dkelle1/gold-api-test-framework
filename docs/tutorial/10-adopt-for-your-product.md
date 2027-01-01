# Chapter 10 — Adopting the framework for your product

You have seen every piece working on the demo shop. This chapter sets up the same structure for
your own APIs. The framework (`framework/`, `tools/`, `scripts/ci/`) is used **as is**; everything
you write is configuration plus three small projects.

In this chapter:

- [Choosing how to consume the framework](#choosing-how-to-consume-the-framework)
- [Creating your test projects](#creating-your-test-projects)
- [Writing the global setup](#writing-the-global-setup)
- [Wiring generators, tools and CI](#wiring-generators-tools-and-ci)
- [Removing the example](#removing-the-example)
- [Checklist](#checklist)

---

## Choosing how to consume the framework

| Option | How | Good for |
|--------|-----|----------|
| **Template repository** | Copy/fork this repository, add your projects next to `examples/`, delete the example later | a dedicated test repository per product |
| **Git submodule** | `git submodule add <this repo> test-framework` in your product repository; reference `test-framework/framework/src/...` projects; run `test-framework/tools/*.py` with your `OPENAPI_TOOLS_CONFIG` | tests living next to the product code |
| **NuGet packages** | publish the packages to your feed once, reference them from any repository | many repositories or teams, versioned framework upgrades |

The rest of the chapter assumes the template option with your projects in `my-product/api-tests/`;
for the others only the references change.

### The NuGet option in full

1. Publish the packages. The `Release` workflow does it on a `vX.Y.Z` tag when the repository variable
   `NUGET_SOURCE` is set ([CI](../ci.md#release)); by hand:

   ```bash
   for project in framework/src/*/*.csproj; do dotnet pack "$project" -c Release -o artifacts/packages; done
   dotnet nuget push "artifacts/packages/*.nupkg" --source <your feed> --api-key <key>
   ```

2. Reference them instead of the projects:

   ```xml
   <PackageReference Include="ApiTestFramework.Core" Version="0.9.0" />
   <PackageReference Include="ApiTestFramework.Contracts" Version="0.9.0" />   <!-- contract validation -->
   ```

3. Install the generator as a tool and call it `apitest-gen` (or `dotnet apitest-gen` for a local tool):

   ```bash
   dotnet new tool-manifest
   dotnet tool install ApiTestFramework.Generator.Cli --version 0.9.0
   dotnet apitest-gen --config generator.json --check
   ```

4. The Python tools are not packaged. Vendor the `tools/` folder (a git submodule or a copy pinned to a
   tag) and point them at your config with `OPENAPI_TOOLS_CONFIG`.

5. Call the reusable CI workflow by reference:
   `uses: <owner>/<repo>/.github/workflows/api-tests.yml@v0.9.0` ([CI](../ci.md#reusable-workflow--githubworkflowsapi-testsyml)).

Which layout suits which team structure: [Running at scale](../scaling.md#repository-layout).

---

## Creating your test projects

### How to do it…

1. Create three projects (names are yours):

   ```bash
   dotnet new classlib -n MyProduct.Clients -o my-product/api-tests/MyProduct.Clients -f net8.0
   dotnet new classlib -n MyProduct.Steps   -o my-product/api-tests/MyProduct.Steps   -f net8.0
   dotnet new nunit    -n MyProduct.Tests   -o my-product/api-tests/MyProduct.Tests   -f net8.0
   dotnet sln ApiTestFramework.sln add --solution-folder my-product my-product/api-tests/*/*.csproj
   ```

2. References — the Steps and Tests projects reference the framework core:

   ```xml
   <!-- MyProduct.Steps.csproj -->
   <ItemGroup>
     <ProjectReference Include="..\..\..\framework\src\ApiTestFramework.Core\ApiTestFramework.Core.csproj" />
     <ProjectReference Include="..\MyProduct.Clients\MyProduct.Clients.csproj" />
     <PackageReference Include="Bogus" Version="35.6.1" />
     <PackageReference Include="Allure.NUnit" Version="2.12.1" />
     <PackageReference Include="RestSharp" Version="112.1.0" />
   </ItemGroup>

   <!-- MyProduct.Tests.csproj — replace the template's test packages with these versions:
        the framework is built on NUnit 4, and the nunit template may add NUnit 3 (NU1605 downgrade error) -->
   <ItemGroup>
     <ProjectReference Include="..\..\..\framework\src\ApiTestFramework.Core\ApiTestFramework.Core.csproj" />
     <ProjectReference Include="..\MyProduct.Steps\MyProduct.Steps.csproj" />
     <PackageReference Include="NUnit" Version="4.2.2" />
     <PackageReference Include="NUnit3TestAdapter" Version="4.6.0" />
     <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />
     <PackageReference Include="Allure.NUnit" Version="2.12.1" />
     <PackageReference Include="FluentAssertions" Version="7.0.0" />
     <PackageReference Include="Autofac" Version="8.1.1" />
     <PackageReference Include="Serilog.Sinks.Console" Version="6.0.0" />
     <!-- contract validation of every response (optional but recommended) -->
     <ProjectReference Include="..\..\..\framework\src\ApiTestFramework.Contracts\ApiTestFramework.Contracts.csproj" />
   </ItemGroup>

   <!-- everything the tests read at run time has to reach the output directory -->
   <ItemGroup>
     <Content Include="appsettings.test*.json" CopyToOutputDirectory="PreserveNewest" />   <!-- incl. environment overlays -->
     <Content Include="..\services.catalog.json" Link="services.catalog.json" CopyToOutputDirectory="PreserveNewest" />
     <Content Include="..\profiles\*.json" LinkBase="profiles" CopyToOutputDirectory="PreserveNewest" />
     <Content Include="..\MyProduct.Clients\swagger\*" LinkBase="swagger" CopyToOutputDirectory="PreserveNewest" />
   </ItemGroup>
   ```

   Keep FluentAssertions on 7.x — 8.x requires a commercial license.

   An overlay that is not copied is the classic silent failure: `TEST_ENVIRONMENT=Staging` then leaves
   the defaults in place. The run log lists which configuration files were found
   (`ConfigurationProvider.Sources.Describe()`), and a profile that is named but missing stops the run.

3. Fill the Clients project: contracts in `swagger/`, DTOs, `Routes.cs`
   ([chapter 2](02-onboard-a-service.md)).

4. Register the services once, in `my-product/api-tests/services.catalog.json` — the tests, the
   generator and the Python tools all read this file
   ([reference](../framework/catalog-and-profiles.md)):

   ```jsonc
   {
     "ContractsDir": "MyProduct.Clients/swagger",
     "Services": {
       "IdentityService":  { "Key": "identity",  "BaseUrl": "http://localhost:7000", "Contract": "identity.json", "AuthIssuer": true },
       "InventoryService": { "Key": "inventory", "BaseUrl": "http://localhost:7100", "Contract": "inventory.json" }
     }
   }
   ```

   and add `MyProduct.Tests/appsettings.test.json` with everything that is not a service:

   ```json
   {
     "Authentication": { "Mode": "SessionToken" },
     "Identities": [ { "Name": "admin", "Role": "Admin" } ],
     "ContractValidation": { "Mode": "Warn" },
     "Preflight": { "Mode": "Report" },
     "DefaultTimeoutSeconds": 30,
     "RetryCount": 0
   }
   ```

   When customers have different sets of services, add one `profiles/<customer>.json` per customer and
   mark fixtures with `[RequiresServices(...)]`.

   With `OAuth2ClientCredentials`, `ApiKey` or `StaticToken` you need no login code at all
   ([authentication reference](../framework/authentication.md)).

   Keep `appsettings.test.json` for defaults and structure; put environment-specific values and
   secrets into a git-ignored `.env` (template: [`.env.example`](../../.env.example)) locally and into
   CI secrets in pipelines — the keys are the same (`TEST_Services__IdentityService__BaseUrl`, …).

---

## Writing the global setup

### How to do it…

Create `MyProduct.Tests/GlobalSetup.cs` in the root namespace of the test project:

```csharp
using ApiTestFramework.Contracts;
using ApiTestFramework.Core.Auth;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Core.DI;
using ApiTestFramework.Core.Preflight;
using Autofac;
using NUnit.Framework;
using Serilog;

namespace MyProduct.Tests;

[SetUpFixture]
public class GlobalSetup
{
    [OneTimeSetUp]
    public async Task BeforeAllTests()
    {
        Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console().CreateLogger();

        var config = ConfigurationProvider.Current;
        Log.Information("{Sources}", ConfigurationProvider.Sources.Describe());   // which files were found

        var catalog = ServiceCatalog.Current;          // the catalog, narrowed by TEST_PROFILE
        catalog.EnsureValid();                         // typos, missing URLs, duplicate keys
        Log.Information("{Services}", catalog.Describe());

        ContainerProvider.Initialize(builder => builder.RegisterModule(new ApiClientModule(config)));
        await ServicePreflight.RunAsync();             // Preflight:Mode
        ContractValidation.EnableFromConfiguration();  // ContractValidation:Mode

        // SessionToken mode only — replace with your product's login flow
        var identity = ContainerProvider.ResolveNamed<ApiClient>("IdentityService");
        var login = await identity.SendAsync<LoginResponse>(
            RequestFactory.Post("/api/login", new
            {
                username = "api-tests",
                password = Environment.GetEnvironmentVariable("TEST_API_PASSWORD")
            }).WithoutAuth());
        TokenProvider.SetToken(login.Data?.AccessToken
            ?? throw new InvalidOperationException($"Login failed: {(int)login.StatusCode} {login.Content}"));

        // Optional: one token per configured identity (how to create them is product-specific)
        // foreach (var id in config.Identities) TokenProvider.SetToken(id.Name, await LoginAsAsync(id));
    }

    [OneTimeTearDown]
    public void AfterAllTests()
    {
        ContractValidation.WriteCoverageReport();
        ContractValidation.Disable();
        TokenProvider.Clear();
        ContainerProvider.Dispose();
        Log.CloseAndFlush();
    }
}
```

### How it works…

A `[SetUpFixture]` applies to all tests in its namespace and below — keep fixtures in sub-namespaces
of `MyProduct.Tests`. The demo shop's version (with register-or-login and identities) is a complete
example: [`DemoShop.Tests/GlobalSetup.cs`](../../examples/demo-shop/api-tests/DemoShop.Tests/GlobalSetup.cs).

---

## Wiring generators, tools and CI

### How to do it…

1. Copy `examples/demo-shop/api-tests/generator.json` to `my-product/api-tests/`, replace the
   `DemoShop` namespaces and the `builders.defaults` rules (they are the demo's domain vocabulary),
   then generate builders and scaffolds. The services come from the catalog:

   ```bash
   dotnet run --project framework/src/ApiTestFramework.Generator.Cli -- --config my-product/api-tests/generator.json
   ```

2. Copy `openapi-tools.json` the same way (it also just points at the catalog) and replace its
   `collectionName` and `exampleHints`. The root `openapi-tools.json` is a redirect to the config the
   tools use by default — point it at yours, or set
   `OPENAPI_TOOLS_CONFIG=my-product/api-tests/openapi-tools.json`.

3. Write steps ([chapter 4](04-write-steps.md)), promote scaffolds ([chapter 5](05-scaffold-and-promote-tests.md)),
   add flows ([chapter 7](07-end-to-end-flows.md)).

4. CI. For your own suite, call the reusable workflow — it has no product-specific step:

   ```yaml
   jobs:
     api-tests:
       uses: ./.github/workflows/api-tests.yml
       with:
         test-project: my-product/api-tests/MyProduct.Tests/MyProduct.Tests.csproj
         environment: Staging                    # or compose-file: my-product/docker-compose.yml
       secrets:
         TEST_ENV_FILE: ${{ secrets.STAGING_ENV }}
   ```

   To keep the checks of `tests.yml` (generated code is up to date, Python tools, contract drift),
   three places in that file name the product:

   - the `env` block at the top: `EXAMPLE_TESTS`, `EXAMPLE_COMPOSE`, `GENERATOR_CONFIG`,
     `OPENAPI_TOOLS_CONFIG`;
   - the `profiles` job at the bottom: `test-project`, `compose-file` and the profile names in the
     matrix;
   - if your system does not run in Docker Compose: the *Start/Stop example services* steps of the
     `integration` job — replace them with a deployed environment (`TEST_ENVIRONMENT`, secrets).

   Services, ports and contracts are not listed in the workflow; they come from your catalog. The
   `Jenkinsfile` still names the demo's compose file, service URLs and test project.

---

## Removing the example

### How to do it…

Once your own suite runs green in CI:

```bash
dotnet sln ApiTestFramework.sln remove examples/demo-shop/api-tests/*/*.csproj examples/demo-shop/services/*/*.csproj
git rm -r examples/demo-shop
```

Then update what still names the example:

| File | What to change |
|------|----------------|
| `openapi-tools.json` (repository root) | the redirect: point `"config"` at your `openapi-tools.json` |
| `.github/workflows/tests.yml` | the `env` block and the `profiles` job (see above) |
| `Jenkinsfile` | compose file, service URLs, test project |
| `.env.example` | the demo's service names and ports, the *Example stack* section |
| `AGENTS.md`, `examples/demo-shop/AGENTS.md`, `CLAUDE.md` files | commands and paths; move the example's rules next to your tests |
| `.claude/skills/*/SKILL.md`, `.claude/settings.json` | paths of the example in playbooks and pre-approved commands |
| `.github/copilot-instructions.md` | repository layout and paths |
| `README.md`, `docs/` | links into `examples/demo-shop` |

### How it works…

Nothing in `framework/`, `tools/` or `scripts/ci/` references the example. The framework unit tests,
the Python tool tests and the generator fixture keep working unchanged; CI's *generated code is up to
date* gate checks whatever `GENERATOR_CONFIG` and `OPENAPI_TOOLS_CONFIG` point at.

---

## Checklist

- [ ] Projects `*.Clients`, `*.Steps`, `*.Tests` created and referencing `ApiTestFramework.Core`
- [ ] Contracts committed and reviewed (required fields, 401/403, enums as on the wire)
- [ ] DTOs (NSwag or hand-written) and route constants
- [ ] `services.catalog.json`: every service registered once; `profiles/<customer>.json` when customers differ
- [ ] `appsettings.test.json`: authentication mode, identities, contract validation; secrets only via `TEST_…` variables
- [ ] Test project copies `appsettings.test*.json`, the catalog, the profiles and the contracts to its output
- [ ] `GlobalSetup` validating the catalog, initializing the container (and logging in for `SessionToken`)
- [ ] Fixtures marked with `[RequiresServices(...)]`
- [ ] `generator.json` → builders + scaffolds generated and committed; custom partials for domain rules
- [ ] One step class per service; happy-path + `Try…` variants
- [ ] Scaffolds promoted for every operation that matters; e2e flows for the key journeys
- [ ] `openapi-tools.json` → collections, k6, smoke as needed
- [ ] CI: the reusable workflow per customer / environment, or `tests.yml` pointing at your projects; jobs required on the main branch
- [ ] Example removed (optional, once green)

## See also

- [Architecture](../architecture.md) — the dependency rule your projects must follow
- [Service catalog and customer profiles](../framework/catalog-and-profiles.md)
- [Running at scale](../scaling.md) — many services, many customers
