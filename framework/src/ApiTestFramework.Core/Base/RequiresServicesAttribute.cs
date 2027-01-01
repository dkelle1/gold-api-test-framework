using ApiTestFramework.Core.Configuration;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace ApiTestFramework.Core.Base;

/// <summary>
/// Declares which services a fixture or test needs. When the customer profile of the run
/// (<c>TEST_PROFILE</c>) does not include one of them, the test is reported as <b>skipped</b> with the
/// reason — not failed, and without running the fixture setup. A name that is not in the service catalog
/// makes the test invalid (it is a typo, not a skip).
/// <para>
/// In fixtures derived from <see cref="BaseTest"/> the skip happens when the test starts, so that it
/// shows up in the Allure report with its reason; elsewhere the test is ignored when NUnit builds the
/// test tree.
/// </para>
/// <code>
/// [RequiresServices("OrderService", "ProductService")]
/// public class CheckoutFlowTests : BaseTest { ... }
/// </code>
/// Every service is also added as an NUnit category, so <c>--filter TestCategory=OrderService</c> selects
/// everything that touches the service.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Assembly,
    AllowMultiple = true, Inherited = true)]
public sealed class RequiresServicesAttribute : NUnitAttribute, IApplyToTest
{
    /// <summary>Test property holding the required service names (one value per service).</summary>
    public const string PropertyName = "RequiresService";

    /// <summary>Test property holding the reason of a skip that <see cref="BaseTest"/> applies at run time.</summary>
    public const string SkipReasonPropertyName = "RequiresServiceSkipReason";

    public RequiresServicesAttribute(params string[] services)
    {
        Services = services ?? Array.Empty<string>();
    }

    public IReadOnlyList<string> Services { get; }

    public void ApplyToTest(Test test) => ServiceRequirement.Apply(test, Services);
}

/// <summary>
/// Declares that a fixture or test needs a service in a given version range (inclusive). The version of a
/// service comes from <c>Services:&lt;Name&gt;:Version</c>, normally set by the customer profile. Tests outside
/// the range are skipped; when no version is configured the test runs. Implies <c>[RequiresServices]</c>.
/// <code>
/// [RequiresServiceVersion("OrderService", MinVersion = "2.0")]
/// public async Task CreateOrder_WithGiftCard_ReturnsCreated() { ... }
/// </code>
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class RequiresServiceVersionAttribute : NUnitAttribute, IApplyToTest
{
    public RequiresServiceVersionAttribute(string service)
    {
        Service = service;
    }

    public string Service { get; }

    /// <summary>Lowest version the test applies to (inclusive).</summary>
    public string? MinVersion { get; set; }

    /// <summary>Highest version the test applies to (inclusive).</summary>
    public string? MaxVersion { get; set; }

    public void ApplyToTest(Test test)
    {
        if (!ServiceRequirement.Apply(test, new[] { Service }))
            return;

        var version = ServiceCatalog.Current.GetVersion(Service);
        if (string.IsNullOrEmpty(version) || ServiceVersion.IsInRange(version, MinVersion, MaxVersion))
            return;

        var range = (MinVersion, MaxVersion) switch
        {
            ({ Length: > 0 } min, { Length: > 0 } max) => $"{min} - {max}",
            ({ Length: > 0 } min, _) => $">= {min}",
            (_, { Length: > 0 } max) => $"<= {max}",
            _ => "any"
        };
        ServiceRequirement.Skip(test,
            $"Service '{Service}' runs version {version}; this test applies to version {range}.");
    }
}

internal static class ServiceRequirement
{
    /// <summary>Records the requirement on the test and skips/invalidates it. Returns true when the test can run.</summary>
    public static bool Apply(Test test, IReadOnlyList<string> services)
    {
        foreach (var service in services)
        {
            test.Properties.Add(RequiresServicesAttribute.PropertyName, service);
            test.Properties.Add(PropertyNames.Category, service);
        }

        if (test.RunState is RunState.NotRunnable or RunState.Ignored or RunState.Skipped)
            return false;

        ServiceCatalog catalog;
        try
        {
            catalog = ServiceCatalog.Current;
        }
        catch (Exception ex)
        {
            // Applied while NUnit builds the test tree: an exception here would hide every test.
            test.MakeInvalid($"Test configuration could not be loaded: {ex.Message}");
            return false;
        }

        var unavailable = catalog.FirstUnavailable(services);
        if (unavailable is null)
            return true;

        if (unavailable.Status == ServiceStatus.Unknown)
            test.MakeInvalid(unavailable.Reason);
        else
            Skip(test, unavailable.Reason);
        return false;
    }

    public static void Skip(Test test, string reason)
    {
        if (IsHandledByBaseTest(test))
        {
            // BaseTest ignores the test when it starts: a started test is part of the Allure report,
            // a test ignored in the test tree is not.
            if (!test.Properties.ContainsKey(RequiresServicesAttribute.SkipReasonPropertyName))
                test.Properties.Set(RequiresServicesAttribute.SkipReasonPropertyName, reason);
            return;
        }

        test.RunState = RunState.Ignored;
        test.Properties.Set(PropertyNames.SkipReason, reason);
    }

    private static bool IsHandledByBaseTest(Test test) =>
        test.TypeInfo?.Type is { } type && typeof(BaseTest).IsAssignableFrom(type);

    /// <summary>The skip decided when the test tree was built, for the test or one of its parents.</summary>
    public static string? DeferredSkipReason(ITest? test)
    {
        for (var current = test; current is not null; current = current.Parent)
            if (current.Properties.Get(RequiresServicesAttribute.SkipReasonPropertyName) is string reason)
                return reason;
        return null;
    }

    /// <summary>
    /// Why the test cannot run right now: the skip decided up front, or a required service that the
    /// preflight check found unreachable. Null when it can run.
    /// </summary>
    public static string? RuntimeSkipReason(ITest? test)
    {
        if (DeferredSkipReason(test) is { } reason)
            return reason;

        var required = RequiredBy(test);
        if (required.Count == 0)
            return null;

        var unavailable = ServiceCatalog.Current.FirstUnavailable(required);
        return unavailable is { Status: not ServiceStatus.Unknown } ? unavailable.Reason : null;
    }

    /// <summary>Services required by the test and all of its parents (fixture, namespace, assembly).</summary>
    public static IReadOnlyList<string> RequiredBy(ITest? test)
    {
        var services = new List<string>();
        for (var current = test; current is not null; current = current.Parent)
        {
            if (!current.Properties.ContainsKey(RequiresServicesAttribute.PropertyName))
                continue;
            foreach (var value in current.Properties[RequiresServicesAttribute.PropertyName])
                if (value is string name && !services.Contains(name, StringComparer.OrdinalIgnoreCase))
                    services.Add(name);
        }
        return services;
    }
}
