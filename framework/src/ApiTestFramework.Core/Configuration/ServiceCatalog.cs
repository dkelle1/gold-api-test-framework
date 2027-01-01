using System.Collections.Concurrent;

namespace ApiTestFramework.Core.Configuration;

public enum ServiceStatus
{
    /// <summary>Part of the run.</summary>
    Enabled,

    /// <summary>In the catalog, but the selected customer profile does not include it.</summary>
    NotInProfile,

    /// <summary>Switched off with <c>Services:&lt;Name&gt;:Enabled=false</c>.</summary>
    Disabled,

    /// <summary>Part of the run, but the preflight check could not reach it.</summary>
    Unavailable,

    /// <summary>Not in the catalog at all — a typo or a missing registration.</summary>
    Unknown
}

/// <summary>Whether a service takes part in the run, and why not.</summary>
public sealed record ServiceAvailability(string Service, ServiceStatus Status, string Reason)
{
    public bool IsAvailable => Status == ServiceStatus.Enabled;
}

/// <summary>
/// The services of the run: everything in the catalog, narrowed by the customer profile
/// (<c>Profile:Services</c>), per-service <c>Enabled</c> flags and — optionally — the preflight result.
/// Used by <c>[RequiresServices]</c> to skip tests, by <c>ApiClientModule</c> to register clients and by
/// contract validation to pick the contract of the deployed version.
/// </summary>
public sealed class ServiceCatalog
{
    private static readonly object Lock = new();
    private static ServiceCatalog? _current;

    private readonly TestConfiguration _config;
    private readonly HashSet<string> _profileServices;
    private readonly ConcurrentDictionary<string, string> _unavailable = new(StringComparer.OrdinalIgnoreCase);

