using Autofac;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;

namespace ApiTestFramework.Core.DI;

/// <summary>
/// Autofac module that registers a named <see cref="ApiClient"/> for every service of the catalog.
/// Clients are created on first use. A service that is in the catalog but not part of the run (customer
/// profile, disabled, unreachable in preflight Skip mode) resolves to a
/// <see cref="ServiceNotAvailableException"/> — which <c>BaseTest</c> reports as a skip, not a failure.
/// </summary>
public class ApiClientModule : Module
{
    private readonly TestConfiguration _config;
    private readonly ServiceCatalog _catalog;

    public ApiClientModule(TestConfiguration config)
        : this(config, ReferenceEquals(config, ConfigurationProvider.Current)
            ? ServiceCatalog.Current
            : new ServiceCatalog(config))
    {
    }

    public ApiClientModule(TestConfiguration config, ServiceCatalog catalog)
    {
        _config = config;
        _catalog = catalog;
    }

    protected override void Load(ContainerBuilder builder)
    {
        // Every service from the "Services" section gets a named client
        foreach (var key in _config.Services.Keys)
        {
            var service = key;
            builder.Register(_ => CreateClient(service))
                .Named<ApiClient>(service)
                .SingleInstance();
        }

        builder.RegisterInstance(_config).AsSelf().SingleInstance();
        builder.RegisterInstance(_catalog).AsSelf().SingleInstance();
    }

    private ApiClient CreateClient(string service)
    {
        var availability = _catalog.GetAvailability(service);
        if (!availability.IsAvailable)
            throw new ServiceNotAvailableException(availability);

        var options = ApiClientOptions.FromConfiguration(_config, service);
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            throw new InvalidOperationException(
                $"Service '{service}' is enabled but has no BaseUrl. Set Services:{service}:BaseUrl " +
                $"(or TEST_Services__{service}__BaseUrl / Profile:BaseUrlTemplate).");

        return new ApiClient(options);
    }
}
