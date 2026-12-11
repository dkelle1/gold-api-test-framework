using System.Text.Json;
using ApiTestFramework.OpenApi.Loader;

namespace ApiTestFramework.OpenApi.Generator;

/// <summary>What <see cref="GeneratorRunner.Run"/> should do.</summary>
public sealed class GeneratorRunOptions
{
    /// <summary>Path of the generator.json.</summary>
    public required string ConfigPath { get; init; }

    /// <summary>Only these services (case-insensitive); empty = all.</summary>
    public IReadOnlyCollection<string> Services { get; init; } = Array.Empty<string>();

    /// <summary>Write nothing; report files that differ from what would be generated.</summary>
    public bool Check { get; init; }

    /// <summary>Overrides <see cref="GeneratorConfig.Strict"/> when set.</summary>
    public bool? Strict { get; init; }

    public TextWriter Output { get; init; } = TextWriter.Null;

    public TextWriter Error { get; init; } = TextWriter.Null;
}

/// <summary>Outcome of a generator run.</summary>
public sealed class GeneratorRunResult
{
    /// <summary>0 = ok, 1 = a contract failed or (check) files are stale, 2 = unusable configuration.</summary>
    public int ExitCode { get; internal set; }

    public int Builders { get; internal set; }

    public int TestCases { get; internal set; }

    /// <summary>Files written (or, with <c>Check</c>, that would be written).</summary>
    public List<string> Changed { get; } = new();

    /// <summary>Generated files nothing produces any more — deleted (or, with <c>Check</c>, reported).</summary>
    public List<string> Orphaned { get; } = new();

    public List<string> Warnings { get; } = new();

    public List<string> Errors { get; } = new();
}

/// <summary>
/// Regenerates the artifacts of ONE consumer project from its committed contracts, as described by
/// a generator.json: fluent test-data builders (<c>*.g.cs</c>) and test class scaffolds.
/// All paths are relative to the config file, so the generator knows nothing about any product.
/// </summary>
public static class GeneratorRunner
{
    private sealed record ServicePlan(string Name, string ContractPath, ServiceEntry Settings);

