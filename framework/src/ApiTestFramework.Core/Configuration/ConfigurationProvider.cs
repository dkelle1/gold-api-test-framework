using System.Text;
using System.Text.RegularExpressions;
using ApiTestFramework.Core.Auth;
using Microsoft.Extensions.Configuration;

namespace ApiTestFramework.Core.Configuration;

/// <summary>
/// Test configuration, lowest to highest precedence:
/// <list type="number">
///   <item>the service catalog (<c>services.catalog.json</c>, optional),</item>
///   <item><c>appsettings.test.json</c>,</item>
///   <item><c>appsettings.test.{TEST_ENVIRONMENT}.json</c> (optional),</item>
///   <item>the customer profile <c>profiles/{TEST_PROFILE}.json</c> (required once TEST_PROFILE is set),</item>
///   <item>TEST_-prefixed environment variables — which include the values from a .env file
///         (see <see cref="DotEnv"/>; real environment variables win over the file).</item>
/// </list>
/// <see cref="Sources"/> tells which of them were actually found.
/// </summary>
public static class ConfigurationProvider
{
    /// <summary>Selects the environment overlay <c>appsettings.test.{value}.json</c>.</summary>
    public const string EnvironmentVariable = "TEST_ENVIRONMENT";

    /// <summary>Selects the customer profile <c>profiles/{value}.json</c>.</summary>
    public const string ProfileVariable = "TEST_PROFILE";

    /// <summary>Directory with the profile files (default: <c>profiles</c> next to the test assembly).</summary>
    public const string ProfilesDirectoryVariable = "TEST_PROFILES_DIR";

    /// <summary>Path of the service catalog (default: <c>services.catalog.json</c> next to the test assembly).</summary>
    public const string CatalogFileVariable = "TEST_CATALOG_FILE";

    public const string DefaultCatalogFile = "services.catalog.json";
    public const string DefaultProfilesDirectory = "profiles";

    private static readonly object Lock = new();
    private static IConfiguration? _configuration;
    private static ConfigurationSources? _sources;
    private static TestConfiguration? _current;

    public static IConfiguration Configuration
    {
        get
        {
            EnsureLoaded();
            return _configuration!;
        }
    }

    /// <summary>The files and variables the configuration was built from (found or not).</summary>
    public static ConfigurationSources Sources
    {
        get
        {
            EnsureLoaded();
            return _sources!;
        }
    }

    /// <summary>The bound configuration, cached for the process (see <see cref="Reset"/>).</summary>
    public static TestConfiguration Current
    {
        get
        {
            lock (Lock)
            {
                return _current ??= Bind(Configuration);
            }
        }
    }

    /// <summary>Binds a fresh <see cref="TestConfiguration"/> (callers may modify it freely).</summary>
    public static TestConfiguration GetTestConfiguration() => Bind(Configuration);

    /// <summary>
    /// Replaces the process-wide configuration — for tests of the framework itself and for consumers
    /// that assemble their configuration differently.
    /// </summary>
    public static void Use(IConfiguration configuration, ConfigurationSources? sources = null)
    {
        lock (Lock)
        {
            _configuration = configuration;
            _sources = sources ?? ConfigurationSources.Empty;
            _current = null;
        }
        ServiceCatalog.Reset();
    }

    /// <summary>Drops the cached configuration; the next access loads it again from files and environment.</summary>
    public static void Reset()
    {
        lock (Lock)
        {
            _configuration = null;
            _sources = null;
            _current = null;
        }
        ServiceCatalog.Reset();
    }

    private static void EnsureLoaded()
    {
        lock (Lock)
        {
            if (_configuration is not null)
                return;

            // .env first: it may set TEST_ENVIRONMENT, TEST_PROFILE and any TEST_* override below
            DotEnv.LoadDefault();

            (_configuration, _sources) = Load(ConfigurationLoadOptions.FromEnvironment());
        }
    }

