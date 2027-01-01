using System.Net;
using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Auth;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Framework.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;
using RestSharp;

namespace ApiTestFramework.Framework.Tests;

/// <summary>
/// What an ApiClient adds to each request from its options: default headers, the tenant header, a
/// correlation id and its own authentication — verified on the wire against an in-process stub.
/// </summary>
[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("ApiClient Options")]
[Category("Unit")]
[NonParallelizable] // AuthenticationContext / TokenProvider are static
public class ApiClientOptionsTests : BaseTest
{
    private RecordingHttpStub _stub = null!;

    [SetUp]
    public void StartStub()
    {
        _stub = new RecordingHttpStub(200);
        AuthenticationContext.Provider = new StaticTokenAuthenticationProvider("global-token");
        TokenProvider.SetToken("admin", "admin-token");
    }

    [TearDown]
    public void StopStub()
    {
        _stub.Dispose();
        AuthenticationContext.Reset();
        TokenProvider.Clear();
    }

    private ApiClient Client(Func<ApiClientOptions, ApiClientOptions>? configure = null)
    {
        var options = new ApiClientOptions
        {
            BaseUrl = _stub.BaseUrl,
            ServiceName = "Stub",
            DefaultHeaders = new Dictionary<string, string> { ["X-Api-Version"] = "2", ["X-Channel"] = "tests" },
            TenantHeaderName = "X-Tenant-Id",
            TenantValue = "acme",
        };
        return new ApiClient(configure is null ? options : configure(options));
    }

    private static ApiClientOptions With(ApiClientOptions o, IAuthenticationProvider? provider = null, string? correlation = null) => new()
    {
        BaseUrl = o.BaseUrl, ServiceName = o.ServiceName, DefaultHeaders = o.DefaultHeaders,
        TenantHeaderName = o.TenantHeaderName, TenantValue = o.TenantValue,
        AuthenticationProvider = provider, CorrelationIdHeader = correlation ?? string.Empty,
    };

    [Test]
    public async Task DefaultHeaders_AndTenant_AreSentWithEveryRequest()
    {
        using var client = Client();

        await client.SendAsync(RequestFactory.Get("/things"));

        _stub.Last.Header("X-Api-Version").Should().Be("2");
        _stub.Last.Header("X-Channel").Should().Be("tests");
        _stub.Last.Header("X-Tenant-Id").Should().Be("acme");
        _stub.Last.Header("Authorization").Should().Be("Bearer global-token");
    }

    [Test]
    public async Task RequestHeader_WinsOverTheDefault()
    {
        using var client = Client();

        await client.SendAsync(RequestFactory.Get("/things").WithHeader("x-api-version", "3").WithHeader("X-Tenant-Id", "explicit"));

        _stub.Last.Header("X-Api-Version").Should().Be("3");
        _stub.Last.Header("X-Tenant-Id").Should().Be("explicit");
    }

    [Test]
    public async Task WithTenant_SendsAnotherTenant_AndWithoutTenant_None()
    {
        using var client = Client();

        await client.SendAsync(RequestFactory.Get("/a").WithTenant("globex"));
        await client.SendAsync(RequestFactory.Get("/b").WithoutTenant());

        _stub.Requests[0].Header("X-Tenant-Id").Should().Be("globex");
        _stub.Requests[1].Header("X-Tenant-Id").Should().BeNull();
        _stub.Requests[1].Header("X-Api-Version").Should().Be("2", "only the tenant header is left out");
    }

    [Test]
    public async Task WithoutDefaultHeader_LeavesOutOne_WithoutDefaultHeaders_All()
    {
        using var client = Client(o => With(o, correlation: "X-Correlation-Id"));

        await client.SendAsync(RequestFactory.Get("/a").WithoutDefaultHeader("X-Channel"));
        await client.SendAsync(RequestFactory.Get("/b").WithoutDefaultHeaders());

        _stub.Requests[0].Header("X-Channel").Should().BeNull();
        _stub.Requests[0].Header("X-Api-Version").Should().Be("2");
        _stub.Requests[1].Header("X-Api-Version").Should().BeNull();
        _stub.Requests[1].Header("X-Tenant-Id").Should().BeNull();
        _stub.Requests[1].Header("X-Correlation-Id").Should().BeNull();
        _stub.Requests[1].Header("Authorization").Should().Be("Bearer global-token", "authentication is not a default header");
    }

