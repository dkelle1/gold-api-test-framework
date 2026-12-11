using System.Text;
using System.Text.Json;
using ApiTestFramework.Core.Auth;
using RestSharp;

namespace ApiTestFramework.Core.Client;

/// <summary>
/// Generic fluent request builder for constructing REST API requests.
/// Supports path, query parameters, headers, body, authentication, and more.
/// </summary>
public class RequestBuilder
{
    private string _resource = string.Empty;
    private Method _method = Method.Get;
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<KeyValuePair<string, string>> _queryParameters = new();
    private readonly Dictionary<string, string> _pathSegments = new();
    private readonly HashSet<string> _suppressedDefaultHeaders = new(StringComparer.OrdinalIgnoreCase);
    private object? _body;
    private string? _contentType;
    private int? _timeoutSeconds;
    private string? _identity;
    private string? _tenant;
    private bool _suppressAuth;
    private bool _suppressTenant;
    private bool _suppressDefaultHeaders;
    private bool _skipResponseValidation;
    private bool _skipRetry;

    private RequestBuilder() { }

    public static RequestBuilder Create() => new();

    /// <summary>
    /// Sets the HTTP method (GET, POST, PUT, DELETE, PATCH).
    /// </summary>
    public RequestBuilder WithMethod(Method method)
    {
        _method = method;
        return this;
    }

    /// <summary>
    /// Sets the resource path (e.g., "/api/products/{id}").
    /// </summary>
    public RequestBuilder WithPath(string path)
    {
        _resource = path;
        return this;
    }

    /// <summary>
    /// Adds a path segment parameter (replaces {key} in the path). The value is percent-encoded as a
    /// single segment: "/", "?", "#", "%", spaces and non-ASCII characters cannot change the route.
    /// </summary>
    public RequestBuilder WithPathSegment(string name, object value)
        => WithPathSegment(name, value, encode: true);

    /// <summary>
    /// Adds a path segment parameter; <paramref name="encode"/> false inserts the value verbatim
    /// (already encoded values, or a deliberately malformed path).
    /// </summary>
    public RequestBuilder WithPathSegment(string name, object value, bool encode)
    {
        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        _pathSegments[name] = encode ? EncodePathSegment(text) : text;
        return this;
    }

    /// <summary>
    /// Sets a query parameter (replaces earlier values of the same name).
    /// </summary>
    public RequestBuilder WithQueryParameter(string name, string value)
    {
        _queryParameters.RemoveAll(p => p.Key == name);
        _queryParameters.Add(new KeyValuePair<string, string>(name, value));
        return this;
    }

    /// <summary>
    /// Adds a query parameter and keeps earlier values of the same name — for repeated parameters
    /// such as <c>?status=New&amp;status=Paid</c>.
    /// </summary>
    public RequestBuilder AddQueryParameter(string name, string value)
    {
        _queryParameters.Add(new KeyValuePair<string, string>(name, value));
        return this;
    }

    /// <summary>
    /// Sets multiple query parameters.
    /// </summary>
    public RequestBuilder WithQueryParameters(Dictionary<string, string> parameters)
    {
        foreach (var param in parameters)
        {
            WithQueryParameter(param.Key, param.Value);
        }
        return this;
    }

    /// <summary>
    /// Adds a custom header to the request.
    /// An explicit Authorization header overrides AsIdentity/WithoutAuth.
    /// </summary>
    public RequestBuilder WithHeader(string name, string value)
    {
        _headers[name] = value;
        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
        {
            _identity = null;
            _suppressAuth = false;
        }
        return this;
    }

    /// <summary>
    /// Adds multiple headers.
    /// </summary>
    public RequestBuilder WithHeaders(Dictionary<string, string> headers)
    {
        foreach (var header in headers)
        {
            WithHeader(header.Key, header.Value);
        }
        return this;
    }

    /// <summary>
    /// Adds a Bearer token authorization header.
    /// </summary>
    public RequestBuilder WithBearerToken(string token)
    {
        _headers["Authorization"] = $"Bearer {token}";
        _identity = null;
        _suppressAuth = false;
        return this;
    }

    /// <summary>
    /// Sends the request as the given named identity (e.g. "admin").
    /// The token is resolved from TokenProvider at build time and overrides
    /// the default auto-injected token. The last auth-related call wins.
    /// </summary>
    public RequestBuilder AsIdentity(string identity)
    {
        _identity = identity;
        _headers.Remove("Authorization");
        _suppressAuth = false;
        return this;
    }

    /// <summary>
    /// Sends the request without any Authorization header, disabling automatic
    /// token injection. Useful for unauthorized (401) test scenarios.
    /// </summary>
    public RequestBuilder WithoutAuth()
    {
        _suppressAuth = true;
        _identity = null;
        _headers.Remove("Authorization");
        return this;
    }

    /// <summary>
    /// Sends the request for another tenant than the configured one (<c>Tenant:Value</c>), using the
    /// configured tenant header. For cross-tenant isolation tests.
    /// </summary>
    public RequestBuilder WithTenant(string tenant)
    {
        _tenant = tenant;
        _suppressTenant = false;
        return this;
    }

    /// <summary>Sends the request without the tenant header.</summary>
    public RequestBuilder WithoutTenant()
    {
        _tenant = null;
        _suppressTenant = true;
        return this;
    }

    /// <summary>Leaves out one of the configured default headers (<c>DefaultHeaders</c> / <c>Services:X:Headers</c>).</summary>
    public RequestBuilder WithoutDefaultHeader(string name)
    {
        _suppressedDefaultHeaders.Add(name);
        return this;
    }