    /// <summary>
    /// Builds the layered configuration described by <paramref name="options"/> without touching
    /// the process-wide instance.
    /// </summary>
    /// <exception cref="ProfileNotFoundException">A profile is selected but its file does not exist.</exception>
    public static (IConfiguration Configuration, ConfigurationSources Sources) Load(ConfigurationLoadOptions options)
    {
        var baseDirectory = Path.GetFullPath(options.BaseDirectory);
        var sources = new List<ConfigurationSourceInfo>();

        // ---- files below the profile -------------------------------------------------------
        var lower = new ConfigurationBuilder();

        var catalogPath = Path.GetFullPath(Path.Combine(baseDirectory, options.CatalogFile ?? DefaultCatalogFile));
        var catalogExplicit = options.CatalogFile is not null;
        if (File.Exists(catalogPath))
        {
            lower.AddJsonFile(catalogPath, optional: false, reloadOnChange: false);
            sources.Add(new ConfigurationSourceInfo("catalog", catalogPath, true));
        }
        else if (catalogExplicit)
        {
            throw new FileNotFoundException(
                $"{CatalogFileVariable} points to a missing service catalog.", catalogPath);
        }
        else
        {
            sources.Add(new ConfigurationSourceInfo("catalog", catalogPath, false, "optional"));
        }

        var settingsPath = Path.Combine(baseDirectory, "appsettings.test.json");
        if (File.Exists(settingsPath))
        {
            lower.AddJsonFile(settingsPath, optional: false, reloadOnChange: false);
            sources.Add(new ConfigurationSourceInfo("settings", settingsPath, true));
        }
        else if (options.RequireSettingsFile)
        {
            throw new FileNotFoundException(
                "appsettings.test.json was not found next to the test assembly. Add it to the test project with " +
                "<CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>.", settingsPath);
        }
        else
        {
            sources.Add(new ConfigurationSourceInfo("settings", settingsPath, false, "optional"));
        }

        var environment = string.IsNullOrWhiteSpace(options.Environment) ? "Development" : options.Environment!.Trim();
        var overlayPath = Path.Combine(baseDirectory, $"appsettings.test.{environment}.json");
        if (File.Exists(overlayPath))
        {
            lower.AddJsonFile(overlayPath, optional: false, reloadOnChange: false);
            sources.Add(new ConfigurationSourceInfo("environment", overlayPath, true, $"{EnvironmentVariable}={environment}"));
        }
        else
        {
            // Not an error (the label alone may be all a run needs) but never silent: a typo in
            // TEST_ENVIRONMENT or an overlay that is not copied to the output shows up in Describe().
            var note = string.IsNullOrWhiteSpace(options.Environment)
                ? "optional, default environment"
                : $"{EnvironmentVariable}={environment} but the file does not exist - no overlay applied";
            sources.Add(new ConfigurationSourceInfo("environment", overlayPath, false, note));
        }

        // ---- profile + environment variables -----------------------------------------------
        var upper = new ConfigurationBuilder();
        var profile = options.Profile?.Trim() ?? string.Empty;
        if (profile.Length > 0)
        {
            if (!Regex.IsMatch(profile, @"^[A-Za-z0-9][A-Za-z0-9._-]*$"))
                throw new ProfileNotFoundException(profile, string.Empty, Array.Empty<string>(),
                    $"Invalid {ProfileVariable} '{profile}': use letters, digits, '.', '_' and '-' only.");

            var profilesDirectory = Path.GetFullPath(
                Path.Combine(baseDirectory, options.ProfilesDirectory ?? DefaultProfilesDirectory));
            var profilePath = Path.Combine(profilesDirectory, profile + ".json");
            if (!File.Exists(profilePath))
                throw new ProfileNotFoundException(profile, profilePath, ListProfiles(profilesDirectory));

            upper.AddJsonFile(profilePath, optional: false, reloadOnChange: false);
            sources.Add(new ConfigurationSourceInfo("profile", profilePath, true, $"{ProfileVariable}={profile}"));
        }
        else
        {
            sources.Add(new ConfigurationSourceInfo("profile", "(none)", false,
                $"{ProfileVariable} is not set - every catalog service is enabled"));
        }

        if (options.IncludeEnvironmentVariables)
        {
            upper.AddEnvironmentVariables(prefix: options.EnvironmentVariablePrefix);
            var dotEnv = DotEnv.LoadedFrom is null ? "no .env file" : $".env: {DotEnv.LoadedFrom}";
            sources.Add(new ConfigurationSourceInfo("variables", $"{options.EnvironmentVariablePrefix}*", true, dotEnv));
        }

        if (options.Overrides is { Count: > 0 })
        {
            upper.AddInMemoryCollection(options.Overrides);
            sources.Add(new ConfigurationSourceInfo("overrides", $"{options.Overrides.Count} in-memory value(s)", true));
        }

        var lowerConfiguration = lower.Build();
        var upperConfiguration = upper.Build();

        // Values derived from the profile sit between the files and the profile/environment layer, so
        // an explicit Services:<Name>:BaseUrl in the profile or a TEST_ variable still wins.
        var derived = DeriveBaseUrls(lowerConfiguration, upperConfiguration, profile);

        var top = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (profile.Length > 0)
            top["Profile:Name"] = profile;

        var configuration = new ConfigurationBuilder()
            .AddConfiguration(lowerConfiguration)
            .AddInMemoryCollection(derived)
            .AddConfiguration(upperConfiguration)
            .AddInMemoryCollection(top)
            .Build();

        return (configuration, new ConfigurationSources(sources, environment, profile));
    }

