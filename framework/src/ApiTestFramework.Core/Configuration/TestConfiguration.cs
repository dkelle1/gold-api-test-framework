namespace ApiTestFramework.Core.Configuration;

/// <summary>
/// One service under test. Entries come from the service catalog (<c>services.catalog.json</c>) and/or the
/// <c>Services</c> section of <c>appsettings.test.json</c>; every value can be overridden per environment,
/// customer profile or run (<c>TEST_Services__&lt;Name&gt;__&lt;Setting&gt;</c>).
/// </summary>
public class ServiceConfig
{
    /// <summary>Display name of the <c>ApiClient</c> (default: the Services key).</summary>
    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Short key used by the tooling and by <c>{key}</c> in <see cref="ProfileConfig.BaseUrlTemplate"/>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>False removes the service from the run (tests that require it are skipped).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Version deployed in the environment under test — usually set by the customer profile.</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>Default OpenAPI contract file (relative to the contracts directory).</summary>
    public string Contract { get; set; } = string.Empty;

    /// <summary>Contract file per service version; <see cref="Version"/> selects one, <see cref="Contract"/> is the fallback.</summary>
    public Dictionary<string, string> Contracts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Owning team (documentation, CODEOWNERS, reports).</summary>
    public string Owner { get; set; } = string.Empty;

    /// <summary>True for the service that issues tokens (used by the Python tooling).</summary>
    public bool AuthIssuer { get; set; }

    /// <summary>Health endpoint probed by the preflight check (default: <see cref="PreflightConfig.HealthPath"/>).</summary>
    public string HealthPath { get; set; } = string.Empty;

    /// <summary>Per-service request timeout (default: <see cref="TestConfiguration.DefaultTimeoutSeconds"/>).</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Per-service retry count (default: <see cref="TestConfiguration.RetryCount"/>).</summary>
    public int? RetryCount { get; set; }

    /// <summary>Headers sent with every request to this service (added to <see cref="TestConfiguration.DefaultHeaders"/>).</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False stops the tenant header from being sent to this service (e.g. an external dependency).</summary>
    public bool SendTenantHeader { get; set; } = true;

    /// <summary>
    /// Authentication override for this service. Only the keys present under
    /// <c>Services:&lt;Name&gt;:Authentication</c> differ from the global <c>Authentication</c> section;
    /// null when the service uses the global provider.
    /// </summary>
    public Auth.AuthenticationOptions? Authentication { get; set; }

    /// <summary>Accept any server certificate (default: <see cref="TestConfiguration.IgnoreCertificateErrors"/>).</summary>
    public bool? IgnoreCertificateErrors { get; set; }

    /// <summary>Client certificate for mutual TLS.</summary>
    public ClientCertificateConfig ClientCertificate { get; set; } = new();
}