    public ServiceCatalog(TestConfiguration config)
    {
        _config = config;
        _profileServices = new HashSet<string>(config.Profile.Services, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The catalog of the process-wide configuration (built on first use).</summary>
    public static ServiceCatalog Current
    {
        get
        {
            lock (Lock)
            {
                return _current ??= new ServiceCatalog(ConfigurationProvider.Current);
            }
        }
        set
        {
            lock (Lock) { _current = value; }
        }
    }

    /// <summary>Rebuilds <see cref="Current"/> from configuration on next access (also forgets preflight results).</summary>
    public static void Reset()
    {
        lock (Lock) { _current = null; }
    }

    /// <summary>Selected profile, or an empty string when the run covers the whole catalog.</summary>
    public string ProfileName => _config.Profile.Name;

    /// <summary>Every service of the catalog, enabled or not.</summary>
    public IReadOnlyCollection<string> Known => _config.Services.Keys.ToArray();

    /// <summary>Services that take part in the run.</summary>
    public IReadOnlyCollection<string> Enabled =>
        _config.Services.Keys.Where(IsEnabled).ToArray();

    public bool IsKnown(string service) => _config.Services.ContainsKey(service);

    public bool IsEnabled(string service) => GetAvailability(service).IsAvailable;

    /// <summary>Configuration of a known service; throws for a name that is not in the catalog.</summary>
    public ServiceConfig Get(string service) =>
        _config.Services.TryGetValue(service, out var config)
            ? config
            : throw new KeyNotFoundException(UnknownMessage(service));

    public ServiceAvailability GetAvailability(string service)
    {
        if (!_config.Services.TryGetValue(service, out var config))
            return new ServiceAvailability(service, ServiceStatus.Unknown, UnknownMessage(service));

        if (!config.Enabled)
            return new ServiceAvailability(service, ServiceStatus.Disabled,
                $"Service '{service}' is disabled (Services:{service}:Enabled=false).");

        if (_profileServices.Count > 0 && !_profileServices.Contains(service))
            return new ServiceAvailability(service, ServiceStatus.NotInProfile,
                $"Service '{service}' is not part of {DescribeProfile()}.");

        if (_unavailable.TryGetValue(service, out var reason))
            return new ServiceAvailability(service, ServiceStatus.Unavailable,
                $"Service '{service}' is not reachable: {reason}");

        return new ServiceAvailability(service, ServiceStatus.Enabled, string.Empty);
    }

    /// <summary>
    /// The first reason why one of <paramref name="services"/> is not available, or null when all are.
    /// Unknown services are reported first — they are configuration errors, not skips.
    /// </summary>
    public ServiceAvailability? FirstUnavailable(IEnumerable<string> services)
    {
        var states = services.Select(GetAvailability).Where(a => !a.IsAvailable).ToList();
        return states.FirstOrDefault(a => a.Status == ServiceStatus.Unknown) ?? states.FirstOrDefault();
    }

    /// <summary>Version of the service deployed in the environment under test (empty when not configured).</summary>
    public string GetVersion(string service) =>
        _config.Services.TryGetValue(service, out var config) ? config.Version : string.Empty;

    /// <summary>
    /// Contract file of the service for the configured version: <c>Contracts[Version]</c>, otherwise
    /// the default <c>Contract</c>. Null when the service has no contract.
    /// </summary>
    public string? GetContractFile(string service)
    {
        if (!_config.Services.TryGetValue(service, out var config))
            return null;

        if (!string.IsNullOrEmpty(config.Version) && config.Contracts.TryGetValue(config.Version, out var versioned)
                                                  && !string.IsNullOrWhiteSpace(versioned))
            return versioned;

        return string.IsNullOrWhiteSpace(config.Contract) ? null : config.Contract;
    }

    /// <summary>Marks an enabled service as unreachable (preflight); tests that require it are skipped.</summary>
    public void MarkUnavailable(string service, string reason) => _unavailable[service] = reason;

    public void MarkAvailable(string service) => _unavailable.TryRemove(service, out _);

    /// <summary>
    /// Configuration problems that would otherwise surface as confusing test failures. Empty = fine.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        foreach (var name in _profileServices.Where(name => !_config.Services.ContainsKey(name)))
            problems.Add($"{DescribeProfile()} lists service '{name}', which is not in the catalog. " +
                         $"Known services: {KnownList()}.");

        foreach (var (name, service) in _config.Services)
        {
            if (!IsEnabled(name))
                continue;

            if (string.IsNullOrWhiteSpace(service.BaseUrl))
                problems.Add($"Service '{name}' is enabled but has no BaseUrl " +
                             $"(set Services:{name}:BaseUrl, TEST_Services__{name}__BaseUrl or Profile:BaseUrlTemplate).");
            else if (!Uri.TryCreate(service.BaseUrl, UriKind.Absolute, out var uri)
                     || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                problems.Add($"Service '{name}' has an invalid BaseUrl '{service.BaseUrl}' (expected http(s)://host[:port]).");

            if (!string.IsNullOrEmpty(service.Version) && service.Contracts.Count > 0
                                                       && !service.Contracts.ContainsKey(service.Version))
                problems.Add($"Service '{name}' runs version '{service.Version}' but the catalog has contracts only for " +
                             $"[{string.Join(", ", service.Contracts.Keys)}] - the default contract would be used.");
        }

        var duplicateKeys = _config.Services
            .Where(s => !string.IsNullOrWhiteSpace(s.Value.Key))
            .GroupBy(s => s.Value.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);
        foreach (var group in duplicateKeys)
            problems.Add($"Services [{string.Join(", ", group.Select(s => s.Key))}] share the key '{group.Key}'.");

        return problems;
    }

    /// <summary>Throws when <see cref="Validate"/> finds problems — call it once in the global setup.</summary>
    public void EnsureValid()
    {
        var problems = Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException(
                "Invalid service configuration:" + System.Environment.NewLine + " - " +
                string.Join(System.Environment.NewLine + " - ", problems));
    }

    /// <summary>One line per service for the run log.</summary>
    public string Describe()
    {
        var lines = new List<string>
        {
            _profileServices.Count == 0 && string.IsNullOrEmpty(ProfileName)
                ? $"Services: {Enabled.Count} of {Known.Count} enabled (no customer profile selected)"
                : $"Services: {Enabled.Count} of {Known.Count} enabled for {DescribeProfile()}"
        };

        foreach (var (name, service) in _config.Services.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            var availability = GetAvailability(name);
            var version = string.IsNullOrEmpty(service.Version) ? string.Empty : $" v{service.Version}";
            lines.Add(availability.IsAvailable
                ? $"  [x] {name}{version}  {service.BaseUrl}"
                : $"  [ ] {name}{version}  ({availability.Status})");
        }

        return string.Join(System.Environment.NewLine, lines);
    }

    private string DescribeProfile() =>
        string.IsNullOrEmpty(ProfileName) ? "the configured Profile:Services" : $"customer profile '{ProfileName}'";

    private string KnownList() => _config.Services.Count == 0
        ? "(none configured)"
        : string.Join(", ", _config.Services.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));

    private string UnknownMessage(string service) =>
        $"Service '{service}' is not in the service catalog. Known services: {KnownList()}. " +
        "Register it in services.catalog.json (or the Services section of appsettings.test.json).";
}

/// <summary>
/// A test needs a service that is in the catalog but not part of this run (customer profile, disabled,
/// or unreachable in preflight Skip mode). In fixture setup <c>BaseTest</c> turns it into a skip;
/// declare the dependency up front with <c>[RequiresServices]</c> to skip without running any setup.
/// </summary>
public sealed class ServiceNotAvailableException : Exception
{
    public ServiceNotAvailableException(ServiceAvailability availability)
        : base(availability.Reason + $" Mark tests that need it with [RequiresServices(\"{availability.Service}\")].")
    {
        Availability = availability;
    }

    public ServiceAvailability Availability { get; }

    public string Service => Availability.Service;

    /// <summary>The reason without the hint — used as the skip message.</summary>
    public string Reason => Availability.Reason;
}
