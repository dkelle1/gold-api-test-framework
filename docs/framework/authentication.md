# Authentication

Tests never handle tokens by hand. Every request built with `RequestBuilder` gets its credentials
from one place, decided in this order (the **last** auth-related builder call wins):

| # | Source | Use for |
|---|--------|---------|
| 1 | `.WithoutAuth()` — no auth header at all (neither `Authorization` nor the provider's header) | 401 tests |
| 2 | `.AsIdentity("name")` — the token stored for that identity in `TokenProvider` | per-request roles / users |
| 3 | an explicit header: `.WithBearerToken(raw)` or `.WithHeader("Authorization", ...)` | ad-hoc tokens, malformed tokens |
| 4 | the **authentication provider** of the service, or the global one (configured once) | everything else |

- [Authentication modes (providers)](#authentication-modes)
- [A dedicated authorization service](#a-dedicated-authorization-service)
- [Per-service authentication](#per-service-authentication)
- [Multiple identities](#multiple-identities)
- [Per-request control](#per-request-control)
- [Binding an identity to a step class](#binding-an-identity-to-a-step-class)
- [Writing a custom provider](#mode-custom)

---

## Authentication modes

The provider is selected by the `Authentication` section of `appsettings.test.json` and asked for a
header on **every** `RequestBuilder.Build()` — except for requests marked `.WithoutAuth()`, which never
reach the provider, so an unavailable token endpoint does not break anonymous tests. Secrets belong in
environment variables (`TEST_Authentication__<Key>`), never in committed JSON.

| Mode | Use case | Code you write |
|------|----------|----------------|
| `SessionToken` (default) | Your global setup logs in once and stores the token in `TokenProvider` | the login call |
| `OAuth2ClientCredentials` | IdentityServer, Auth0, Keycloak, Entra ID (machine-to-machine) — fetched, cached, refreshed | none |
| `ApiKey` | key in a header such as `X-Api-Key` | none |
| `StaticToken` | long-lived PAT / token issued out of band | none |
| `None` | anonymous APIs | none |
| `Custom` | HMAC signatures, cookies, anything else | one small class |

Common keys: `HeaderName` (default `Authorization`), `Scheme` (default `Bearer`; `""` sends the raw value).

### Mode `SessionToken`

```json
"Authentication": { "Mode": "SessionToken" }
```

```csharp
// in your [SetUpFixture] — any login flow your product needs
var response = await authClient.SendAsync<LoginResponse>(
    RequestFactory.Post("/api/v2/sessions", new { user, password }));
TokenProvider.SetToken(response.Data!.AccessToken);   // the default identity
```

The demo shop's [`GlobalSetup`](../../examples/demo-shop/api-tests/DemoShop.Tests/GlobalSetup.cs)
registers a user (falling back to login when it already exists) and stores its token.

### Mode `OAuth2ClientCredentials`

```json
"Authentication": {
  "Mode": "OAuth2ClientCredentials",
  "OAuth2": {
    "TokenUrl": "https://login.example.com/connect/token",
    "ClientId": "api-tests",
    "Scope": "inventory.read inventory.write",
    "Audience": "",
    "RefreshSkewSeconds": 30
  }
}
```

```bash
export TEST_Authentication__OAuth2__ClientSecret="<from the CI secret store>"
```

The token is requested on first use, cached, and refreshed `RefreshSkewSeconds` before it expires.

| Key | Meaning |
|-----|---------|
| `TokenUrl` | absolute token endpoint |
| `Service` + `TokenPath` | instead of `TokenUrl`: the endpoint is `{Services:<Service>:BaseUrl}{TokenPath}` (`TokenPath` defaults to `/connect/token`) |
| `ClientId`, `ClientSecret`, `Scope`, `Audience` | the client-credentials request; keep `ClientSecret` in the environment |
| `Headers` | extra headers of the token request; the tenant header is added automatically when `Tenant:Value` is set |
| `RefreshSkewSeconds` | seconds before expiry at which the cached token is refreshed |

### Mode `ApiKey`

```json
"Authentication": { "Mode": "ApiKey", "HeaderName": "X-Api-Key" }
```

```bash
export TEST_Authentication__ApiKey="<secret>"
```

### Mode `StaticToken`

```json
"Authentication": { "Mode": "StaticToken", "Scheme": "Bearer" }
```

```bash
export TEST_Authentication__Token="<secret>"
```

### Mode `None`

```json
"Authentication": { "Mode": "None" }
```

### Mode `Custom`

Implement the one-method interface:

```csharp
public sealed class HmacAuthenticationProvider : IAuthenticationProvider
{
    public AuthenticationHeader? GetAuthenticationHeader()
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Sign(timestamp, Environment.GetEnvironmentVariable("HMAC_SECRET")!);
        return new AuthenticationHeader("X-Signature", $"{timestamp}:{signature}");
    }
}
```

and reference it from config…

```json
"Authentication": {
  "Mode": "Custom",
  "CustomProviderType": "MyProduct.Tests.Auth.HmacAuthenticationProvider, MyProduct.Tests"
}
```

…or set it in code (overrides config; `AuthenticationContext.Reset()` returns to config):

```csharp
AuthenticationContext.Provider = new DelegateAuthenticationProvider(() => MySession.CurrentToken);
```

Returning `null` from a provider means "send no header".

## A dedicated authorization service

When one service of the product issues the tokens for all the others, register it in the catalog and
name it instead of hard-coding its URL:

```jsonc
// appsettings.test.json
"Authentication": {
  "Mode": "OAuth2ClientCredentials",
  "OAuth2": { "Service": "IdentityService", "TokenPath": "/connect/token", "ClientId": "api-tests" }
},
"Tenant": { "HeaderName": "X-Tenant-Id" }
```

```jsonc
// profiles/acme.json
"Profile": { "BaseUrlTemplate": "https://{key}.acme.example.com" },
"Tenant": { "Value": "acme" }
```

```bash
export TEST_Authentication__OAuth2__ClientSecret="<from the secret store>"
```

The token endpoint then follows the environment and the customer profile, and the token request
carries the tenant header. When the authorization service needs a login flow instead (user and
password, a registration call), keep `SessionToken` mode and perform that flow once in the global
setup, as the demo shop does.

## Per-service authentication

A service that authenticates differently from the rest gets its own section. Only the keys that differ
are needed; everything else is inherited from the global `Authentication` section:

```jsonc
"Authentication": { "Mode": "OAuth2ClientCredentials", "OAuth2": { "Service": "IdentityService", "ClientId": "api-tests", "Scope": "api" } },
"Services": {
  "PartnerGateway": { "Authentication": { "Mode": "ApiKey", "HeaderName": "X-Partner-Key" } },
  "ReportingService": { "Authentication": { "OAuth2": { "Scope": "reporting.read" } } }
}
```

```bash
export TEST_Services__PartnerGateway__Authentication__ApiKey="<secret>"
```

The client of that service applies its own provider when it sends the request, so step classes and
tests stay the same. `.WithoutAuth()`, `.AsIdentity(...)` and explicit headers work as for any other
service.

## Multiple identities

`TokenProvider` stores tokens by identity name (case-insensitive). The unnamed calls use the
default identity, so suites that need only one user never see names.

| Member | Purpose |
|--------|---------|
| `SetToken(token)` / `Token` / `HasToken` | the default identity (used by `SessionToken` mode) |
| `SetToken(identity, token)` | register or replace a named identity |
| `GetToken(identity)` / `GetRequiredToken(identity)` | read (the latter throws, listing the registered names) |
| `HasTokenFor(identity)`, `RegisteredIdentities` | inspection |
| `Remove(identity)` / `Clear()` | drop one / all |

Two ways to provision identities, both shown in the demo shop:

```jsonc
// 1. once per suite, from config — GlobalSetup registers one user per entry
"Identities": [
  { "Name": "admin", "Role": "Admin" },
  { "Name": "user",  "Role": "User" }
]
```

```csharp
// 2. ad hoc, inside a test — a fresh user per test, e.g. for e2e journeys
var auth = await _authSteps.RegisterIdentityAsync($"customer-{Guid.NewGuid():N}", role: "User");
```

How identities are *created* is product-specific (register endpoint, seeded accounts, an IdP…),
so it lives in the consumer's steps and `GlobalSetup`; the framework only stores and applies tokens.

## Per-request control

```csharp
// 401 — no credentials at all
RequestBuilder.Create().WithMethod(Method.Get).WithPath("/api/products").WithoutAuth();

// as a named identity — sent in the provider's header with its scheme
RequestFactory.Delete("/api/products/42").AsIdentity("admin");

// with a raw or deliberately broken token
RequestFactory.Get("/api/products").WithBearerToken("not-a-jwt");
```

## Binding an identity to a step class

Steps in the example expose `AsIdentity(name)` and `WithToken(raw)`, which return a **copy** of the
step class whose every request is sent as that identity — the original instance is unchanged:

```csharp
var asUser  = await _products.AsIdentity("user").DeleteProductAsync(id);    // 403
var asAdmin = await _products.AsIdentity("admin").DeleteProductAsync(id);   // 204
```

The pattern is a few lines in each step class (a private `Authorized(builder)` helper); see
[`ProductServiceSteps`](../../examples/demo-shop/api-tests/DemoShop.Steps/ServiceSteps/ProductServiceSteps.cs)
and [tutorial chapter 6](../tutorial/06-authentication-and-identities.md).

## Notes

- Credentials are masked in Allure attachments by default (`Reporting:MaskSecrets`) — see
  [core.md](core.md#allure-reporting-and-logging).
- A custom provider can override `HeaderName` and `GetIdentityHeader(identity, token)`; the defaults
  are `Authorization` and `Bearer {token}`.
- `TokenProvider` and `AuthenticationContext` are static: fixtures that change them
  (like the provider unit tests) must not run in parallel with others.
- The behaviour above is pinned by the unit tests in
  `framework/tests/ApiTestFramework.Framework.Tests/AuthenticationProviderTests.cs`.