    /// <summary>Leaves out every configured default header, the tenant header and the correlation id.</summary>
    public RequestBuilder WithoutDefaultHeaders()
    {
        _suppressDefaultHeaders = true;
        return this;
    }

    /// <summary>
    /// Sends the request exactly once, whatever the client's retry count — for tests that expect
    /// the failure itself (rate limiting, fault injection).
    /// </summary>
    public RequestBuilder WithoutRetry()
    {
        _skipRetry = true;
        return this;
    }

    /// <summary>
    /// Sets the request body (will be serialized as JSON by default).
    /// </summary>
    public RequestBuilder WithBody(object body)
    {
        _body = body;
        return this;
    }

    /// <summary>
    /// Sends the body with the given content type (e.g. "application/merge-patch+json").
    /// A string body is sent as-is; any other object is serialized as JSON (camelCase).
    /// Without this call the body is sent as application/json.
    /// </summary>
    public RequestBuilder WithContentType(string contentType)
    {
        _contentType = contentType;
        return this;
    }

    /// <summary>
    /// Skips the registered response validators (e.g. contract validation) for this request —
    /// for requests that deliberately provoke undocumented behaviour.
    /// </summary>
    public RequestBuilder WithoutResponseValidation()
    {
        _skipResponseValidation = true;
        return this;
    }

    /// <summary>
    /// Sets a custom timeout for the request.
    /// </summary>
    public RequestBuilder WithTimeout(int seconds)
    {
        _timeoutSeconds = seconds;
        return this;
    }

    /// <summary>
    /// Builds the RestRequest from the configured parameters.
    /// Auth resolution order: WithoutAuth() sends no authentication header at all;
    /// AsIdentity() uses the named token from TokenProvider, in the header and scheme of the active
    /// provider; an explicitly set header is kept as-is; otherwise the header produced by the active
    /// <see cref="AuthenticationContext.Provider"/> (Bearer token, API key,
    /// OAuth2, ... depending on configuration) is auto-injected. An <see cref="ApiClient"/> with its own
    /// provider (<c>Services:X:Authentication</c>) applies that provider instead when it sends the request.
    /// </summary>
    public RestRequest Build() => Build(AuthenticationContext.Provider);

    /// <summary>Builds the request authenticated by <paramref name="provider"/> instead of the process-wide one.</summary>
    internal TemplatedRestRequest Build(IAuthenticationProvider provider)
    {
        var headers = new Dictionary<string, string>(_headers, StringComparer.OrdinalIgnoreCase);
        var authentication = RequestAuthentication.Default;
        string? injectedHeader = null;

        if (_suppressAuth)
        {
            // No token is requested for a request that must not carry one
            authentication = RequestAuthentication.None;
            headers.Remove("Authorization");
            headers.Remove(provider.HeaderName);
        }
        else if (_identity != null)
        {
            authentication = RequestAuthentication.Identity;
            var identityHeader = provider.GetIdentityHeader(_identity, TokenProvider.GetRequiredToken(_identity));
            headers[identityHeader.Name] = identityHeader.Value;
            injectedHeader = identityHeader.Name;
        }
        else
        {
            var authHeader = provider.GetAuthenticationHeader();
            if (authHeader is not null && !headers.ContainsKey(authHeader.Name))
            {
                headers[authHeader.Name] = authHeader.Value;
                injectedHeader = authHeader.Name;
            }
        }

        var resource = _resource;

        // Replace path segments
        foreach (var segment in _pathSegments)
        {
            resource = resource.Replace($"{{{segment.Key}}}", segment.Value);
        }

        var request = new TemplatedRestRequest(resource, _method, _resource)
        {
            SkipResponseValidation = _skipResponseValidation,
            SkipRetry = _skipRetry,
            Authentication = authentication,
            Identity = _identity,
            InjectedAuthenticationHeader = injectedHeader,
            BuiltWith = provider,
            TenantOverride = _tenant,
            SuppressTenant = _suppressTenant,
            SuppressDefaultHeaders = _suppressDefaultHeaders,
            SuppressedDefaultHeaders = new HashSet<string>(_suppressedDefaultHeaders, StringComparer.OrdinalIgnoreCase),
        };

        // Add query parameters
        foreach (var param in _queryParameters)
        {
            request.AddQueryParameter(param.Key, param.Value);
        }

        // Add headers
        foreach (var header in headers)
        {
            request.AddHeader(header.Key, header.Value);
        }

        // Add body
        if (_body != null)
        {
            if (_contentType != null)
            {
                var text = _body as string ?? JsonSerializer.Serialize(_body, ApiJson.Options);
                request.AddStringBody(text, _contentType);
            }
            else
            {
                request.AddJsonBody(_body);
            }
        }

        // Set timeout
        if (_timeoutSeconds.HasValue)
        {
            request.Timeout = TimeSpan.FromSeconds(_timeoutSeconds.Value);
        }

        return request;
    }

    /// <summary>
    /// Percent-encodes a value for use as one path segment (RFC 3986 "pchar" characters stay as they
    /// are, so e-mail addresses, GUIDs and dates remain readable).
    /// </summary>
    internal static string EncodePathSegment(string value)
    {
        const string allowed = "-._~!$&'()*+,;=:@";
        StringBuilder? encoded = null;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var keep = c < 128 && (char.IsAsciiLetterOrDigit(c) || allowed.Contains(c));
            if (keep)
            {
                encoded?.Append(c);
                continue;
            }

            encoded ??= new StringBuilder(value, 0, i, value.Length + 8);
            var length = char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]) ? 2 : 1;
            foreach (var b in Encoding.UTF8.GetBytes(value.Substring(i, length)))
                encoded.Append('%').Append(b.ToString("X2"));
            i += length - 1;
        }

        return encoded?.ToString() ?? value;
    }
}
