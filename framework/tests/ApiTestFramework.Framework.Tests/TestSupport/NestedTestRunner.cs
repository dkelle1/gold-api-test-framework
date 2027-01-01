using System.Reflection;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Builders;
using NUnit.Framework.Internal.Execution;

namespace ApiTestFramework.Framework.Tests.TestSupport;

/// <summary>
/// Runs a sample fixture through the real NUnit pipeline from inside a test, so that lifecycle behaviour
/// (setup, teardown, skips) can be asserted on the results. Sample fixtures declare their test methods
/// WITHOUT [Test] — that keeps them out of the normal discovery; every public instance method declared
/// on the sample class is run as a test, in name order.
/// </summary>
public static class NestedTestRunner
{
    public static NestedRun Run<TFixture>() => Run(typeof(TFixture));

    public static NestedRun Run(Type fixtureType)
    {
        ITestResult? result = null;
        Exception? failure = null;

        // A clean thread without the outer test's execution context: NUnit and Allure keep their
        // "current test" in async-locals, and the sample run must not see (or disturb) the outer one.
        using (ExecutionContext.SuppressFlow())
        {
            var thread = new Thread(() =>
            {
                try
                {
                    result = Execute(Build(fixtureType));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.Start();
            thread.Join();
        }

        if (failure is not null)
            throw new InvalidOperationException($"Nested run of {fixtureType.Name} crashed: {failure.Message}", failure);
        return new NestedRun(result!);
    }

    private static TestSuite Build(Type fixtureType)
    {
        // Reporting integrations walk up to the enclosing suite, so the fixture gets a parent
        var root = new TestSuite("NestedRun");
        var fixture = new TestFixture(new TypeWrapper(fixtureType));
        root.Add(fixture);
        fixture.ApplyAttributesToTest(fixtureType);

        var builder = new NUnitTestCaseBuilder();
        var methods = fixtureType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .OrderBy(m => m.Name, StringComparer.Ordinal);
        foreach (var method in methods)
            fixture.Add(builder.BuildTestMethod(new MethodWrapper(fixtureType, method), fixture, null));

        return root;
    }

    private static ITestResult Execute(Test test)
    {
        var context = new TestExecutionContext { Dispatcher = new InlineDispatcher() };
        var work = WorkItemBuilder.CreateWorkItem(test, TestFilter.Empty, recursive: true)
                   ?? throw new InvalidOperationException("NUnit created no work item.");
        work.InitializeContext(context);

        using var done = new ManualResetEventSlim();
        work.Completed += (_, _) => done.Set();
        work.Execute();
        if (!done.Wait(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("The nested test run did not finish within 60 seconds.");

        return work.Result;
    }

    private sealed class InlineDispatcher : IWorkItemDispatcher
    {
        public int LevelOfParallelism => 0;
        public void Start(WorkItem topLevelWorkItem) => topLevelWorkItem.Execute();
        public void Dispatch(WorkItem work) => work.Execute();
        public void CancelRun(bool force) { }
    }
}

/// <summary>Results of a nested run, by test method name.</summary>
public sealed class NestedRun
{
    private readonly Dictionary<string, ITestResult> _tests = new(StringComparer.Ordinal);

    public NestedRun(ITestResult fixture)
    {
        Fixture = fixture;
        Collect(fixture);
    }

    public ITestResult Fixture { get; }

    public ITestResult this[string method] => _tests.TryGetValue(method, out var result)
        ? result
        : throw new KeyNotFoundException($"No result for '{method}'. Ran: {string.Join(", ", _tests.Keys)}");

    public IReadOnlyCollection<ITestResult> Tests => _tests.Values;

    private void Collect(ITestResult result)
    {
        if (!result.Test.IsSuite)
            _tests[result.Test.MethodName ?? result.Name] = result;
        foreach (var child in result.Children)
            Collect(child);
    }
}
