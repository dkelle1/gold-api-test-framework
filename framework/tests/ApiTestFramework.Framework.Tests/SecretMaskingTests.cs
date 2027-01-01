using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Logging;
using FluentAssertions;
using NUnit.Framework;
using RestSharp;

namespace ApiTestFramework.Framework.Tests;

/// <summary>Credentials never reach the report: headers, JSON bodies, form bodies and URLs are masked.</summary>
[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Allure Reporting")]
[Category("Unit")]
public class SecretMaskingTests : BaseTest
{
    private static readonly ReportingSettings Masked = new() { Masker = new SecretMasker(new[] { "X-Service-Key" }, new[] { "pin" }) };
    private static readonly ReportingSettings Unmasked = new() { MaskSecrets = false };

    [TestCase("Authorization", "Bearer eyJhbGciOi.payload.sig", "Bearer ***")]
    [TestCase("authorization", "Basic dXNlcjpwYXNz", "Basic ***")]
    [TestCase("X-Api-Key", "abc123", "***")]
    [TestCase("X-Service-Key", "configured", "***")]
    [TestCase("Cookie", "session=abc; theme=dark", "***")]
    [TestCase("Set-Cookie", "session=abc; Path=/; HttpOnly", "***")]
    [TestCase("Authorization", "", "")]
    [TestCase("Accept", "application/json", "application/json")]
    [TestCase("X-Tenant-Id", "acme", "acme")]
    public void Headers_AreMaskedByName(string name, string value, string expected)
    {
        Masked.Masker.MaskHeader(name, value).Should().Be(expected);
    }

    [Test]
    public void JsonBodies_MaskSensitivePropertiesAtAnyDepth()
    {
        const string body = """
            {"username":"jane","password":"S3cret!","profile":{"access_token":"abc","refreshToken":"def","age":30},
             "items":[{"apiKey":"k","name":"n"}],"pin":1234,"token":null,"tokenType":"Bearer"}
            """;

        var masked = Masked.Masker.MaskBody(body, indent: false);

        masked.Should().Be(
            """{"username":"jane","password":"***","profile":{"access_token":"***","refreshToken":"***","age":30},"items":[{"apiKey":"***","name":"n"}],"pin":"***","token":null,"tokenType":"Bearer"}""");
    }

    [Test]
    public void JsonBodies_KeepDatesAndNumbersExactlyAsSent()
    {
        const string body = """{"createdAt":"2024-06-01T10:00:00+02:00","price":10.50,"big":12345678901234567890.123}""";

        Masked.Masker.MaskBody(body, indent: false).Should().Be(body);
    }

    [Test]
    public void FormBodies_AndUrls_MaskSensitiveParameters()
    {
        Masked.Masker.MaskBody("grant_type=client_credentials&client_id=app&client_secret=s3cr3t&scope=api")
            .Should().Be("grant_type=client_credentials&client_id=app&client_secret=***&scope=api");
        Masked.Masker.MaskUrl("https://host/cb?code=1&access_token=abc&state=x")
            .Should().Be("https://host/cb?code=1&access_token=***&state=x");
        Masked.Masker.MaskUrl("https://host/plain").Should().Be("https://host/plain");
    }

    [Test]
    public void OtherText_IsLeftAlone()
    {
        Masked.Masker.MaskBody("<html>password=1</html>").Should().Be("<html>password=1</html>");
        Masked.Masker.MaskBody("plain text with password: x").Should().Be("plain text with password: x");
        Masked.Masker.MaskBody("{not json").Should().Be("{not json");
    }

    [Test]
    public void RequestAttachment_MasksHeadersQueryAndBody()
    {
        var request = new RestRequest("/login", Method.Post)
            .AddHeader("Authorization", "Bearer top-secret")
            .AddHeader("X-Tenant-Id", "acme")
            .AddQueryParameter("api_key", "q-secret")
            .AddQueryParameter("page", "1")
            .AddJsonBody(new { Username = "jane", Password = "S3cret!" });

        var text = AllureRequestLogger.FormatRequest(request, "http://svc", "Auth", Masked);

        text.Should().Contain("Authorization: Bearer ***").And.Contain("X-Tenant-Id: acme")
            .And.Contain("api_key=***").And.Contain("page=1")
            .And.Contain("\"username\": \"jane\"").And.Contain("\"password\": \"***\"");
        text.Should().NotContain("top-secret").And.NotContain("q-secret").And.NotContain("S3cret!");
    }

    [Test]
    public void ResponseAttachment_MasksTokensAndCookies()
    {
        var response = new RestResponse
        {
            StatusCode = System.Net.HttpStatusCode.OK,
            ContentType = "application/json",
            ResponseUri = new Uri("http://svc/login?token=abc"),
            Content = """{"token":"eyJ.secret.jwt","expiresIn":3600}""",
            Headers = new[] { new HeaderParameter("Set-Cookie", "sid=42; HttpOnly"), new HeaderParameter("Server", "Kestrel") }
        };

        var text = AllureRequestLogger.FormatResponse(response, "Auth", Masked);

        text.Should().Contain("\"token\": \"***\"").And.Contain("\"expiresIn\": 3600")
            .And.Contain("Set-Cookie: ***").And.Contain("Server: Kestrel").And.Contain("token=***");
        text.Should().NotContain("eyJ.secret.jwt").And.NotContain("sid=42");
    }

    [Test]
    public void MaskingCanBeSwitchedOff()
    {
        var request = new RestRequest("/login", Method.Post)
            .AddHeader("Authorization", "Bearer visible")
            .AddJsonBody(new { Password = "visible-too" });

        var text = AllureRequestLogger.FormatRequest(request, "http://svc", "Auth", Unmasked);

        text.Should().Contain("Bearer visible").And.Contain("visible-too");
    }

    [Test]
    public void LongBodies_AreTruncated_WhenALimitIsSet()
    {
        var settings = new ReportingSettings { MaxBodyChars = 20 };
        var content = new string('x', 500);

        var text = AllureRequestLogger.FormatContent(content, settings);

        text.Should().StartWith(new string('x', 20)).And.Contain("truncated: 20 of 500 characters");
        AllureRequestLogger.FormatContent(content, new ReportingSettings()).Should().Be(content, "0 means unlimited");
    }

    [Test]
    public void Settings_AreBuiltFromConfiguration()
    {
        var settings = ReportingSettings.FromConfiguration(new Core.Configuration.ReportingConfig
        {
            MaskSecrets = false, Attachments = "onfailure", MaxBodyChars = 1000,
            SensitiveFields = { "nip" }, SensitiveHeaders = { "X-Signature" },
        });

        settings.MaskSecrets.Should().BeFalse();
        settings.Attachments.Should().Be(AttachmentMode.OnFailure);
        settings.MaxBodyChars.Should().Be(1000);
        settings.Masker.IsSensitiveField("NIP").Should().BeTrue();
        settings.Masker.IsSensitiveHeader("x-signature").Should().BeTrue();

        var act = () => ReportingSettings.FromConfiguration(new Core.Configuration.ReportingConfig { Attachments = "Sometimes" });
        act.Should().Throw<InvalidOperationException>().WithMessage("*Sometimes*All, OnFailure, None*");
    }
}
