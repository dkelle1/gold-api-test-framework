using Allure.Net.Commons;
using Allure.NUnit.Attributes;
using ApiTestFramework.Core.Base;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Core.Logging;
using ApiTestFramework.Framework.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using ConfigurationProvider = ApiTestFramework.Core.Configuration.ConfigurationProvider;

namespace ApiTestFramework.Framework.Tests;

/// <summary>
/// BaseTest lifecycle, observed on real (nested) NUnit runs of sample fixtures: services outside the
/// customer profile skip tests, fixture-level cleanup, cleanup per test.
/// </summary>
[TestFixture]
[AllureSuite("Framework")]
[AllureFeature("Test Lifecycle")]
[Category("Unit")]
[NonParallelizable] // replaces the static ServiceCatalog.Current
public class BaseTestLifecycleTests : BaseTest
{
    private static readonly List<string> Events = new();

    [SetUp]
    public void UseProfile()
    {
        lock (Events) Events.Clear();
        var config = new TestConfiguration
        {
            Services =
            {
                ["Billing"] = new ServiceConfig { BaseUrl = "http://localhost:1" },
                ["Shipping"] = new ServiceConfig { BaseUrl = "http://localhost:2" },
            },
            Profile = { Name = "acme", Services = { "Billing" } }
        };
        ServiceCatalog.Current = new ServiceCatalog(config);
    }

    [TearDown]
    public void Restore()
    {
        ConfigurationProvider.Reset();
        ServiceCatalog.Reset();
        AllureRequestLogger.ResetSettings();
    }

    private static void UseCleanupFailureMode(string mode)
    {
        var catalog = ServiceCatalog.Current;
        var (configuration, sources) = ConfigurationProvider.Load(new ConfigurationLoadOptions
        {
            IncludeEnvironmentVariables = false,
            Overrides = new Dictionary<string, string?> { ["CleanupFailureMode"] = mode },
        });
        ConfigurationProvider.Use(configuration, sources);
        ServiceCatalog.Current = catalog;
    }

    private static void Record(string what)
    {
        lock (Events) Events.Add(what);
    }

    private static List<string> Recorded()
    {
        lock (Events) return Events.ToList();
    }

    [Test]
    public void FixtureThatNeedsAServiceOutsideTheProfile_IsSkipped_NotFailed()
    {
        var run = NestedTestRunner.Run<NeedsShippingInSetup>();

        run.Tests.Should().HaveCount(2);
        foreach (var test in run.Tests)
        {
            test.ResultState.Status.Should().Be(TestStatus.Skipped);
            test.Message.Should().Be("Service 'Shipping' is not part of customer profile 'acme'.");
        }
        Recorded().Should().BeEmpty("no test body ran");
    }

    [Test]
    public void OtherFixtureSetupFailures_StillFailEveryTest_WithTheRootCause()
    {
        var run = NestedTestRunner.Run<BrokenSetup>();

        run["Test_A"].ResultState.Status.Should().Be(TestStatus.Failed);
        run["Test_A"].Message.Should().Contain("Fixture setup failed for BrokenSetup").And.Contain("database is on fire");
    }

    [Test]
    public void RequiresServices_OnTheClass_SkipsWithoutRunningAnySetup()
    {
        var run = NestedTestRunner.Run<DeclaresShipping>();

        run.Tests.Should().OnlyContain(t => t.ResultState.Status == TestStatus.Skipped);
        run["Test_A"].Message.Should().Contain("not part of customer profile 'acme'");
        Recorded().Should().BeEmpty("neither fixture setup nor tests ran");
    }

    [Test]
    public void RequiresServices_OnAMethod_SkipsOnlyThatTest()
    {
        var run = NestedTestRunner.Run<MixedRequirements>();

        run["NeedsBilling"].ResultState.Status.Should().Be(TestStatus.Passed);
        run["NeedsShipping"].ResultState.Status.Should().Be(TestStatus.Skipped);
        run["NeedsUnknown"].ResultState.Status.Should().Be(TestStatus.Failed, "a typo in a service name is an error");
        run["NeedsUnknown"].Message.Should().Contain("not in the service catalog");
        Recorded().Should().Equal("billing");
    }

    [Test]
    public void ServiceFoundUnreachableByPreflight_SkipsTestsThatDeclareIt()
    {
        ServiceCatalog.Current.MarkUnavailable("Billing", "connection refused");

        var run = NestedTestRunner.Run<MixedRequirements>();

        run["NeedsBilling"].ResultState.Status.Should().Be(TestStatus.Skipped);
        run["NeedsBilling"].Message.Should().Contain("not reachable: connection refused");
    }

    [Test]
    public void FixtureCleanup_RunsOnceAfterTheLastTest_TestCleanupAfterEachTest()
    {
        var run = NestedTestRunner.Run<FixtureData>();

        run.Tests.Should().OnlyContain(t => t.ResultState.Status == TestStatus.Passed);
        Recorded().Should().Equal(
            "fixture-setup", "async-fixture-setup",
            "test-a", "cleanup-a2", "cleanup-a1",
            "test-b", "cleanup-b",
            "fixture-cleanup-2", "fixture-cleanup-1");
    }

    [Test]
    public void CleanupFailure_IsOnlyLogged_ByDefault()
    {
        var run = NestedTestRunner.Run<FailingCleanup>();

        run["Test_A"].ResultState.Status.Should().Be(TestStatus.Passed);
        Recorded().Should().Equal("test", "cleanup-after-failure");
    }

