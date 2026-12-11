using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ApiTestFramework.Core.Auth;
using ApiTestFramework.Core.Configuration;
using RestSharp;

namespace ApiTestFramework.Core.Client;

/// <summary>
/// Everything that distinguishes the <see cref="ApiClient"/> of one service from another.
/// <see cref="FromConfiguration"/> builds it from the service's catalog entry and the global defaults;
/// construct it by hand for clients outside the catalog.
/// </summary>
public sealed class ApiClientOptions
{
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Name in logs, Allure attachments and contract validation.</summary>
    public string ServiceName { get; init; } = string.Empty;

    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>Retries on transient failures (see <c>ApiClient.ShouldRetry</c>). 0 = off.</summary>
    public int RetryCount { get; init; }

    /// <summary>Longest wait honoured from a <c>Retry-After</c> header before a retry.</summary>
    public int MaxRetryAfterSeconds { get; init; } = 30;

    /// <summary>Sent with every request unless the request sets the header itself.</summary>
    public IReadOnlyDictionary<string, string> DefaultHeaders { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tenant header; sent when both name and value are set and the request does not opt out.</summary>
    public string TenantHeaderName { get; init; } = string.Empty;

    public string TenantValue { get; init; } = string.Empty;

    /// <summary>Header that receives a new GUID per request. Empty = off.</summary>
    public string CorrelationIdHeader { get; init; } = string.Empty;

    /// <summary>
    /// Authentication of this service when it differs from the process-wide
    /// <see cref="AuthenticationContext.Provider"/>; null = use the global provider.
    /// </summary>
    public IAuthenticationProvider? AuthenticationProvider { get; init; }

    /// <summary>JSON options of this client; null = <see cref="ApiJson.Options"/>.</summary>
    public JsonSerializerOptions? JsonOptions { get; init; }

    /// <summary>Accept any server certificate (self-signed test environments only).</summary>
    public bool IgnoreCertificateErrors { get; init; }

    /// <summary>Client certificate for mutual TLS.</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>Last word on the RestSharp options (proxy, redirects, decompression, ...).</summary>
    public Action<RestClientOptions>? ConfigureRestClient { get; init; }

    /// <summary>
    /// Options of a catalog service: per-service values where set, the global defaults otherwise.
    /// </summary>
    /// <param name="config">The bound test configuration.</param>
    /// <param name="service">Key of the service in <see cref="TestConfiguration.Services"/>.</param>
    public static ApiClientOptions FromConfiguration(TestConfiguration config, string service)
    {
        if (!config.Services.TryGetValue(service, out var settings))
            throw new KeyNotFoundException($"Service '{service}' is not configured.");

        var headers = new Dictionary<string, string>(config.DefaultHeaders, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in settings.Headers)
            headers[name] = value;

        return new ApiClientOptions
        {
            BaseUrl = settings.BaseUrl,
            ServiceName = string.IsNullOrEmpty(settings.Name) ? service : settings.Name,
            TimeoutSeconds = settings.TimeoutSeconds ?? config.DefaultTimeoutSeconds,
            RetryCount = settings.RetryCount ?? config.RetryCount,
            DefaultHeaders = headers,
            TenantHeaderName = settings.SendTenantHeader ? config.Tenant.HeaderName : string.Empty,
            TenantValue = settings.SendTenantHeader ? config.Tenant.Value : string.Empty,
            CorrelationIdHeader = config.CorrelationIdHeader,
            AuthenticationProvider = settings.Authentication is null
                ? null
                : AuthenticationProviderFactory.Create(settings.Authentication),
            IgnoreCertificateErrors = settings.IgnoreCertificateErrors ?? config.IgnoreCertificateErrors,
            ClientCertificate = LoadCertificate(service, settings.ClientCertificate),
        };
    }

    private static X509Certificate2? LoadCertificate(string service, ClientCertificateConfig certificate)
    {
        if (string.IsNullOrWhiteSpace(certificate.Path))
            return null;

        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, certificate.Path));
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Services:{service}:ClientCertificate:Path points to a missing file.", path);

        return new X509Certificate2(path, string.IsNullOrEmpty(certificate.Password) ? null : certificate.Password);
    }
}
