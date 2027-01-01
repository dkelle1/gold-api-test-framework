using System.Globalization;
using ApiTestFramework.Core.Auth;
using ApiTestFramework.Core.Logging;
using RestSharp;
using RestSharp.Serializers.Json;
using Serilog;

namespace ApiTestFramework.Core.Client;

/// <summary>
/// Generic API client wrapping RestSharp. Each service gets its own instance
/// configured with a base URL and — optionally — its own timeout, retries, default headers, tenant
/// header and authentication (<see cref="ApiClientOptions"/>). Provides typed and untyped Execute methods.
/// Every request/response is automatically attached to the current Allure step and checked
/// by the registered <see cref="ResponseValidators"/> (e.g. OpenAPI contract validation).
/// Transient failures are retried up to <see cref="RetryCount"/> times with
/// exponential back-off (200 ms × 2^(attempt-1)) — see <see cref="ShouldRetry"/>.
/// </summary>
public class ApiClient : IDisposable
{
    private static readonly HashSet<Method> IdempotentMethods =
        new() { Method.Get, Method.Head, Method.Options, Method.Put, Method.Delete };

    private readonly RestClient _client;
    private readonly ApiClientOptions _options;
    private readonly string _baseUrl;
    private readonly string _serviceName;
    private readonly ILogger _logger;
    private readonly int? _retryCount;

    /// <summary>
    /// Number of retry attempts on transient failures. Defaults to 0 (no retries).
    /// Set via <c>TestConfiguration.RetryCount</c> (appsettings.test.json: "RetryCount") or per service
    /// (<c>Services:X:RetryCount</c>).
    /// </summary>
    public int RetryCount
    {
        get => _retryCount ?? _options.RetryCount;
        init => _retryCount = value;
    }

    /// <summary>The settings this client was created with.</summary>
    public ApiClientOptions Options => _options;

    public ApiClient(string baseUrl, string serviceName, int timeoutSeconds = 30)
        : this(new ApiClientOptions { BaseUrl = baseUrl, ServiceName = serviceName, TimeoutSeconds = timeoutSeconds })
    {
    }

    public ApiClient(ApiClientOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            throw new ArgumentException(
                $"ApiClient '{options.ServiceName}' has no base URL.", nameof(options));

        _options = options;
        _baseUrl = options.BaseUrl.TrimEnd('/');
        _serviceName = options.ServiceName;
        _logger = Log.ForContext<ApiClient>();

        var restOptions = new RestClientOptions(options.BaseUrl)
        {
            ThrowOnAnyError = false,
            Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds)
        };

        if (options.IgnoreCertificateErrors)
            restOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        if (options.ClientCertificate is not null)
            restOptions.ClientCertificates = new() { options.ClientCertificate };

        options.ConfigureRestClient?.Invoke(restOptions);