    /// <summary>
    /// Binds <see cref="TestConfiguration"/> and resolves what plain binding cannot: the comma-separated
    /// form of <c>Profile:Services</c> and per-service authentication merged over the global section.
    /// </summary>
    public static TestConfiguration Bind(IConfiguration configuration)
    {
        var config = new TestConfiguration();
        configuration.Bind(config);

        // TEST_Profile__Services=A,B is far easier to pass on a command line than an indexed list
        var servicesScalar = configuration["Profile:Services"];
        if (!string.IsNullOrWhiteSpace(servicesScalar))
            config.Profile.Services = Split(servicesScalar);

        foreach (var (name, service) in config.Services)
        {
            var section = configuration.GetSection($"Services:{name}:Authentication");
            if (!section.Exists())
            {
                service.Authentication = null;
                continue;
            }

            var options = new AuthenticationOptions();
            configuration.GetSection("Authentication").Bind(options);
            section.Bind(options);

            // As for the global provider: the token endpoint of the issuing service and the tenant
            // header of the token request. Only OAuth2 needs them, and only OAuth2 may fail on them.
            service.Authentication = options.Mode.StartsWith("oauth2", StringComparison.OrdinalIgnoreCase)
                ? AuthenticationProviderFactory.Resolve(options, configuration)
                : options;
        }

        return config;
    }