/// <summary>Client certificate (PFX/PKCS#12) presented to a service. Keep the password in the environment.</summary>
public class ClientCertificateConfig
{
    public string Path { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

/// <summary>
/// A named test identity, typically registered by the consumer's global setup. Its token is stored
/// in TokenProvider under Name and can be used per request via AsIdentity(Name).
/// </summary>
public class IdentityConfig
{
    public string Name { get; set; } = string.Empty;
    public string Role { get; set; } = "User";
}

/// <summary>
/// The customer profile of the run: which services of the catalog the environment under test has.
/// Loaded from <c>profiles/&lt;TEST_PROFILE&gt;.json</c>; without a profile every catalog service is enabled.
/// </summary>
public class ProfileConfig
{
    /// <summary>Profile name (the value of <c>TEST_PROFILE</c>); empty when no profile is selected.</summary>
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>Services the customer has. Empty = every service of the catalog.</summary>
    public List<string> Services { get; set; } = new();

    /// <summary>
    /// Base URL pattern applied to every service, e.g. <c>https://{key}.acme.example.com</c>.
    /// Placeholders: <c>{service}</c>, <c>{key}</c>, <c>{tenant}</c>, <c>{profile}</c>. Wins over the catalog and
    /// appsettings files; an explicit <c>Services:&lt;Name&gt;:BaseUrl</c> in the profile or environment wins over it.
    /// </summary>
    public string BaseUrlTemplate { get; set; } = string.Empty;
}

/// <summary>Tenant header sent with every request when <see cref="Value"/> is set.</summary>
public class TenantConfig
{
    public string HeaderName { get; set; } = "X-Tenant-Id";
    public string Value { get; set; } = string.Empty;
}

/// <summary>What ends up in the Allure report.</summary>
public class ReportingConfig
{
    /// <summary>Replace credentials in attached requests/responses with <c>***</c> (default true).</summary>
    public bool MaskSecrets { get; set; } = true;

    /// <summary>Extra header names to mask (Authorization, Cookie, Set-Cookie, X-Api-Key, ... are built in).</summary>
    public List<string> SensitiveHeaders { get; set; } = new();

    /// <summary>Extra JSON property / query parameter names to mask (password, token, secret, ... are built in).</summary>
    public List<string> SensitiveFields { get; set; } = new();

    /// <summary>All (default) | OnFailure (kept only for tests that did not pass) | None.</summary>
    public string Attachments { get; set; } = "All";

    /// <summary>Bodies longer than this are truncated in attachments. 0 = unlimited.</summary>
    public int MaxBodyChars { get; set; }
}

/// <summary>Reachability check of the enabled services before the first test.</summary>
public class PreflightConfig
{
    /// <summary>
    /// Off (default) | Report (log the result) | Skip (tests that require an unreachable service are skipped) |
    /// Fail (abort the run).
    /// </summary>
    public string Mode { get; set; } = "Off";

    /// <summary>Path probed on every service unless the service sets its own <see cref="ServiceConfig.HealthPath"/>.</summary>
    public string HealthPath { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 5;
}

/// <summary>JSON (de)serialization of request and response bodies.</summary>
public class SerializationConfig
{
    /// <summary>Write and read enums as strings instead of numbers.</summary>
    public bool EnumsAsStrings { get; set; }

    /// <summary>Leave null properties out of request bodies.</summary>
    public bool IgnoreNullValues { get; set; }

    /// <summary>CamelCase (default) | SnakeCase | KebabCase | None (property names as declared).</summary>
    public string NamingPolicy { get; set; } = "CamelCase";
}

/// <summary>
/// The bound test configuration. Layers, lowest to highest precedence: service catalog,
/// appsettings.test.json, appsettings.test.{TEST_ENVIRONMENT}.json, profiles/{TEST_PROFILE}.json,
/// TEST_-prefixed environment variables (including a .env file). The framework knows no concrete
/// service — everything product-specific lives in <see cref="Services"/>.
/// </summary>
public class TestConfiguration
{
    public List<IdentityConfig> Identities { get; set; } = new();

    /// <summary>
    /// Service registry: every enabled entry gets a named ApiClient registered
    /// automatically (resolve via <c>ContainerProvider.ResolveNamed&lt;ApiClient&gt;(key)</c>).
    /// Override per environment with e.g. <c>TEST_Services__InventoryService__BaseUrl</c>.
    /// <code>
    /// "Services": {
    ///   "InventoryService": { "BaseUrl": "http://localhost:6100" },
    ///   "BillingService":   { "BaseUrl": "http://localhost:6200" }
    /// }
    /// </code>
    /// </summary>
    public Dictionary<string, ServiceConfig> Services { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Customer profile — see <see cref="ProfileConfig"/>.</summary>
    public ProfileConfig Profile { get; set; } = new();

    /// <summary>Tenant header — see <see cref="TenantConfig"/>.</summary>
    public TenantConfig Tenant { get; set; } = new();

    /// <summary>Headers sent with every request to every service (a request's own header wins).</summary>
    public Dictionary<string, string> DefaultHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Header that gets a fresh GUID per request (e.g. X-Correlation-Id). Empty = off.</summary>
    public string CorrelationIdHeader { get; set; } = string.Empty;

    /// <summary>Authentication strategy — see Auth/AuthenticationOptions.</summary>
    public Auth.AuthenticationOptions Authentication { get; set; } = new();

    public ReportingConfig Reporting { get; set; } = new();

    public PreflightConfig Preflight { get; set; } = new();

    public SerializationConfig Serialization { get; set; } = new();

    /// <summary>Log (default) | Warn (test gets a warning) | Fail (test fails) when a registered cleanup action throws.</summary>
    public string CleanupFailureMode { get; set; } = "Log";

    /// <summary>Accept any server certificate (self-signed test environments).</summary>
    public bool IgnoreCertificateErrors { get; set; }

    public int DefaultTimeoutSeconds { get; set; } = 30;
    public int RetryCount { get; set; } = 0;
    public string Environment { get; set; } = "Development";
}
