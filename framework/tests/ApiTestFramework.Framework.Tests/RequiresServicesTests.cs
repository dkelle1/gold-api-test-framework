using Allure.NUnit.Attributes;
using Autofac;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Core.DI;
using FluentAssertions;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace ApiTestFramework.Framework.Tests;

/// <summary>
/// [RequiresServices] / [RequiresServiceVersion] and the DI safety net: a service outside the customer
/// profile skips tests instead of failing them; an unknown service is an error.
/// </summary>
[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Customer Profiles")]
[Category("Unit")]
[NonParallelizable] // replaces the static ServiceCatalog.Current / container
public class RequiresServicesTests : BaseTest
{
    [SetUp]
    public void UseProfile()
    {
        var config = new TestConfiguration
        {
            Services =
            {
                ["Billing"] = new ServiceConfig { BaseUrl = "http://localhost:1", Version = "2.1" },
                ["Inventory"] = new ServiceConfig { BaseUrl = "http://localhost:2" },
                ["Shipping"] = new ServiceConfig { BaseUrl = "http://localhost:3" },
                ["NoUrl"] = new ServiceConfig(),
            },
            Profile = { Name = "acme", Services = { "Billing", "Inventory", "NoUrl" } }
        };
        ServiceCatalog.Current = new ServiceCatalog(config);
        ContainerProvider.Initialize(builder => builder.RegisterModule(new ApiClientModule(config, ServiceCatalog.Current)));
    }

    [TearDown]
    public void Restore()
    {
        ContainerProvider.Dispose();
        ServiceCatalog.Reset();
    }

    private static Test Apply(IApplyToTest attribute)
    {
        var test = new TestSuite("sample");
        attribute.ApplyToTest(test);
        return test;
    }

    [Test]
    public void ServicesOfTheProfile_LeaveTheTestRunnable()
    {
        var test = Apply(new RequiresServicesAttribute("Billing", "Inventory"));

        test.RunState.Should().Be(RunState.Runnable);
    }

    [Test]
    public void ServiceOutsideTheProfile_SkipsTheTest_WithTheReason()
    {
        var test = Apply(new RequiresServicesAttribute("Billing", "Shipping"));

        test.RunState.Should().Be(RunState.Ignored);
        test.Properties.Get(PropertyNames.SkipReason).Should().Be("Service 'Shipping' is not part of customer profile 'acme'.");
    }

    [Test]
    public void InBaseTestFixtures_TheSkipIsDeferredToRunTime_SoThatItReachesTheReport()
    {
        var fixture = new TestFixture(new TypeWrapper(typeof(BaseTestLifecycleTests.DeclaresShipping)));

        new RequiresServicesAttribute("Shipping").ApplyToTest(fixture);

        fixture.RunState.Should().Be(RunState.Runnable);
        fixture.Properties.Get(RequiresServicesAttribute.SkipReasonPropertyName)
            .Should().Be("Service 'Shipping' is not part of customer profile 'acme'.");
    }

    [Test]
    public void UnknownService_MakesTheTestInvalid_NotSkipped()
    {
        var test = Apply(new RequiresServicesAttribute("Shiping"));

        test.RunState.Should().Be(RunState.NotRunnable);
        test.Properties.Get(PropertyNames.SkipReason).As<string>().Should().Contain("not in the service catalog");
    }

    [Test]
    public void RequiredServices_BecomeCategoriesAndProperties()
    {
        var test = Apply(new RequiresServicesAttribute("Billing", "Shipping"));

        test.Properties[PropertyNames.Category].Should().BeEquivalentTo(new[] { "Billing", "Shipping" });
        test.Properties[RequiresServicesAttribute.PropertyName].Should().BeEquivalentTo(new[] { "Billing", "Shipping" });
    }

    [Test]
    public void AnAlreadyIgnoredTest_KeepsItsOwnReason()
    {
        var test = new TestSuite("sample") { RunState = RunState.Ignored };
        test.Properties.Set(PropertyNames.SkipReason, "ticket-123");

        new RequiresServicesAttribute("Shipping").ApplyToTest(test);

        test.Properties.Get(PropertyNames.SkipReason).Should().Be("ticket-123");
    }

    [TestCase("2.0", null, RunState.Runnable)]
    [TestCase("2.1", "2.1", RunState.Runnable)]
    [TestCase("3.0", null, RunState.Ignored)]
    [TestCase(null, "2.0", RunState.Ignored)]
    public void VersionRange_SkipsTestsOutsideIt(string? min, string? max, RunState expected)
    {
        var test = Apply(new RequiresServiceVersionAttribute("Billing") { MinVersion = min, MaxVersion = max });

        test.RunState.Should().Be(expected);
        if (expected == RunState.Ignored)
            test.Properties.Get(PropertyNames.SkipReason).As<string>().Should().Contain("runs version 2.1");
    }

    [Test]
    public void VersionRange_RunsTheTest_WhenNoVersionIsConfigured()
    {
        var test = Apply(new RequiresServiceVersionAttribute("Inventory") { MinVersion = "9.0" });

        test.RunState.Should().Be(RunState.Runnable);
    }

    [Test]
    public void VersionRange_ImpliesTheServiceRequirement()
    {
        var test = Apply(new RequiresServiceVersionAttribute("Shipping") { MinVersion = "1.0" });

        test.RunState.Should().Be(RunState.Ignored);
        test.Properties.Get(PropertyNames.SkipReason).As<string>().Should().Contain("not part of customer profile");
    }

    [Test]
    public void ResolvingAClient_OfTheProfile_Works()
    {
        var client = ContainerProvider.ResolveNamed<ApiClient>("Billing");

        client.Options.BaseUrl.Should().Be("http://localhost:1");
        ContainerProvider.ResolveNamed<ApiClient>("billing").Should().BeSameAs(client, "service names are case-insensitive");
    }

    [Test]
    public void ResolvingAClient_OutsideTheProfile_ThrowsServiceNotAvailable()
    {
        var act = () => ContainerProvider.ResolveNamed<ApiClient>("Shipping");

        act.Should().Throw<ServiceNotAvailableException>()
            .WithMessage("*not part of customer profile 'acme'*[RequiresServices(\"Shipping\")]*")
            .Which.Service.Should().Be("Shipping");
    }

    [Test]
    public void ResolvingAnUnknownClient_NamesTheKnownServices()
    {
        var act = () => ContainerProvider.ResolveNamed<ApiClient>("Shiping");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'Shiping'*Known services: [Billing, Inventory, NoUrl, Shipping]*");
    }

    [Test]
    public void EnabledServiceWithoutBaseUrl_IsAConfigurationError_NotASkip()
    {
        var act = () => ContainerProvider.ResolveNamed<ApiClient>("NoUrl");

        act.Should().Throw<InvalidOperationException>().WithMessage("*'NoUrl' is enabled but has no BaseUrl*");
    }
}