    [Test]
    public async Task CorrelationId_IsAFreshGuidPerRequest()
    {
        using var client = Client(o => With(o, correlation: "X-Correlation-Id"));

        await client.SendAsync(RequestFactory.Get("/a"));
        await client.SendAsync(RequestFactory.Get("/b"));

        var first = _stub.Requests[0].Header("X-Correlation-Id");
        var second = _stub.Requests[1].Header("X-Correlation-Id");
        Guid.TryParse(first, out _).Should().BeTrue();
        second.Should().NotBe(first);
    }

    [Test]
    public async Task RawRestRequest_GetsDefaultsToo()
    {
        using var client = Client();

        await client.ExecuteAsync(new RestRequest("/raw"));

        _stub.Last.Header("X-Tenant-Id").Should().Be("acme");
        _stub.Last.Header("X-Api-Version").Should().Be("2");
    }

    [Test]
    public async Task ExecutingTheSameRequestTwice_DoesNotDuplicateHeaders()
    {
        using var client = Client(o => With(o, correlation: "X-Correlation-Id"));
        var request = RequestFactory.Get("/twice").Build();

        await client.ExecuteAsync(request);
        await client.ExecuteAsync(request);

        _stub.Requests[1].Header("X-Tenant-Id").Should().Be("acme");
        _stub.Requests[1].Header("X-Correlation-Id").Should().Be(_stub.Requests[0].Header("X-Correlation-Id"));
    }

    [Test]
    public async Task PerServiceProvider_ReplacesTheGlobalOne()
    {
        using var client = Client(o => With(o, new ApiKeyAuthenticationProvider("service-key", "X-Service-Key")));

        await client.SendAsync(RequestFactory.Get("/via-send"));
        await client.ExecuteAsync(RequestFactory.Get("/via-build").Build()); // built with the global provider

        foreach (var request in _stub.Requests)
        {
            request.Header("X-Service-Key").Should().Be("service-key");
            request.Header("Authorization").Should().BeNull("the global token must not leak to a service with its own scheme");
        }
    }

    [Test]
    public async Task PerServiceProvider_IsNotAskedByOtherClients_AndGlobalNotBySend()
    {
        var global = new CountingProvider("Authorization", "Bearer g");
        var own = new CountingProvider("X-Own", "o");
        AuthenticationContext.Provider = global;
        using var client = Client(o => With(o, own));

        await client.SendAsync(RequestFactory.Get("/a"));

        own.Calls.Should().Be(1);
        global.Calls.Should().Be(0, "SendAsync builds the request with the client's own provider");
    }

    [Test]
    public async Task PerServiceProvider_RespectsWithoutAuth_AsIdentity_AndExplicitHeaders()
    {
        using var client = Client(o => With(o, new ApiKeyAuthenticationProvider("service-key", "X-Service-Key")));

        await client.SendAsync(RequestFactory.Get("/anonymous").WithoutAuth());
        await client.SendAsync(RequestFactory.Get("/identity").AsIdentity("admin"));
        await client.SendAsync(RequestFactory.Get("/explicit").WithHeader("X-Service-Key", "mine"));
        await client.ExecuteAsync(RequestFactory.Get("/identity-built").AsIdentity("admin").Build());
        await client.ExecuteAsync(RequestFactory.Get("/anonymous-built").WithoutAuth().Build());

        _stub.Requests[0].Header("X-Service-Key").Should().BeNull();
        _stub.Requests[0].Header("Authorization").Should().BeNull();
        _stub.Requests[1].Header("X-Service-Key").Should().Be("admin-token", "an API-key service gets the identity's key in its header");
        _stub.Requests[2].Header("X-Service-Key").Should().Be("mine");
        _stub.Requests[3].Header("X-Service-Key").Should().Be("admin-token");
        _stub.Requests[3].Header("Authorization").Should().BeNull();
        _stub.Requests[4].Header("X-Service-Key").Should().BeNull();
        _stub.Requests[4].Header("Authorization").Should().BeNull();
    }

