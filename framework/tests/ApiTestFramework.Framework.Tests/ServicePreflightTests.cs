using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Core.Preflight;
using ApiTestFramework.Framework.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace ApiTestFramework.Framework.Tests;

[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Preflight")]
[Category("Unit")]
public class ServicePreflightTests : BaseTest
{
    private RecordingHttpStub _up = null!;
    private RecordingHttpStub _protected = null!;
    private RecordingHttpStub _broken = null!;

    [SetUp]
    public void StartStubs()
    {
        _up = new RecordingHttpStub(200);
        _protected = new RecordingHttpStub(401);
        _broken = new RecordingHttpStub(503);
    }

    [TearDown]
    public void StopStubs()
    {
        _up.Dispose();
        _protected.Dispose();
        _broken.Dispose();
    }

    private TestConfiguration Config(string mode)
    {
        var config = new TestConfiguration
        {
            Preflight = { Mode = mode, HealthPath = "/health", TimeoutSeconds = 2 },
            Tenant = { Value = "acme" },
            Services =
            {
                ["Up"] = new ServiceConfig { BaseUrl = _up.BaseUrl },
                ["Protected"] = new ServiceConfig { BaseUrl = _protected.BaseUrl + "/", HealthPath = "ready" },
                ["Broken"] = new ServiceConfig { BaseUrl = _broken.BaseUrl },
                ["Down"] = new ServiceConfig { BaseUrl = $"http://127.0.0.1:{RecordingHttpStub.FreePort()}" },
                ["NotInProfile"] = new ServiceConfig { BaseUrl = "http://127.0.0.1:9" },
            },
            Profile = { Name = "acme", Services = { "Up", "Protected", "Broken", "Down" } }
        };
        return config;
    }

    [Test]
    public async Task Off_ProbesNothing()
    {
        var config = Config("Off");

        var report = await ServicePreflight.RunAsync(config, new ServiceCatalog(config));

        report.Services.Should().BeEmpty();
        _up.Hits.Should().Be(0);
    }

    [Test]
    public async Task Report_ProbesEnabledServices_AndKeepsTheRunGoing()
    {
        var config = Config("Report");
        var catalog = new ServiceCatalog(config);

        var report = await ServicePreflight.RunAsync(config, catalog);

        report.Services.Select(s => s.Service).Should().BeEquivalentTo("Up", "Protected", "Broken", "Down");
        report.Unreachable.Select(s => s.Service).Should().BeEquivalentTo("Broken", "Down");
        report.Services.Single(s => s.Service == "Protected").Reachable.Should().BeTrue("401 proves the service is up");
        catalog.IsEnabled("Broken").Should().BeTrue("Report mode changes nothing");

        _up.Last.PathAndQuery.Should().Be("/health");
        _up.Last.Header("X-Tenant-Id").Should().Be("acme");
        _protected.Last.PathAndQuery.Should().Be("/ready", "a service can have its own health path");
        report.Describe().Should().Contain("2 of 4 service(s) reachable").And.Contain("[ ] Broken: HTTP 503");
    }

    [Test]
    public async Task Skip_MarksUnreachableServicesUnavailable()
    {
        var config = Config("Skip");
        var catalog = new ServiceCatalog(config);

        await ServicePreflight.RunAsync(config, catalog);

        catalog.GetAvailability("Up").IsAvailable.Should().BeTrue();
        catalog.GetAvailability("Broken").Status.Should().Be(ServiceStatus.Unavailable);
        catalog.GetAvailability("Broken").Reason.Should().Contain("HTTP 503");
        catalog.GetAvailability("Down").Status.Should().Be(ServiceStatus.Unavailable);
    }

    [Test]
    public async Task Fail_AbortsTheRun_NamingEveryUnreachableService()
    {
        var config = Config("Fail");

        var act = () => ServicePreflight.RunAsync(config, new ServiceCatalog(config));

        (await act.Should().ThrowAsync<PreflightFailedException>())
            .WithMessage("*2 service(s) not reachable*")
            .Which.Report.Unreachable.Should().HaveCount(2);
    }

    [Test]
    public async Task Fail_Passes_WhenEverythingAnswers()
    {
        var config = Config("Fail");
        config.Profile.Services.RemoveAll(s => s is "Broken" or "Down");

        var report = await ServicePreflight.RunAsync(config, new ServiceCatalog(config));

        report.AllReachable.Should().BeTrue();
    }

    [Test]
    public async Task UnknownMode_IsRejected()
    {
        var config = Config("Maybe");

        var act = () => ServicePreflight.RunAsync(config, new ServiceCatalog(config));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Maybe*Off, Report, Skip, Fail*");
    }
}
