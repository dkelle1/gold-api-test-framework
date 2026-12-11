using Autofac;
using Autofac.Core;
using Autofac.Core.Registration;
using ApiTestFramework.Core.Configuration;

namespace ApiTestFramework.Core.DI;

/// <summary>
/// Provides a global Autofac container for the test framework.
/// Modules are registered during test assembly setup.
/// </summary>
public static class ContainerProvider
{
    private static IContainer? _container;

    public static IContainer Container =>
        _container ?? throw new InvalidOperationException(
            "Container has not been initialized. Call Initialize() in [SetUpFixture].");

    public static void Initialize(Action<ContainerBuilder> configure)
    {
        var builder = new ContainerBuilder();
        configure(builder);
        _container = builder.Build();
    }

    public static T Resolve<T>() where T : notnull
    {
        try
        {
            return Container.Resolve<T>();
        }
        catch (DependencyResolutionException ex) when (Unwrap(ex) is { } inner)
        {
            throw inner;
        }
    }

    /// <summary>
    /// Resolves a named registration, e.g. the <c>ApiClient</c> of a service.
    /// </summary>
    /// <exception cref="ServiceNotAvailableException">The service is in the catalog but not part of this run.</exception>
    /// <exception cref="InvalidOperationException">Nothing is registered under <paramref name="name"/>.</exception>
    public static T ResolveNamed<T>(string name) where T : notnull
    {
        try
        {
            // Service names are case-insensitive in configuration; Autofac keys are not
            if (!Container.IsRegisteredWithName<T>(name)
                && KnownServices().FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) is { } canonical)
                name = canonical;

            return Container.ResolveNamed<T>(name);
        }
        catch (ComponentNotRegisteredException ex)
        {
            throw new InvalidOperationException(
                $"No {typeof(T).Name} is registered under the name '{name}'. Known services: " +
                $"[{string.Join(", ", KnownServices())}]. Register the service in services.catalog.json " +
                "(or the Services section of appsettings.test.json).", ex);
        }
        catch (DependencyResolutionException ex) when (Unwrap(ex) is { } inner)
        {
            throw inner;
        }
    }

    public static void Dispose()
    {
        _container?.Dispose();
        _container = null;
    }

    /// <summary>Autofac wraps exceptions thrown by a factory; these are meant for the test author as they are.</summary>
    private static Exception? Unwrap(Exception exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is ServiceNotAvailableException or InvalidOperationException)
                return current;
        }
        return null;
    }

    private static IEnumerable<string> KnownServices()
    {
        try
        {
            return Container.TryResolve<ServiceCatalog>(out var catalog)
                ? catalog.Known.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                : Enumerable.Empty<string>();
        }
        catch (Exception)
        {
            return Enumerable.Empty<string>();
        }
    }
}