        var json = options.JsonOptions ?? ApiJson.Options;
        _client = new RestClient(restOptions, configureSerialization: s => s.UseSystemTextJson(json));
    }

    /// <summary>
    /// Executes a request and returns the raw RestResponse.
    /// Full request and response are attached to Allure.
    /// </summary>
    public async Task<RestResponse> ExecuteAsync(RestRequest request)
    {
        Prepare(request);
        _logger.Information("[{Service}] {Method} {Resource}", _serviceName, request.Method, request.Resource);

        AllureRequestLogger.AttachRequest(request, _baseUrl, _serviceName);

        var response = await ExecuteWithRetryAsync(request, () => _client.ExecuteAsync(request));

        _logger.Information("[{Service}] Response: {StatusCode} ({Length} bytes)",
            _serviceName, (int)response.StatusCode, response.Content?.Length ?? 0);

        AllureRequestLogger.AttachResponse(response, _serviceName);
        ValidateResponse(request, response);

        return response;
    }

    /// <summary>
    /// Executes a request and deserializes the response to the given type.
    /// Full request and response are attached to Allure.
    /// </summary>
    public async Task<RestResponse<T>> ExecuteAsync<T>(RestRequest request)
    {
        Prepare(request);
        _logger.Information("[{Service}] {Method} {Resource}", _serviceName, request.Method, request.Resource);

        AllureRequestLogger.AttachRequest(request, _baseUrl, _serviceName);

        var response = await ExecuteWithRetryAsync(request, () => _client.ExecuteAsync<T>(request));

        _logger.Information("[{Service}] Response: {StatusCode} ({Length} bytes)",
            _serviceName, (int)response.StatusCode, response.Content?.Length ?? 0);

        AllureRequestLogger.AttachResponse(response, _serviceName);
        ValidateResponse(request, response);

        return response;
    }

    /// <summary>
    /// Convenience: send a request built with RequestBuilder.
    /// </summary>
    public Task<RestResponse> SendAsync(RequestBuilder builder)
        => ExecuteAsync(Build(builder));

    /// <summary>
    /// Convenience: send a request built with RequestBuilder with typed response.
    /// </summary>
    public Task<RestResponse<T>> SendAsync<T>(RequestBuilder builder)
        => ExecuteAsync<T>(Build(builder));

    /// <summary>Builds with this client's provider, so the process-wide one is not even asked for a token.</summary>
    private RestRequest Build(RequestBuilder builder)
        => _options.AuthenticationProvider is { } provider ? builder.Build(provider) : builder.Build();

    /// <summary>
    /// Applies what only the client knows: its own authentication provider, default headers, the tenant
    /// header and the correlation id. A header the request already carries is never overwritten.
    /// </summary>
    private void Prepare(RestRequest request)
    {
        var templated = request as TemplatedRestRequest;
        if (templated is { Prepared: true })
            return;

        if (templated is not null)
            ApplyAuthentication(templated);

        if (templated is not { SuppressDefaultHeaders: true })
        {
            foreach (var (name, value) in _options.DefaultHeaders)
            {
                if (templated is not null && templated.SuppressedDefaultHeaders.Contains(name))
                    continue;
                AddHeaderIfAbsent(request, name, value);
            }

            ApplyTenant(request, templated);

            if (!string.IsNullOrEmpty(_options.CorrelationIdHeader))
                AddHeaderIfAbsent(request, _options.CorrelationIdHeader, Guid.NewGuid().ToString());
        }
        else if (templated.TenantOverride is not null)
        {
            ApplyTenant(request, templated);
        }

        if (templated is not null)
            templated.Prepared = true;
    }

    private void ApplyAuthentication(TemplatedRestRequest request)
    {
        var provider = _options.AuthenticationProvider;
        if (provider is null || ReferenceEquals(provider, request.BuiltWith))
            return;

        // The request was built with the process-wide provider (builder.Build()); this service has its own
        if (request.InjectedAuthenticationHeader is not null)
            RemoveHeader(request, request.InjectedAuthenticationHeader);

        switch (request.Authentication)
        {
            case RequestAuthentication.None:
                RemoveHeader(request, provider.HeaderName);
                break;

            case RequestAuthentication.Identity:
                var identityHeader = provider.GetIdentityHeader(
                    request.Identity!, TokenProvider.GetRequiredToken(request.Identity!));
                RemoveHeader(request, identityHeader.Name);
                request.AddHeader(identityHeader.Name, identityHeader.Value);
                break;

            default:
                if (!HasHeader(request, provider.HeaderName) && provider.GetAuthenticationHeader() is { } header)
                    AddHeaderIfAbsent(request, header.Name, header.Value);
                break;
        }
    }

    private void ApplyTenant(RestRequest request, TemplatedRestRequest? templated)
    {
        if (string.IsNullOrEmpty(_options.TenantHeaderName) || templated is { SuppressTenant: true })
            return;

        if (templated?.TenantOverride is { } tenant)
        {
            RemoveHeader(request, _options.TenantHeaderName);
            request.AddHeader(_options.TenantHeaderName, tenant);
        }
        else if (!string.IsNullOrEmpty(_options.TenantValue))
        {
            AddHeaderIfAbsent(request, _options.TenantHeaderName, _options.TenantValue);
        }
    }

    private static bool HasHeader(RestRequest request, string name) =>
        request.Parameters.Any(p => p.Type == ParameterType.HttpHeader
                                    && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private static void AddHeaderIfAbsent(RestRequest request, string name, string value)
    {
        if (!HasHeader(request, name))
            request.AddHeader(name, value);
    }

    private static void RemoveHeader(RestRequest request, string name)
    {
        var existing = request.Parameters
            .Where(p => p.Type == ParameterType.HttpHeader
                        && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var parameter in existing)
            request.RemoveParameter(parameter);
    }

    private void ValidateResponse(RestRequest request, RestResponse response)
        => ResponseValidators.Run(new ResponseValidationContext(
            _serviceName, request, (request as TemplatedRestRequest)?.PathTemplate, response));

    private async Task<TResponse> ExecuteWithRetryAsync<TResponse>(
        RestRequest request, Func<Task<TResponse>> send) where TResponse : RestResponse
    {
        var response = await send();
        if (request is TemplatedRestRequest { SkipRetry: true })
            return response;

        for (var attempt = 1; attempt <= RetryCount && ShouldRetry(request.Method, response); attempt++)
        {
            var delay = RetryAfter(response, _options.MaxRetryAfterSeconds)
                        ?? TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt - 1));
            _logger.Warning("[{Service}] {Method} {Resource} failed ({Status}{Error}) — retry {Attempt}/{Max} in {Delay} ms",
                _serviceName, request.Method, request.Resource, (int)response.StatusCode,
                response.ErrorMessage is null ? "" : $", {response.ErrorMessage}",
                attempt, RetryCount, delay.TotalMilliseconds);

            await Task.Delay(delay);
            response = await send();
        }

        return response;
    }

    /// <summary>
    /// Decides whether a response is worth retrying.
    /// <list type="bullet">
    ///   <item>Idempotent methods (GET, HEAD, OPTIONS, PUT, DELETE): retried on
    ///   network errors, timeouts and 5xx responses.</item>
    ///   <item>Non-idempotent methods (POST, PATCH): retried only when no HTTP
    ///   response was received at all (e.g. connection refused) — a 5xx or a
    ///   timeout may mean the server already applied the change, and a retry
    ///   would create duplicates.</item>
    ///   <item>429 Too Many Requests: retried for every method — the server did not process the
    ///   request — after the time given in <c>Retry-After</c>.</item>
    /// </list>
    /// Other 4xx responses are never retried — they are valid API behaviour under test.
    /// </summary>
    internal static bool ShouldRetry(Method method, RestResponse response)
    {
        if ((int)response.StatusCode == 429)
            return true;

        var noResponse = response.StatusCode == 0 && response.ResponseStatus != ResponseStatus.TimedOut;
        if (!IdempotentMethods.Contains(method))
            return noResponse;

        return noResponse
            || response.ResponseStatus == ResponseStatus.TimedOut
            || (int)response.StatusCode >= 500;
    }

    /// <summary>
    /// The wait requested by a <c>Retry-After</c> header (seconds or an HTTP date), capped at
    /// <paramref name="maxSeconds"/>; null when the response has none.
    /// </summary>
    internal static TimeSpan? RetryAfter(RestResponse response, int maxSeconds)
    {
        var value = response.Headers?
            .FirstOrDefault(h => string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?
            .Value?.ToString();
        if (string.IsNullOrWhiteSpace(value))
            return null;

        TimeSpan wait;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            wait = TimeSpan.FromSeconds(seconds);
        else if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until))
            wait = until - DateTimeOffset.UtcNow;
        else
            return null;

        if (wait < TimeSpan.Zero)
            wait = TimeSpan.Zero;
        var cap = TimeSpan.FromSeconds(Math.Max(maxSeconds, 0));
        return wait > cap ? cap : wait;
    }

    public void Dispose()
    {
        _client?.Dispose();
        GC.SuppressFinalize(this);
    }
}