    [Test]
    public void CleanupFailure_WarnsTheTest_InWarnMode()
    {
        UseCleanupFailureMode("Warn");

        var run = NestedTestRunner.Run<FailingCleanup>();

        run["Test_A"].ResultState.Status.Should().Be(TestStatus.Warning);
        run["Test_A"].Message.Should().Contain("1 cleanup action(s) failed").And.Contain("could not delete order");
        Recorded().Should().Equal("test", "cleanup-after-failure");
    }

    [Test]
    public void CleanupFailure_FailsTheTest_InFailMode()
    {
        UseCleanupFailureMode("Fail");

        var run = NestedTestRunner.Run<FailingCleanup>();

        run["Test_A"].ResultState.Status.Should().Be(TestStatus.Failed);
        run["Test_A"].Message.Should().Contain("1 cleanup action(s) failed").And.Contain("could not delete order");
        Recorded().Should().Equal(new[] { "test", "cleanup-after-failure" }, "the remaining actions still ran");
    }

    [Test]
    public void OnFailureAttachments_AreKeptForFailedTests_AndRemovedFromPassedOnes()
    {
        using var stub = new RecordingHttpStub(200);
        TrafficSample.BaseUrl = stub.BaseUrl;
        AllureRequestLogger.Settings = new ReportingSettings { Attachments = AttachmentMode.OnFailure };

        var run = NestedTestRunner.Run<TrafficSample>();

        run["Passing"].ResultState.Status.Should().Be(TestStatus.Passed);
        run["Failing"].ResultState.Status.Should().Be(TestStatus.Failed);
        AttachmentsOf(nameof(TrafficSample.Passing)).Should().BeEmpty("a passed test needs no request dump");
        AttachmentsOf(nameof(TrafficSample.Failing)).Should().Contain(name => name.StartsWith("Request"))
            .And.Contain(name => name.StartsWith("Response"));
    }

    [Test]
    public void AllAttachments_AreKeptByDefault()
    {
        using var stub = new RecordingHttpStub(200);
        TrafficSample.BaseUrl = stub.BaseUrl;
        AllureRequestLogger.Settings = new ReportingSettings();

        NestedTestRunner.Run<TrafficSample>();

        AttachmentsOf(nameof(TrafficSample.Passing)).Should().HaveCount(2);
    }

    /// <summary>Attachment names of the newest Allure result written for a sample test method.</summary>
    private static List<string> AttachmentsOf(string method)
    {
        var directory = AllureLifecycle.Instance.ResultsDirectory;
        var newest = Directory.GetFiles(directory, "*-result.json")
            .Select(file => new FileInfo(file))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(file.FullName)))
            .First(result => (string?)result["name"] == method
                             && ((string?)result["fullName"] ?? "").Contains(nameof(TrafficSample)));

        return newest.Descendants()
            .OfType<Newtonsoft.Json.Linq.JProperty>()
            .Where(property => property.Name == "attachments")
            .SelectMany(property => property.Value.Children())
            .Select(attachment => (string)attachment["name"]!)
            .ToList();
    }

    // ---- sample fixtures: public methods without [Test] are run by NestedTestRunner only ----

    public class FailingCleanup : BaseTest
    {
        public void Test_A()
        {
            Record("test");
            RegisterCleanup(() => { Record("cleanup-after-failure"); return Task.CompletedTask; });
            RegisterCleanup(() => throw new InvalidOperationException("could not delete order 42"));
        }
    }

    public class TrafficSample : BaseTest
    {
        public static string BaseUrl { get; set; } = string.Empty;

        public async Task Passing()
        {
            using var client = new ApiClient(BaseUrl, "Stub");
            await client.SendAsync(RequestFactory.Get("/ok").WithoutAuth());
        }

        public async Task Failing()
        {
            using var client = new ApiClient(BaseUrl, "Stub");
            await client.SendAsync(RequestFactory.Get("/ok").WithoutAuth());
            Assert.Fail("deliberate");
        }
    }

    public class NeedsShippingInSetup : BaseTest
    {
        protected override void OnFixtureSetUp() =>
            throw new ServiceNotAvailableException(ServiceCatalog.Current.GetAvailability("Shipping"));

        public void Test_A() => Record("a");
        public void Test_B() => Record("b");
    }

    public class BrokenSetup : BaseTest
    {
        protected override void OnFixtureSetUp() => throw new InvalidOperationException("database is on fire");

        public void Test_A() => Record("a");
    }

    [RequiresServices("Billing", "Shipping")]
    public class DeclaresShipping : BaseTest
    {
        protected override void OnFixtureSetUp() => Record("setup");

        public void Test_A() => Record("a");
        public void Test_B() => Record("b");
    }

    public class MixedRequirements : BaseTest
    {
        [RequiresServices("Billing")]
        public void NeedsBilling() => Record("billing");

        [RequiresServices("Shipping")]
        public void NeedsShipping() => Record("shipping");

        [RequiresServices("Shiping")]
        public void NeedsUnknown() => Record("unknown");
    }

    public class FixtureData : BaseTest
    {
        protected override void OnFixtureSetUp()
        {
            Record("fixture-setup");
            RegisterCleanup(() => { Record("fixture-cleanup-1"); return Task.CompletedTask; });
        }

        protected override async Task OnFixtureSetUpAsync()
        {
            await Task.Yield();
            Record("async-fixture-setup");
            RegisterCleanup(() => { Record("fixture-cleanup-2"); return Task.CompletedTask; });
        }

        public void Test_A()
        {
            Record("test-a");
            RegisterCleanup(() => { Record("cleanup-a1"); return Task.CompletedTask; });
            RegisterCleanup(() => { Record("cleanup-a2"); return Task.CompletedTask; });
        }

        public void Test_B()
        {
            Record("test-b");
            RegisterCleanup(() => { Record("cleanup-b"); return Task.CompletedTask; });
        }
    }
}
