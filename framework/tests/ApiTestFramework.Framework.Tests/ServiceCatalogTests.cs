using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Configuration;
using FluentAssertions;
using NUnit.Framework;

namespace ApiTestFramework.Framework.Tests;

[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Service Catalog")]
[Category("Unit")]
public class ServiceCatalogTests : BaseTest
{
    private static TestConfiguration Config(params string[] profileServices)
    {
        var config = new TestConfiguration
        {
            Services =
            {
                ["Billing"] = new ServiceConfig { Key = "billing", BaseUrl = "http://localhost:1", Contract = "billing.json" },
                ["Inventory"] = new ServiceConfig { Key = "inventory", BaseUrl = "http://localhost:2" },
                ["Legacy"] = new ServiceConfig { BaseUrl = "http://localhost:3", Enabled = false },
            },
            Profile = { Name = profileServices.Length == 0 ? "" : "acme" }
        };
        config.Profile.Services.AddRange(profileServices);
        return config;
    }

    [Test]
    public void Availability_ExplainsWhyAServiceIsNotPartOfTheRun()
    {
        var catalog = new ServiceCatalog(Config("Billing"));

        catalog.GetAvailability("Billing").Should().BeEquivalentTo(
            new ServiceAvailability("Billing", ServiceStatus.Enabled, ""));
        catalog.GetAvailability("Inventory").Status.Should().Be(ServiceStatus.NotInProfile);
        catalog.GetAvailability("Legacy").Status.Should().Be(ServiceStatus.Disabled);
        catalog.GetAvailability("Typo").Status.Should().Be(ServiceStatus.Unknown);
        catalog.GetAvailability("Typo").Reason.Should().Contain("Known services: Billing, Inventory, Legacy");
    }

    [Test]
    public void FirstUnavailable_ReportsUnknownServicesBeforeSkips()
    {
        var catalog = new ServiceCatalog(Config("Billing"));

        catalog.FirstUnavailable(new[] { "Billing" }).Should().BeNull();
        catalog.FirstUnavailable(new[] { "Inventory", "Typo" })!.Status.Should().Be(ServiceStatus.Unknown);
        catalog.FirstUnavailable(new[] { "Billing", "Inventory" })!.Service.Should().Be("Inventory");
    }

    [Test]
    public void MarkUnavailable_TakesAnEnabledServiceOutOfTheRun()
    {
        var catalog = new ServiceCatalog(Config());

        catalog.MarkUnavailable("Billing", "connection refused");

        catalog.IsEnabled("Billing").Should().BeFalse();
        catalog.GetAvailability("Billing").Status.Should().Be(ServiceStatus.Unavailable);
        catalog.GetAvailability("Billing").Reason.Should().Contain("connection refused");

        catalog.MarkAvailable("Billing");
        catalog.IsEnabled("Billing").Should().BeTrue();
    }

    [Test]
    public void ContractFile_FollowsTheConfiguredVersion()
    {
        var config = Config();
        config.Services["Billing"].Contracts["1.0"] = "billing-v1.json";
        var catalog = new ServiceCatalog(config);

        catalog.GetContractFile("Billing").Should().Be("billing.json", "no version configured");

        config.Services["Billing"].Version = "1.0";
        catalog.GetContractFile("Billing").Should().Be("billing-v1.json");

        config.Services["Billing"].Version = "3.0";
        catalog.GetContractFile("Billing").Should().Be("billing.json", "unknown versions fall back to the default");
        catalog.Validate().Should().ContainSingle().Which.Should().Contain("version '3.0'").And.Contain("1.0");

        catalog.GetContractFile("Inventory").Should().BeNull();
    }

    [Test]
    public void Validate_FindsConfigurationProblems()
    {
        var config = Config("Billing", "Inventory", "Ghost");
        config.Services["Billing"].BaseUrl = "";
        config.Services["Inventory"].BaseUrl = "localhost:5000";
        config.Services["Inventory"].Key = "billing";

        var problems = new ServiceCatalog(config).Validate();

        problems.Should().Contain(p => p.Contains("'Ghost'") && p.Contains("not in the catalog"));
        problems.Should().Contain(p => p.Contains("'Billing'") && p.Contains("no BaseUrl"));
        problems.Should().Contain(p => p.Contains("'Inventory'") && p.Contains("invalid BaseUrl"));
        problems.Should().Contain(p => p.Contains("share the key 'billing'"));
    }

    [Test]
    public void Validate_IgnoresServicesOutsideTheRun()
    {
        var config = Config("Billing");
        config.Services["Inventory"].BaseUrl = "";

        new ServiceCatalog(config).Validate().Should().BeEmpty("Inventory is not part of the profile");
    }

    [Test]
    public void EnsureValid_ThrowsWithEveryProblem()
    {
        var config = Config();
        config.Services["Billing"].BaseUrl = "";
        config.Services["Inventory"].BaseUrl = "";

        var act = () => new ServiceCatalog(config).EnsureValid();

        act.Should().Throw<InvalidOperationException>().WithMessage("*'Billing'*'Inventory'*");
    }

    [Test]
    public void Describe_ShowsEnabledAndSkippedServices()
    {
        var text = new ServiceCatalog(Config("Billing")).Describe();

        text.Should().Contain("1 of 3 enabled for customer profile 'acme'")
            .And.Contain("[x] Billing").And.Contain("[ ] Inventory").And.Contain("NotInProfile");
    }

    [TestCase("2.0", "2", 0)]
    [TestCase("2.10", "2.9", 1)]
    [TestCase("1.9.9", "2.0", -1)]
    [TestCase("v2.1", "2.1.0", 0)]
    [TestCase("2024.06-rc1", "2024.06-rc2", -1)]
    [TestCase("2.0.1", "2.0", 1)]
    public void ServiceVersion_ComparesSegmentWise(string left, string right, int expected)
    {
        ServiceVersion.Compare(left, right).Should().Be(expected);
    }

    [TestCase("2.0", "2.0", null, true)]
    [TestCase("1.9", "2.0", null, false)]
    [TestCase("2.5", "2.0", "2.9", true)]
    [TestCase("3.0", null, "2.9", false)]
    [TestCase("3.0", null, null, true)]
    public void ServiceVersion_IsInRange_IsInclusive(string version, string? min, string? max, bool expected)
    {
        ServiceVersion.IsInRange(version, min, max).Should().Be(expected);
    }
}

[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Contract Validation")]
[Category("Unit")]
public class CatalogContractsTests : BaseTest
{
    private static (TestConfiguration Config, ServiceCatalog Catalog) Setup()
    {
        var config = new TestConfiguration
        {
            Services =
            {
                ["Billing"] = new ServiceConfig
                {
                    BaseUrl = "http://b", Contract = "billing.json", Version = "1.0",
                    Contracts = { ["1.0"] = "billing-v1.json" }
                },
                ["Inventory"] = new ServiceConfig { BaseUrl = "http://i", Contract = "inventory.json", Name = "Stock API" },
                ["Shipping"] = new ServiceConfig { BaseUrl = "http://s", Contract = "shipping.json" },
                ["NoContract"] = new ServiceConfig { BaseUrl = "http://n" },
            },
            Profile = { Name = "acme", Services = { "Billing", "Inventory", "NoContract" } }
        };
        return (config, new ServiceCatalog(config));
    }

    [Test]
    public void EnabledServices_GetTheContractOfTheirVersion_KeyedByClientName()
    {
        var (config, catalog) = Setup();
        var options = new ApiTestFramework.Contracts.ContractValidationOptions { ContractsDirectory = "contracts" };

        ApiTestFramework.Contracts.ContractValidation.AddCatalogContracts(options, config, catalog);

        options.Specs.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["Billing"] = Path.Combine("contracts", "billing-v1.json"),
            ["Stock API"] = Path.Combine("contracts", "inventory.json"),
        });
    }

    [Test]
    public void ExplicitSpecs_Win_ButNotForServicesOutsideTheRun()
    {
        var (config, catalog) = Setup();
        var options = new ApiTestFramework.Contracts.ContractValidationOptions
        {
            Specs = { ["billing"] = "custom/billing.json", ["Shipping"] = "swagger/shipping.json", ["Extra"] = "swagger/extra.json" }
        };

        ApiTestFramework.Contracts.ContractValidation.AddCatalogContracts(options, config, catalog);

        options.Specs["Billing"].Should().Be("custom/billing.json");
        options.Specs.Should().NotContainKey("Shipping", "the customer profile does not include it");
        options.Specs.Should().ContainKey("Extra", "clients outside the catalog keep their explicit contract");
        options.Specs["Stock API"].Should().Be(Path.Combine("swagger", "inventory.json"));
    }

    [Test]
    public void MissingContractFile_ExplainsWhereItIsExpected()
    {
        var options = new ApiTestFramework.Contracts.ContractValidationOptions { Specs = { ["Billing"] = "swagger/nope.json" } };

        var act = () => ApiTestFramework.Contracts.ContractValidation.Enable(options);

        act.Should().Throw<FileNotFoundException>().WithMessage("*'Billing'*copy the committed contracts*");
    }
}