    public static GeneratorRunResult Run(GeneratorRunOptions options)
    {
        var result = new GeneratorRunResult();
        var output = options.Output;
        var error = options.Error;

        var configPath = Path.GetFullPath(options.ConfigPath);
        if (!File.Exists(configPath))
            return Fail(result, error, 2, $"Config file not found: {configPath}");

        GeneratorConfig config;
        try
        {
            config = GeneratorConfig.Load(configPath);
        }
        catch (InvalidOperationException ex)
        {
            return Fail(result, error, 2, ex.Message);
        }

        var configErrors = config.Validate();
        if (configErrors.Count > 0)
        {
            foreach (var message in configErrors)
                Fail(result, error, 2, $"Invalid config: {message}");
            return result;
        }

        var baseDir = Path.GetDirectoryName(configPath)!;
        string Resolve(string relative) => Path.GetFullPath(Path.Combine(baseDir, relative));
        string Rel(string path) => Path.GetRelativePath(baseDir, path).Replace('\\', '/');

        List<ServicePlan> services;
        try
        {
            services = ResolveServices(config, baseDir, output);
        }
        catch (InvalidOperationException ex)
        {
            return Fail(result, error, 2, ex.Message);
        }

        if (options.Services.Count > 0)
        {
            var unknown = options.Services
                .Where(wanted => !services.Any(s => string.Equals(s.Name, wanted, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (unknown.Count > 0)
            {
                return Fail(result, error, 2,
                    $"Unknown service(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", services.Select(s => s.Name))}.");
            }

            services = services
                .Where(s => options.Services.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        output.WriteLine($"Config: {configPath}");

        var strict = options.Strict ?? config.Strict;
        var filtered = options.Services.Count > 0;
        var planned = new Dictionary<string, string>(StringComparer.Ordinal);
        // directory -> search pattern of generated files this run fully owns (safe to clean)
        var owned = new Dictionary<string, string>(StringComparer.Ordinal);
        var failed = false;

        foreach (var service in services)
        {
            if (!File.Exists(service.ContractPath))
            {
                failed = true;
                Fail(result, error, 1, $"[{service.Name}] contract file not found: {service.ContractPath}");
                continue;
            }

            try
            {
                var files = new Dictionary<string, string>(StringComparer.Ordinal);
                var loaded = OpenApiSpecLoader.Load(service.ContractPath, new OpenApiLoadOptions { Strict = strict });
                var warnings = new List<string>(loaded.Warnings);

                if (loaded.Converted)
                    output.WriteLine($"[{service.Name}] OpenAPI {loaded.SourceVersion} contract down-converted to 3.0 in memory.");

                // --- 1. Builders from request schemas ---------------------------
                if (config.Builders is { } builders && service.Settings.Builders)
                {
                    var extraction = SchemaExtractor.ExtractRequestSchemas(loaded.Document, ExtractionOptions(config, service.Settings));
                    warnings.AddRange(extraction.Warnings);

                    var generated = BuilderScaffolder.GenerateBuilders(
                        extraction.Schemas,
                        dtoNamespace: builders.DtoNamespace.ForService(service.Name),
                        builderNamespace: builders.Namespace.ForService(service.Name),
                        sourceName: Rel(service.ContractPath),
                        options: new BuilderOptions
                        {
                            RegenerateHint = config.RegenerateHint,
                            DefaultRules = builders.Defaults
                        });

                    var outDir = Resolve(builders.OutputDir.ForService(service.Name));
                    foreach (var (fileName, content) in generated)
                        files[Path.Combine(outDir, fileName)] = content;

                    // Stale builders of deleted schemas disappear — but only from a directory no
                    // other (unprocessed) service generates into.
                    if (!filtered || builders.OutputDir.Contains("{service}", StringComparison.Ordinal))
                        owned[outDir] = "*.g.cs";

                    output.WriteLine($"[{service.Name}] {generated.Count} builder(s) -> {Rel(outDir)}");
                    result.Builders += generated.Count;
                }

                // --- 2. Test scaffolds --------------------------------------------
                if (config.Scaffolds is { } scaffolds && service.Settings.Scaffolds)
                {
                    var testCases = TestCaseScaffolder.GenerateTestCases(
                        OpenApiSpecLoader.GetEndpoints(loaded.Document), service.Name);
                    var testClass = TestCaseScaffolder.GenerateCSharpTestClass(
                        testCases, scaffolds.Namespace.ForService(service.Name));

                    var outDir = Resolve(scaffolds.OutputDir.ForService(service.Name));
                    // .cs.txt by default: scaffolds are templates, promoted to .cs by hand
                    var scaffoldPath = Path.Combine(outDir, $"{service.Name}GeneratedTests{scaffolds.FileExtension}");
                    if (testCases.Count > 0)
                        files[scaffoldPath] = testClass;

                    if (!filtered)
                        owned[outDir] = $"*GeneratedTests{scaffolds.FileExtension}";

                    output.WriteLine($"[{service.Name}] {testCases.Count} test case(s) -> {Rel(scaffoldPath)}");
                    result.TestCases += testCases.Count;
                }

                foreach (var warning in warnings)
                {
                    result.Warnings.Add($"[{service.Name}] {warning}");
                    error.WriteLine($"[{service.Name}] warning: {warning}");
                }

                foreach (var (path, content) in files)
                    planned[path] = content;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException)
            {
                failed = true;
                Fail(result, error, 1, $"[{service.Name}] {ex.Message}");
            }
        }

        // A failed service must not make its (still valid) files look orphaned.
        var orphans = failed
            ? new List<string>()
            : owned
                .Where(dir => Directory.Exists(dir.Key))
                .SelectMany(dir => Directory.GetFiles(dir.Key, dir.Value))
                .Where(file => !planned.ContainsKey(file))
                .OrderBy(file => file, StringComparer.Ordinal)
                .ToList();

        foreach (var (path, content) in planned.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var current = File.Exists(path) ? File.ReadAllText(path) : null;
            if (current is not null && SameText(current, content))
                continue;

            result.Changed.Add(Rel(path));
            if (options.Check)
            {
                error.WriteLine($"STALE    {Rel(path)} ({(current is null ? "missing" : "differs")})");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        foreach (var orphan in orphans)
        {
            result.Orphaned.Add(Rel(orphan));
            if (options.Check)
                error.WriteLine($"STALE    {Rel(orphan)} (no longer generated)");
            else
                File.Delete(orphan);
        }

        output.WriteLine();
        if (options.Check)
        {
            var stale = result.Changed.Count + result.Orphaned.Count;
            if (stale > 0)
            {
                result.ExitCode = Math.Max(result.ExitCode, 1);
                error.WriteLine($"{stale} generated file(s) are stale. Regenerate: {config.RegenerateHint}");
            }
            else if (result.ExitCode == 0)
            {
                output.WriteLine($"Up to date: {planned.Count} generated file(s) match the contracts.");
            }
        }
        else
        {
            output.WriteLine($"Done: {result.Builders} builders, {result.TestCases} test cases scaffolded.");
        }

        if (result.Errors.Count > 0)
            error.WriteLine($"{result.Errors.Count} error(s).");

        return result;
    }

    private static GeneratorRunResult Fail(GeneratorRunResult result, TextWriter error, int exitCode, string message)
    {
        result.Errors.Add(message);
        result.ExitCode = Math.Max(result.ExitCode, exitCode);
        error.WriteLine(message);
        return result;
    }

    /// <summary>Line endings differ between checkouts (autocrlf); the generated text does not.</summary>
    private static bool SameText(string a, string b)
        => string.Equals(a.Replace("\r\n", "\n"), b.Replace("\r\n", "\n"), StringComparison.Ordinal);

    private static SchemaExtractionOptions ExtractionOptions(GeneratorConfig config, ServiceEntry service)
    {
        var mappings = new Dictionary<string, string>(config.TypeMappings, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in service.TypeMappings ?? new Dictionary<string, string>())
            mappings[key] = value;

        return new SchemaExtractionOptions
        {
            TypeMappings = mappings,
            PropertyNaming = Enum.Parse<PropertyNaming>(service.PropertyNaming ?? config.PropertyNaming, ignoreCase: true)
        };
    }

    /// <summary>
    /// Catalog services (those with a contract) in catalog order, then the config's own list:
    /// an entry of a catalog service overrides it, any other entry is added.
    /// </summary>
    private static List<ServicePlan> ResolveServices(GeneratorConfig config, string baseDir, TextWriter output)
    {
        var plans = new List<ServicePlan>();
        var swaggerDir = Path.GetFullPath(Path.Combine(baseDir, config.SwaggerDir));

        if (!string.IsNullOrWhiteSpace(config.Catalog))
        {
            var catalogPath = Path.GetFullPath(Path.Combine(baseDir, config.Catalog));
            if (!File.Exists(catalogPath))
                throw new InvalidOperationException($"Service catalog not found: {catalogPath}");

            JsonDocument catalog;
            try
            {
                catalog = JsonDocument.Parse(File.ReadAllText(catalogPath), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Invalid service catalog '{catalogPath}': {ex.Message}", ex);
            }

            using (catalog)
            {
                var catalogDir = Path.GetDirectoryName(catalogPath)!;
                var contractsDir = Property(catalog.RootElement, "ContractsDir") is { ValueKind: JsonValueKind.String } dir
                    ? Path.GetFullPath(Path.Combine(catalogDir, dir.GetString()!))
                    : swaggerDir;

                if (Property(catalog.RootElement, "Services") is { ValueKind: JsonValueKind.Object } catalogServices)
                {
                    foreach (var service in catalogServices.EnumerateObject())
                    {
                        var contract = service.Value.ValueKind == JsonValueKind.Object
                                       && Property(service.Value, "Contract") is { ValueKind: JsonValueKind.String } file
                            ? file.GetString()
                            : null;

                        if (string.IsNullOrWhiteSpace(contract))
                        {
                            output.WriteLine($"[{service.Name}] no 'Contract' in the catalog - nothing to generate.");
                            continue;
                        }

                        plans.Add(new ServicePlan(service.Name, Path.Combine(contractsDir, contract),
                            new ServiceEntry { Name = service.Name }));
                    }
                }
            }
        }

        foreach (var entry in config.Services)
        {
            var index = plans.FindIndex(p => string.Equals(p.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                var contractPath = string.IsNullOrWhiteSpace(entry.Swagger)
                    ? plans[index].ContractPath
                    : Path.Combine(swaggerDir, entry.Swagger);
                plans[index] = new ServicePlan(plans[index].Name, contractPath, entry);
            }
            else if (string.IsNullOrWhiteSpace(entry.Swagger))
            {
                throw new InvalidOperationException(
                    $"Invalid config: service '{entry.Name}' is not in the catalog and has no 'swagger' file.");
            }
            else
            {
                plans.Add(new ServicePlan(entry.Name, Path.Combine(swaggerDir, entry.Swagger), entry));
            }
        }

        if (plans.Count == 0)
            throw new InvalidOperationException("Invalid config: no service with a contract found.");

        return plans;
    }

    /// <summary>Catalog keys are PascalCase by convention, but configuration keys are case-insensitive.</summary>
    private static JsonElement? Property(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }
}