    /// <summary>Names of the profiles (files without extension) in a directory.</summary>
    public static IReadOnlyList<string> ListProfiles(string? profilesDirectory = null)
    {
        var directory = profilesDirectory
            ?? Path.Combine(AppContext.BaseDirectory,
                System.Environment.GetEnvironmentVariable(ProfilesDirectoryVariable) ?? DefaultProfilesDirectory);
        if (!Directory.Exists(directory))
            return Array.Empty<string>();

        return Directory.GetFiles(directory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Dictionary<string, string?> DeriveBaseUrls(
        IConfiguration lower, IConfiguration upper, string profile)
    {
        var derived = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        string? Read(string key) => upper[key] ?? lower[key];

        var template = Read("Profile:BaseUrlTemplate");
        if (string.IsNullOrWhiteSpace(template))
            return derived;

        var names = lower.GetSection("Services").GetChildren().Select(c => c.Key)
            .Concat(upper.GetSection("Services").GetChildren().Select(c => c.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var tenant = Read("Tenant:Value") ?? string.Empty;
        foreach (var name in names)
        {
            var key = Read($"Services:{name}:Key");
            if (string.IsNullOrWhiteSpace(key))
                key = name.ToLowerInvariant();

            derived[$"Services:{name}:BaseUrl"] = template
                .Replace("{service}", name, StringComparison.OrdinalIgnoreCase)
                .Replace("{key}", key, StringComparison.OrdinalIgnoreCase)
                .Replace("{tenant}", tenant, StringComparison.OrdinalIgnoreCase)
                .Replace("{profile}", profile, StringComparison.OrdinalIgnoreCase);
        }

        return derived;
    }

    private static List<string> Split(string value) =>
        value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}

/// <summary>Where <see cref="ConfigurationProvider.Load"/> looks. Defaults mirror the process environment.</summary>
public sealed class ConfigurationLoadOptions
{
    /// <summary>Directory holding appsettings.test.json (default: the test assembly directory).</summary>
    public string BaseDirectory { get; init; } = AppContext.BaseDirectory;

    /// <summary>Environment overlay name (TEST_ENVIRONMENT); null or empty = Development.</summary>
    public string? Environment { get; init; }

    /// <summary>Customer profile name (TEST_PROFILE); null or empty = none.</summary>
    public string? Profile { get; init; }

    /// <summary>Profile directory, absolute or relative to <see cref="BaseDirectory"/> (default: profiles).</summary>
    public string? ProfilesDirectory { get; init; }

    /// <summary>Catalog file, absolute or relative to <see cref="BaseDirectory"/>. When set the file must exist.</summary>
    public string? CatalogFile { get; init; }

    public bool RequireSettingsFile { get; init; } = true;

    public bool IncludeEnvironmentVariables { get; init; } = true;

    public string EnvironmentVariablePrefix { get; init; } = "TEST_";

    /// <summary>Highest-precedence values (keys with ':' separators) — mainly for tests.</summary>
    public IDictionary<string, string?>? Overrides { get; init; }

    public static ConfigurationLoadOptions FromEnvironment() => new()
    {
        Environment = Read(ConfigurationProvider.EnvironmentVariable),
        Profile = Read(ConfigurationProvider.ProfileVariable),
        ProfilesDirectory = Read(ConfigurationProvider.ProfilesDirectoryVariable),
        CatalogFile = Read(ConfigurationProvider.CatalogFileVariable),
    };

    private static string? Read(string variable)
    {
        var value = System.Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>One layer of the configuration.</summary>
/// <param name="Kind">catalog | settings | environment | profile | variables | overrides.</param>
/// <param name="Location">File path or a description of the source.</param>
/// <param name="Loaded">False when the (optional) source was not found.</param>
/// <param name="Note">Why it was (not) loaded.</param>
public sealed record ConfigurationSourceInfo(string Kind, string Location, bool Loaded, string? Note = null);

/// <summary>The layers a configuration was built from, lowest precedence first.</summary>
public sealed class ConfigurationSources
{
    public static readonly ConfigurationSources Empty =
        new(Array.Empty<ConfigurationSourceInfo>(), "Development", string.Empty);

    public ConfigurationSources(IReadOnlyList<ConfigurationSourceInfo> items, string environment, string profile)
    {
        Items = items;
        Environment = environment;
        Profile = profile;
    }

    public IReadOnlyList<ConfigurationSourceInfo> Items { get; }

    public string Environment { get; }

    /// <summary>Selected profile, or an empty string.</summary>
    public string Profile { get; }

    /// <summary>Sources that were asked for but not found — worth a warning in the run log.</summary>
    public IEnumerable<ConfigurationSourceInfo> Missing =>
        Items.Where(i => !i.Loaded && i.Note is not null && i.Note.Contains("does not exist", StringComparison.Ordinal));

    /// <summary>Multi-line summary for the run log (no values — they may be secrets).</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        text.AppendLine("Configuration sources (lowest to highest precedence):");
        foreach (var item in Items)
        {
            text.Append(item.Loaded ? "  [x] " : "  [ ] ")
                .Append(item.Kind.PadRight(12))
                .Append(item.Location);
            if (!string.IsNullOrEmpty(item.Note))
                text.Append("  (").Append(item.Note).Append(')');
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }
}

/// <summary>TEST_PROFILE names a profile that has no file — the run must not silently test "everything".</summary>
public sealed class ProfileNotFoundException : Exception
{
    public ProfileNotFoundException(string profile, string path, IReadOnlyList<string> available, string? message = null)
        : base(message ?? BuildMessage(profile, path, available))
    {
        Profile = profile;
        Path = path;
        Available = available;
    }

    public string Profile { get; }
    public string Path { get; }
    public IReadOnlyList<string> Available { get; }

    private static string BuildMessage(string profile, string path, IReadOnlyList<string> available)
    {
        var known = available.Count == 0 ? "none found" : string.Join(", ", available);
        return $"Customer profile '{profile}' was not found: {path} does not exist. Available profiles: {known}. " +
               $"Check {ConfigurationProvider.ProfileVariable} / {ConfigurationProvider.ProfilesDirectoryVariable} and that " +
               "the test project copies profiles/*.json to its output directory.";
    }
}