    [Test]
    public void FromConfiguration_MergesServiceSettingsOverGlobalDefaults()
    {
        var config = new TestConfiguration
        {
            DefaultTimeoutSeconds = 30,
            RetryCount = 1,
            CorrelationIdHeader = "X-Request-Id",
            DefaultHeaders = { ["X-Api-Version"] = "2", ["X-Channel"] = "tests" },
            Tenant = { HeaderName = "X-Org", Value = "acme" },
            Services =
            {
                ["Billing"] = new ServiceConfig
                {
                    BaseUrl = "http://billing", TimeoutSeconds = 5, RetryCount = 3,
                    Headers = { ["x-channel"] = "billing", ["X-Extra"] = "1" },
                    Authentication = new AuthenticationOptions { Mode = "ApiKey", ApiKey = "k" },
                },
                ["External"] = new ServiceConfig { BaseUrl = "http://external", Name = "Partner API", SendTenantHeader = false },
            }
        };

        var billing = ApiClientOptions.FromConfiguration(config, "Billing");
        var external = ApiClientOptions.FromConfiguration(config, "External");

        billing.ServiceName.Should().Be("Billing");
        billing.TimeoutSeconds.Should().Be(5);
        billing.RetryCount.Should().Be(3);
        billing.DefaultHeaders.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["X-Api-Version"] = "2", ["X-Channel"] = "billing", ["X-Extra"] = "1"
        });
        billing.TenantHeaderName.Should().Be("X-Org");
        billing.TenantValue.Should().Be("acme");
        billing.CorrelationIdHeader.Should().Be("X-Request-Id");
        billing.AuthenticationProvider.Should().BeOfType<ApiKeyAuthenticationProvider>();

        external.ServiceName.Should().Be("Partner API");
        external.TimeoutSeconds.Should().Be(30);
        external.RetryCount.Should().Be(1);
        external.TenantValue.Should().BeEmpty("the service opted out of the tenant header");
        external.AuthenticationProvider.Should().BeNull();
    }

    [Test]
    public void EmptyBaseUrl_IsRejected()
    {
        var act = () => new ApiClient(new ApiClientOptions { ServiceName = "Billing" });

        act.Should().Throw<ArgumentException>().WithMessage("*'Billing' has no base URL*");
    }

    [Test]
    public async Task TooManyRequests_IsRetried_AfterRetryAfter_ForAnyMethod()
    {
        using var stub = new RecordingHttpStub(
            new StubResponse(429) { Headers = { ["Retry-After"] = "0" } },
            new StubResponse(201));
        using var client = new ApiClient(new ApiClientOptions { BaseUrl = stub.BaseUrl, ServiceName = "Stub", RetryCount = 2 });

        var response = await client.SendAsync(RequestFactory.Post("/orders", new { Name = "x" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        stub.Hits.Should().Be(2);
    }

    [Test]
    public async Task TooManyRequests_IsNotRetried_WithoutRetryCount_OrWithoutRetry()
    {
        using var stub = new RecordingHttpStub(new StubResponse(429) { Headers = { ["Retry-After"] = "0" } });
        using var noRetries = new ApiClient(stub.BaseUrl, "Stub");
        using var retries = new ApiClient(new ApiClientOptions { BaseUrl = stub.BaseUrl, ServiceName = "Stub", RetryCount = 3 });

        (await noRetries.SendAsync(RequestFactory.Get("/a"))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        stub.Hits.Should().Be(1);

        (await retries.SendAsync(RequestFactory.Get("/b").WithoutRetry())).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        stub.Hits.Should().Be(2, "WithoutRetry sends the request exactly once");
    }

    [TestCase("3", 30, 3.0)]
    [TestCase("120", 30, 30.0)]
    [TestCase("0", 30, 0.0)]
    [TestCase("soon", 30, null)]
    [TestCase(null, 30, null)]
    public void RetryAfter_IsParsedAndCapped(string? header, int cap, double? expectedSeconds)
    {
        var response = new RestResponse
        {
            Headers = header is null
                ? Array.Empty<HeaderParameter>()
                : new[] { new HeaderParameter("Retry-After", header) }
        };

        ApiClient.RetryAfter(response, cap)?.TotalSeconds.Should().Be(expectedSeconds);
        if (expectedSeconds is null)
            ApiClient.RetryAfter(response, cap).Should().BeNull();
    }

    private sealed class CountingProvider : IAuthenticationProvider
    {
        private readonly string _value;

        public CountingProvider(string headerName, string value)
        {
            HeaderName = headerName;
            _value = value;
        }

        public int Calls { get; private set; }

        public string HeaderName { get; }

        public AuthenticationHeader? GetAuthenticationHeader()
        {
            Calls++;
            return new AuthenticationHeader(HeaderName, _value);
        }
    }
}
