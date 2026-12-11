using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Auth;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using RestSharp;

namespace ApiTestFramework.Framework.Tests;

[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("RequestBuilder")]
[Category("Unit")]
[NonParallelizable] // AuthenticationContext / TokenProvider / ApiJson are static
public class RequestBuilderExtensionsTests : BaseTest
{
    [TearDown]
    public void Restore()
    {
        AuthenticationContext.Reset();
        TokenProvider.Clear();
        ApiJson.Reset();
    }

    private static string? Header(RestRequest request, string name) =>
        request.Parameters.FirstOrDefault(p => p.Type == ParameterType.HttpHeader
            && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();

    [TestCase("a/b", "/items/a%2Fb")]
    [TestCase("50% off", "/items/50%25%20off")]
    [TestCase("x?y#z", "/items/x%3Fy%23z")]
    [TestCase("zażółć", "/items/za%C5%BC%C3%B3%C5%82%C4%87")]
    [TestCase("jane@example.com", "/items/jane@example.com")]
    [TestCase("2024-06-01T10:00:00", "/items/2024-06-01T10:00:00")]
    [TestCase("a+b=c", "/items/a+b=c")]
    public void PathSegments_AreEncodedAsOneSegment(string value, string expected)
    {
        var request = RequestFactory.Get("/items/{id}").WithPathSegment("id", value).WithoutAuth().Build();

        request.Resource.Should().Be(expected);
    }

    [Test]
    public void PathSegment_CanBeInsertedVerbatim()
    {
        var request = RequestFactory.Get("/items/{id}").WithPathSegment("id", "a/b", encode: false).WithoutAuth().Build();

        request.Resource.Should().Be("/items/a/b");
    }

    [Test]
    public void PathSegment_FormatsNumbersCultureInvariantly()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("pl-PL");
        try
        {
            RequestFactory.Get("/prices/{value}").WithPathSegment("value", 12.5m).WithoutAuth().Build()
                .Resource.Should().Be("/prices/12.5");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Test]
    public void TemplateIsKept_ForContractValidation()
    {
        var request = (TemplatedRestRequest)RequestFactory.Get("/items/{id}").WithPathSegment("id", "a/b").WithoutAuth().Build();

        request.PathTemplate.Should().Be("/items/{id}");
    }

    [Test]
    public void AddQueryParameter_RepeatsAName_WithQueryParameter_ReplacesIt()
    {
        var request = RequestFactory.Get("/orders")
            .WithQueryParameter("page", "1")
            .AddQueryParameter("status", "New")
            .AddQueryParameter("status", "Paid")
            .WithQueryParameter("page", "2")
            .WithoutAuth()
            .Build();

        var query = request.Parameters.Where(p => p.Type == ParameterType.QueryString)
            .Select(p => $"{p.Name}={p.Value}").ToList();
        query.Should().BeEquivalentTo("status=New", "status=Paid", "page=2");
    }

    [Test]
    public void HeaderNames_AreCaseInsensitive()
    {
        var request = RequestFactory.Get("/x").WithHeader("X-Trace", "1").WithHeader("x-trace", "2").WithoutAuth().Build();

        request.Parameters.Count(p => p.Type == ParameterType.HttpHeader).Should().Be(1);
        Header(request, "X-Trace").Should().Be("2");
    }

    [Test]
    public void WithoutAuth_DoesNotAskTheProviderForAToken()
    {
        var provider = new ThrowingProvider();
        AuthenticationContext.Provider = provider;

        var request = RequestFactory.Get("/login").WithHeader("X-Key", "explicit").WithoutAuth().Build();

        Header(request, "X-Key").Should().BeNull("WithoutAuth removes the provider's header even when set explicitly");
    }

    [Test]
    public void AsIdentity_UsesTheProvidersHeaderAndScheme_WithoutFetchingTheDefaultToken()
    {
        TokenProvider.SetToken("auditor", "aud-1");

        AuthenticationContext.Provider = new ThrowingProvider();
        Header(RequestFactory.Get("/x").AsIdentity("auditor").Build(), "X-Key").Should().Be("Bearer aud-1");

        AuthenticationContext.Provider = new SessionTokenAuthenticationProvider("X-Session", "Token");
        Header(RequestFactory.Get("/x").AsIdentity("auditor").Build(), "X-Session").Should().Be("Token aud-1");

        AuthenticationContext.Provider = new ApiKeyAuthenticationProvider("default-key", "X-Api-Key");
        Header(RequestFactory.Get("/x").AsIdentity("auditor").Build(), "X-Api-Key").Should().Be("aud-1");
    }

    [Test]
    public void AsIdentity_ForAnUnknownIdentity_ExplainsHowToRegisterIt()
    {
        var act = () => RequestFactory.Get("/x").AsIdentity("ghost").Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'ghost'*TokenProvider.SetToken*")
            .And.Message.Should().NotContain("AuthServiceSteps", "the framework knows no product code");
    }

    [Test]
    public void BodyWithContentType_UsesTheSharedJsonOptions()
    {
        ApiJson.Options = ApiJson.Create(new SerializationConfig { NamingPolicy = "SnakeCase", EnumsAsStrings = true, IgnoreNullValues = true });

        var request = RequestFactory.Patch("/x", new { OrderStatus = DayOfWeek.Friday, CustomerNote = (string?)null })
            .WithContentType("application/merge-patch+json").WithoutAuth().Build();

        request.Parameters.Single(p => p.Type == ParameterType.RequestBody).Value
            .Should().Be("""{"order_status":"Friday"}""");
    }

    [Test]
    public void ApiJson_DefaultsMatchWebDefaults_AndRejectUnknownPolicies()
    {
        System.Text.Json.JsonSerializer.Serialize(new { ProductId = 1, Day = DayOfWeek.Monday }, ApiJson.Create(new SerializationConfig()))
            .Should().Be("""{"productId":1,"day":1}""");
        System.Text.Json.JsonSerializer.Serialize(new { ProductId = 1 }, ApiJson.Create(new SerializationConfig { NamingPolicy = "None" }))
            .Should().Be("""{"ProductId":1}""");

        var act = () => ApiJson.Create(new SerializationConfig { NamingPolicy = "Shouting" });
        act.Should().Throw<InvalidOperationException>().WithMessage("*Shouting*Supported*");
    }

    [Test]
    public void OAuth2TokenUrl_FollowsTheTokenService_AndCarriesTheTenant()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Services:Identity:BaseUrl"] = "https://identity.acme.test/",
            ["Tenant:Value"] = "acme",
            ["Tenant:HeaderName"] = "X-Org",
        }).Build();
        var options = new AuthenticationOptions
        {
            Mode = "OAuth2ClientCredentials",
            OAuth2 = { Service = "Identity", TokenPath = "oauth/token" }
        };

        AuthenticationProviderFactory.Resolve(options, configuration);

        options.OAuth2.TokenUrl.Should().Be("https://identity.acme.test/oauth/token");
        options.OAuth2.Headers.Should().Contain("X-Org", "acme");
    }

    [Test]
    public void OAuth2Service_WithoutBaseUrl_IsAConfigurationError()
    {
        var configuration = new ConfigurationBuilder().Build();
        var options = new AuthenticationOptions { OAuth2 = { Service = "Identity" } };

        var act = () => AuthenticationProviderFactory.Resolve(options, configuration);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Services:Identity:BaseUrl*");
    }

    [Test]
    public void ExplicitTokenUrl_IsNotReplaced()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Services:Identity:BaseUrl"] = "https://identity.test",
        }).Build();
        var options = new AuthenticationOptions { OAuth2 = { TokenUrl = "https://sso.test/token", Service = "Identity" } };

        AuthenticationProviderFactory.Resolve(options, configuration);

        options.OAuth2.TokenUrl.Should().Be("https://sso.test/token");
        options.OAuth2.Headers.Should().BeEmpty("no tenant is configured");
    }

    /// <summary>A provider whose token endpoint must not be hit for anonymous / identity requests.</summary>
    private sealed class ThrowingProvider : IAuthenticationProvider
    {
        public string HeaderName => "X-Key";

        public AuthenticationHeader? GetAuthenticationHeader() =>
            throw new InvalidOperationException("the default token was requested");
    }
}
