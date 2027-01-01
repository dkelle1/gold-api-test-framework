using System.Collections.Concurrent;
using System.Text;
using Allure.NUnit;
using ApiTestFramework.Core.Configuration;
using ApiTestFramework.Core.Logging;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Serilog;
using ILogger = Serilog.ILogger;
using TestExecutionContext = NUnit.Framework.Internal.TestExecutionContext;

namespace ApiTestFramework.Core.Base;

/// <summary>
/// Base test class that all test fixtures should inherit from.
/// Provides Allure reporting integration, logging, cleanup registration and the common test lifecycle
/// hooks. Safe for parallel execution of fixtures and of the tests within a fixture: cleanup actions
/// are tracked per test.
/// </summary>
[AllureNUnit]
public abstract class BaseTest
{
    protected ILogger Logger { get; private set; } = null!;

    // When fixture setup throws, NUnit fails every test of the fixture but
    // Allure.NUnit writes no result at all — the tests silently disappear from
    // the report. The exception is therefore stored here and re-raised per test
    // in SetUp, so each test shows up in Allure as failed with the root cause.
    private Exception? _fixtureSetUpException;

    // Fixture setup needed a service the customer profile does not have: every test is skipped.
    private string? _fixtureSkipReason;

    // Keyed by NUnit test id: the fixture instance is shared by tests running in parallel.
    // The fixture's own id holds actions registered during fixture setup.
    private readonly ConcurrentDictionary<string, List<Func<Task>>> _cleanupActions = new();

