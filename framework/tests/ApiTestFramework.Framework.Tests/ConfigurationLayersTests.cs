using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Framework.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using ConfigurationProvider = ApiTestFramework.Core.Configuration.ConfigurationProvider;

namespace ApiTestFramework.Framework.Tests;

/// <summary>
/// The configuration layers: service catalog, appsettings, environment overlay, customer profile,
/// environment variables — built from files in a temp directory, never from the process environment.
/// </summary>
[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Configuration")]
[Category("Unit")]
public class ConfigurationLayersTests : BaseTest
{
    private const string Catalog = """
        {
          // comments are allowed
          "ContractsDir": "contracts",
          "Services": {
            "Billing":   { "Key": "billing",   "BaseUrl": "http://localhost:7001", "Contract": "billing.json",
                           "Contracts": { "1.0": "billing-v1.json", "2.0": "billing-v2.json" } },
            "Inventory": { "Key": "inventory", "BaseUrl": "http://localhost:7002", "Contract": "inventory.json" },
            "Shipping":  { "BaseUrl": "http://localhost:7003" }
          }
        }
        """;

    private TempDirectory _dir = null!;

    [SetUp]
    public void CreateFiles()
    {
        _dir = new TempDirectory();
        _dir.Write("services.catalog.json", Catalog);
        _dir.Write("appsettings.test.json", """{ "RetryCount": 1, "Services": { "Inventory": { "TimeoutSeconds": 5 } } }""");
    }

    [TearDown]
    public void DeleteFiles() => _dir.Dispose();

    private (IConfiguration Configuration, ConfigurationSources Sources) Load(
        string? profile = null, string? environment = null, Dictionary<string, string?>? overrides = null) =>
        ConfigurationProvider.Load(new ConfigurationLoadOptions
        {
            BaseDirectory = _dir.Path,
            Profile = profile,
            Environment = environment,
            IncludeEnvironmentVariables = false,
            Overrides = overrides,
        });

    [Test]
    public void Catalog_IsTheLowestLayer_AndAppsettingsAddToIt()
    {
        var config = ConfigurationProvider.Bind(Load().Configuration);

        config.Services.Keys.Should().BeEquivalentTo("Billing", "Inventory", "Shipping");
        config.Services["Billing"].BaseUrl.Should().Be("http://localhost:7001");
        config.Services["Inventory"].TimeoutSeconds.Should().Be(5, "appsettings.test.json adds to the catalog entry");
        config.Services["Inventory"].Contract.Should().Be("inventory.json");
        config.RetryCount.Should().Be(1);
    }

    [Test]
    public void ServiceNames_AreCaseInsensitive()
    {
        var config = ConfigurationProvider.Bind(Load().Configuration);

        config.Services.ContainsKey("billing").Should().BeTrue();
        config.Services["INVENTORY"].Key.Should().Be("inventory");
    }

    [Test]
    public void WithoutProfile_EveryCatalogServiceIsEnabled()
    {
        var (configuration, sources) = Load();
        var catalog = new ServiceCatalog(ConfigurationProvider.Bind(configuration));

        catalog.Enabled.Should().BeEquivalentTo("Billing", "Inventory", "Shipping");
        catalog.ProfileName.Should().BeEmpty();
        sources.Profile.Should().BeEmpty();
    }

    [Test]
    public void Profile_SelectsServices_Versions_AndTenant()
    {
        _dir.Write("profiles/acme.json", """
            {
              "Profile": { "Description": "ACME", "Services": [ "Billing", "Inventory" ] },
              "Tenant": { "Value": "acme" },
              "Services": { "Billing": { "Version": "1.0" } }
            }
            """);

        var (configuration, sources) = Load(profile: "acme");
        var config = ConfigurationProvider.Bind(configuration);
        var catalog = new ServiceCatalog(config);

        config.Profile.Name.Should().Be("acme");
        config.Profile.Description.Should().Be("ACME");
        config.Tenant.Value.Should().Be("acme");
        config.Tenant.HeaderName.Should().Be("X-Tenant-Id");
        catalog.Enabled.Should().BeEquivalentTo("Billing", "Inventory");
        catalog.GetAvailability("Shipping").Status.Should().Be(ServiceStatus.NotInProfile);
        catalog.GetAvailability("Shipping").Reason.Should().Contain("customer profile 'acme'");
        catalog.GetVersion("Billing").Should().Be("1.0");
        catalog.GetContractFile("Billing").Should().Be("billing-v1.json");
        catalog.GetContractFile("Inventory").Should().Be("inventory.json");
        sources.Profile.Should().Be("acme");
        sources.Items.Single(i => i.Kind == "profile").Loaded.Should().BeTrue();
    }

    [Test]
    public void MissingProfile_FailsLoudly_AndListsTheAvailableOnes()
    {
        _dir.Write("profiles/acme.json", "{}");
        _dir.Write("profiles/globex.json", "{}");

        var act = () => Load(profile: "acmee");

        act.Should().Throw<ProfileNotFoundException>()
            .WithMessage("*'acmee'*Available profiles: acme, globex*")
            .Which.Available.Should().Equal("acme", "globex");
    }

    [TestCase("../secrets")]
    [TestCase("a/b")]
    [TestCase("..")]
    public void ProfileName_CannotEscapeTheProfilesDirectory(string profile)
    {
        var act = () => Load(profile: profile);

        act.Should().Throw<ProfileNotFoundException>().WithMessage("*Invalid TEST_PROFILE*");
    }

    [Test]
    public void BaseUrlTemplate_ReplacesCatalogUrls_ButNotExplicitProfileOrEnvironmentValues()
    {
        _dir.Write("profiles/acme.json", """
            {
              "Profile": { "BaseUrlTemplate": "https://{key}.{tenant}.example.test/{profile}/{service}" },
              "Tenant": { "Value": "t1" },
              "Services": { "Inventory": { "BaseUrl": "https://inventory.special.test" } }
            }
            """);

        var (configuration, _) = Load(profile: "acme",
            overrides: new Dictionary<string, string?> { ["Services:Shipping:BaseUrl"] = "http://override:1" });
        var config = ConfigurationProvider.Bind(configuration);

        config.Services["Billing"].BaseUrl.Should().Be("https://billing.t1.example.test/acme/Billing");
        config.Services["Inventory"].BaseUrl.Should().Be("https://inventory.special.test", "the profile sets it explicitly");
        config.Services["Shipping"].BaseUrl.Should().Be("http://override:1", "run-level overrides win over the template");
        configuration["Services:Billing:BaseUrl"].Should().Be("https://billing.t1.example.test/acme/Billing",
            "raw configuration readers see the effective value too");
    }

    [Test]
    public void BaseUrlTemplate_UsesTheLowerCasedName_WhenAServiceHasNoKey()
    {
        _dir.Write("profiles/p.json", """{ "Profile": { "BaseUrlTemplate": "https://{key}.test" } }""");

        var config = ConfigurationProvider.Bind(Load(profile: "p").Configuration);

        config.Services["Shipping"].BaseUrl.Should().Be("https://shipping.test");
    }

    [Test]
    public void EnvironmentOverlay_IsApplied_WhenTheFileExists()
    {
        _dir.Write("appsettings.test.Staging.json", """{ "RetryCount": 4 }""");

        var (configuration, sources) = Load(environment: "Staging");

        ConfigurationProvider.Bind(configuration).RetryCount.Should().Be(4);
        sources.Missing.Should().BeEmpty();
    }

    [Test]
    public void MissingEnvironmentOverlay_IsReported_NotSilentlyIgnored()
    {
        var (configuration, sources) = Load(environment: "Stagging");

        ConfigurationProvider.Bind(configuration).RetryCount.Should().Be(1, "nothing was overlaid");
        sources.Missing.Should().ContainSingle()
            .Which.Note.Should().Contain("TEST_ENVIRONMENT=Stagging").And.Contain("does not exist");
        sources.Describe().Should().Contain("[ ] environment").And.Contain("Stagging");
    }

    [Test]
    public void DefaultEnvironment_WithoutOverlay_IsNotAWarning()
    {
        Load().Sources.Missing.Should().BeEmpty();
    }

    [Test]
    public void ProfileServices_CanBeGivenAsCommaSeparatedValue()
    {
        var (configuration, _) = Load(overrides: new Dictionary<string, string?> { ["Profile:Services"] = "Billing, Shipping" });
        var catalog = new ServiceCatalog(ConfigurationProvider.Bind(configuration));

        catalog.Enabled.Should().BeEquivalentTo("Billing", "Shipping");
    }

    [Test]
    public void EnabledFalse_RemovesASingleService()
    {
        var (configuration, _) = Load(overrides: new Dictionary<string, string?> { ["Services:Billing:Enabled"] = "false" });
        var catalog = new ServiceCatalog(ConfigurationProvider.Bind(configuration));

        catalog.GetAvailability("Billing").Status.Should().Be(ServiceStatus.Disabled);
        catalog.Enabled.Should().BeEquivalentTo("Inventory", "Shipping");
    }

    [Test]
    public void PerServiceAuthentication_IsMergedOverTheGlobalSection()
    {
        _dir.Write("appsettings.test.json", """
            {
              "Authentication": { "Mode": "StaticToken", "Scheme": "Token", "Token": "global" },
              "Services": { "Billing": { "Authentication": { "Mode": "ApiKey", "ApiKey": "k-1" } } }
            }
            """);

        var config = ConfigurationProvider.Bind(Load().Configuration);

        config.Services["Inventory"].Authentication.Should().BeNull("it uses the global provider");
        var billing = config.Services["Billing"].Authentication!;
        billing.Mode.Should().Be("ApiKey");
        billing.ApiKey.Should().Be("k-1");
        billing.Scheme.Should().Be("Token", "keys the service does not set come from the global section");
    }

    [Test]
    public void PerServiceOAuth2_InheritsTheTokenServiceAndTenantHeader()
    {
        _dir.Write("appsettings.test.json", """
            {
              "Tenant": { "HeaderName": "X-Tenant", "Value": "acme" },
              "Authentication": {
                "Mode": "OAuth2ClientCredentials",
                "OAuth2": { "Service": "Billing", "TokenPath": "/oauth/token", "ClientId": "tests", "Scope": "api" }
              },
              "Services": { "Inventory": { "Authentication": { "OAuth2": { "Scope": "inventory.read" } } } }
            }
            """);

        var inventory = ConfigurationProvider.Bind(Load().Configuration).Services["Inventory"].Authentication!;

        inventory.OAuth2.Scope.Should().Be("inventory.read");
        inventory.OAuth2.ClientId.Should().Be("tests", "keys the service does not set come from the global section");
        inventory.OAuth2.TokenUrl.Should().Be("http://localhost:7001/oauth/token",
            "the token endpoint is derived from the issuing service, as for the global provider");
        inventory.OAuth2.Headers.Should().Contain("X-Tenant", "acme");
    }

    [Test]
    public void PerServiceAuthentication_OtherThanOAuth2_IgnoresAnUnresolvableTokenService()
    {
        _dir.Write("appsettings.test.json", """
            {
              "Authentication": { "Mode": "OAuth2ClientCredentials", "OAuth2": { "Service": "Unregistered" } },
              "Services": { "Billing": { "Authentication": { "Mode": "ApiKey", "ApiKey": "k-1" } } }
            }
            """);

        var act = () => ConfigurationProvider.Bind(Load().Configuration);

        act.Should().NotThrow("binding the configuration must not depend on a provider the service does not use");
        act().Services["Billing"].Authentication!.OAuth2.TokenUrl.Should().BeEmpty();
    }

    [Test]
    public void ExplicitCatalogFile_MustExist()
    {
        var act = () => ConfigurationProvider.Load(new ConfigurationLoadOptions
        {
            BaseDirectory = _dir.Path, CatalogFile = "nope.json", IncludeEnvironmentVariables = false
        });

        act.Should().Throw<FileNotFoundException>().WithMessage("*TEST_CATALOG_FILE*");
    }

    [Test]
    public void MissingAppsettings_ExplainsHowToFixIt()
    {
        File.Delete(Path.Combine(_dir.Path, "appsettings.test.json"));

        var act = () => Load();

        act.Should().Throw<FileNotFoundException>().WithMessage("*CopyToOutputDirectory*");
    }

    [Test]
    public void Describe_ListsEveryLayer_WithoutValues()
    {
        _dir.Write("profiles/acme.json", """{ "Tenant": { "Value": "secret-tenant" } }""");

        var text = Load(profile: "acme").Sources.Describe();

        text.Should().Contain("[x] catalog").And.Contain("[x] settings").And.Contain("[x] profile")
            .And.Contain("TEST_PROFILE=acme");
        text.Should().NotContain("secret-tenant");
    }
}