    [OneTimeSetUp]
    public async Task FixtureSetUp()
    {
        Logger = Log.ForContext(GetType());
        Logger.Information("Starting test fixture: {Fixture}", GetType().Name);

        // [RequiresServices] on the fixture (or assembly) for a service outside the customer profile:
        // nothing is set up, every test is reported as skipped with the reason.
        _fixtureSkipReason = ServiceRequirement.RuntimeSkipReason(TestExecutionContext.CurrentContext.CurrentTest);
        if (_fixtureSkipReason is not null)
        {
            Logger.Information("Fixture {Fixture} is skipped: {Reason}", GetType().Name, _fixtureSkipReason);
            return;
        }

        try
        {
            OnFixtureSetUp();
            await OnFixtureSetUpAsync();
        }
        catch (Exception ex) when (FindNotAvailable(ex) is { } notAvailable)
        {
            Logger.Information("Fixture {Fixture} is skipped: {Reason}", GetType().Name, notAvailable.Reason);
            _fixtureSkipReason = notAvailable.Reason;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex,
                "Fixture setup failed for {Fixture} — every test will be reported as failed",
                GetType().Name);
            _fixtureSetUpException = ex;
        }
    }

    /// <summary>
    /// Override to initialize fixture-scoped dependencies (steps, clients, ...)
    /// instead of declaring your own <c>[OneTimeSetUp]</c>. An exception thrown
    /// here fails every test of the fixture with the real root cause — and,
    /// unlike a failing <c>[OneTimeSetUp]</c>, keeps the tests in the Allure report.
    /// A <see cref="ServiceNotAvailableException"/> (a service outside the customer profile)
    /// skips the tests instead.
    /// </summary>
    protected virtual void OnFixtureSetUp() { }

    /// <summary>
    /// Async counterpart of <see cref="OnFixtureSetUp"/> (runs after it) — for fixture data that is
    /// created through the API. Register its cleanup with <see cref="RegisterCleanup"/>; it runs once
    /// after the last test of the fixture.
    /// </summary>
    protected virtual Task OnFixtureSetUpAsync() => Task.CompletedTask;

    /// <summary>
    /// Registers an async cleanup action. Called from a test (or <c>[SetUp]</c>) it runs after that
    /// test in <c>[TearDown]</c>, whatever the outcome; called from fixture setup it runs once after the
    /// last test of the fixture. Actions run in LIFO order; a failing action does not stop the others
    /// and is handled according to <c>CleanupFailureMode</c> (Log | Warn | Fail).
    /// <code>
    /// var product = await _steps.CreateProductAsync();
    /// RegisterCleanup(() => _adminSteps.DeleteProductAsync(product.Id));
    /// </code>
    /// </summary>
    protected void RegisterCleanup(Func<Task> action)
    {
        var actions = _cleanupActions.GetOrAdd(CurrentTestId, _ => new List<Func<Task>>());
        lock (actions)
            actions.Add(action);
    }

    [SetUp]
    public virtual void SetUp()
    {
        _cleanupActions.TryRemove(CurrentTestId, out _);
        Logger.Information("Starting test: {Test}", TestContext.CurrentContext.Test.Name);

        if (_fixtureSkipReason is not null)
            Assert.Ignore(_fixtureSkipReason);

        if (_fixtureSetUpException is not null)
            throw new InvalidOperationException(
                $"Fixture setup failed for {GetType().Name}: {_fixtureSetUpException.Message}",
                _fixtureSetUpException);

        // [RequiresServices] on the test itself, or a service found unreachable by the preflight check
        if (ServiceRequirement.RuntimeSkipReason(TestExecutionContext.CurrentContext.CurrentTest) is { } reason)
            Assert.Ignore(reason);
    }

    [TearDown]
    public virtual async Task TearDown()
    {
        var failures = await RunCleanupAsync(CurrentTestId);

        var outcome = TestContext.CurrentContext.Result.Outcome.Status;
        Logger.Information("Test {Test} finished with status: {Status}",
            TestContext.CurrentContext.Test.Name, outcome);

        var mode = CleanupMode;
        var keepTraffic = outcome != TestStatus.Passed || (failures.Count > 0 && mode != CleanupFailureMode.Log);
        if (!keepTraffic && AllureRequestLogger.Settings.Attachments == AttachmentMode.OnFailure)
            AllureRequestLogger.DiscardRequestAttachments();

        ReportCleanupFailures(failures, mode);
    }

    /// <summary>Runs the cleanup registered during fixture setup. Not virtual: it must always run.</summary>
    [OneTimeTearDown]
    public async Task FixtureCleanUp()
    {
        var failures = await RunCleanupAsync(CurrentTestId);
        ReportCleanupFailures(failures, CleanupMode);
    }

    [OneTimeTearDown]
    public virtual void OneTimeTearDown()
    {
        Logger.Information("Finished test fixture: {Fixture}", GetType().Name);
    }

    private static string CurrentTestId => TestContext.CurrentContext.Test.ID;

    private static CleanupFailureMode CleanupMode =>
        Enum.TryParse<CleanupFailureMode>(ConfigurationProvider.Current.CleanupFailureMode, ignoreCase: true, out var mode)
            ? mode
            : throw new InvalidOperationException(
                $"Unknown CleanupFailureMode '{ConfigurationProvider.Current.CleanupFailureMode}'. Supported: Log, Warn, Fail.");

    private async Task<List<(int Index, Exception Error)>> RunCleanupAsync(string testId)
    {
        var failures = new List<(int, Exception)>();
        if (!_cleanupActions.TryRemove(testId, out var actions))
            return failures;

        for (var i = actions.Count - 1; i >= 0; i--)
        {
            try
            {
                await actions[i]();
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Cleanup action #{Index} failed", i);
                failures.Add((i, ex));
            }
        }
        return failures;
    }

    private static void ReportCleanupFailures(List<(int Index, Exception Error)> failures, CleanupFailureMode mode)
    {
        if (failures.Count == 0)
            return;

        var text = new StringBuilder();
        text.AppendLine($"{failures.Count} cleanup action(s) failed - test data may have been left behind.");
        foreach (var (index, error) in failures)
            text.AppendLine($"  #{index}: {error.GetType().Name}: {error.Message}");
        var message = text.ToString().TrimEnd();

        AllureRequestLogger.AttachText("CLEANUP FAILURES", message);

        switch (mode)
        {
            case CleanupFailureMode.Warn:
                Assert.Warn(message);
                break;
            case CleanupFailureMode.Fail:
                throw new CleanupFailedException(message, failures.Select(f => f.Error));
        }
    }

    private static ServiceNotAvailableException? FindNotAvailable(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is ServiceNotAvailableException notAvailable)
                return notAvailable;
        return null;
    }
}

/// <summary>What happens when a registered cleanup action throws.</summary>
public enum CleanupFailureMode
{
    /// <summary>Logged and attached to the report; the test result is unchanged.</summary>
    Log,

    /// <summary>The test gets an NUnit warning.</summary>
    Warn,

    /// <summary>The test fails.</summary>
    Fail
}

/// <summary>Thrown in teardown when cleanup failed and <c>CleanupFailureMode</c> is Fail.</summary>
public sealed class CleanupFailedException : AggregateException
{
    public CleanupFailedException(string message, IEnumerable<Exception> failures) : base(message, failures)
    {
    }

    // AggregateException appends every inner message; the summary already lists them
    public override string Message => InnerExceptions.Count == 0 ? base.Message : base.Message.Split(" (")[0];
}
