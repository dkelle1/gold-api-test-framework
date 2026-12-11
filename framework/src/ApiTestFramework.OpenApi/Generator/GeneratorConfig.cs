using System.Text.Json;

namespace ApiTestFramework.OpenApi.Generator;

/// <summary>
/// Shape of generator.json. Paths are relative to the config file;
/// "{service}" in any template is replaced with the service name.
/// <para>
/// Services come from a service catalog (<see cref="Catalog"/>, the file the tests and the Python
/// tools read as well), from the explicit <see cref="Services"/> list, or from both — a list entry
/// then overrides or adds to the catalog entry of the same name.
/// </para>
/// </summary>
public sealed class GeneratorConfig
{
    /// <summary>
    /// Path of the service catalog (e.g. "services.catalog.json"). Every catalog service with a
    /// <c>Contract</c> is generated; contracts are looked up in the catalog's <c>ContractsDir</c>.
    /// </summary>
    public string? Catalog { get; set; }

    /// <summary>Directory holding the offline swagger files of the <see cref="Services"/> list.</summary>
    public string SwaggerDir { get; set; } = "swagger";

    /// <summary>Shown in the header of generated builders ("Regenerate: ...").</summary>
    public string RegenerateHint { get; set; } = "ApiTestFramework.Generator.Cli";

    /// <summary>True: any problem the OpenAPI reader reports in a contract fails the run.</summary>
    public bool Strict { get; set; }

    /// <summary>OpenAPI type → CLR type, e.g. <c>"string:uuid": "Guid"</c>. See SchemaExtractionOptions.TypeMappings.</summary>
    public Dictionary<string, string> TypeMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"NSwag" (default) or "PascalCase" — how JSON names map to the DTO property names.</summary>
    public string PropertyNaming { get; set; } = nameof(Generator.PropertyNaming.NSwag);

    public List<ServiceEntry> Services { get; set; } = new();

    /// <summary>Omit to skip builder generation.</summary>
    public BuilderSettings? Builders { get; set; }

    /// <summary>Omit to skip test scaffold generation.</summary>
    public ScaffoldSettings? Scaffolds { get; set; }

    /// <summary>Reads a generator.json (comments and trailing commas allowed).</summary>
    public static GeneratorConfig Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<GeneratorConfig>(File.ReadAllText(path), JsonOptions)
                   ?? throw new InvalidOperationException($"Empty generator config: {path}");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid generator config '{path}': {ex.Message}", ex);
        }
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public List<string> Validate()
    {
        var errors = new List<string>();
        if (Services.Count == 0 && string.IsNullOrWhiteSpace(Catalog))
            errors.Add("'services' must list at least one service (or set 'catalog').");
        foreach (var service in Services)
        {
            if (string.IsNullOrWhiteSpace(service.Name)) errors.Add("every service needs a 'name'.");
            if (string.IsNullOrWhiteSpace(service.Swagger) && string.IsNullOrWhiteSpace(Catalog))
                errors.Add($"service '{service.Name}' needs a 'swagger' file.");
            if (service.PropertyNaming is not null && !Enum.TryParse<PropertyNaming>(service.PropertyNaming, true, out _))
                errors.Add($"service '{service.Name}': 'propertyNaming' must be 'NSwag' or 'PascalCase'.");
        }
        if (!Enum.TryParse<PropertyNaming>(PropertyNaming, true, out _))
            errors.Add("'propertyNaming' must be 'NSwag' or 'PascalCase'.");
        if (Builders is { } b && (string.IsNullOrWhiteSpace(b.OutputDir) || string.IsNullOrWhiteSpace(b.Namespace) || string.IsNullOrWhiteSpace(b.DtoNamespace)))
            errors.Add("'builders' needs 'outputDir', 'namespace' and 'dtoNamespace'.");
        if (Scaffolds is { } s && (string.IsNullOrWhiteSpace(s.OutputDir) || string.IsNullOrWhiteSpace(s.Namespace)))
            errors.Add("'scaffolds' needs 'outputDir' and 'namespace'.");
        if (Builders is null && Scaffolds is null)
            errors.Add("nothing to generate: configure 'builders' and/or 'scaffolds'.");
        return errors;
    }
}

public sealed class ServiceEntry
{
    /// <summary>Service name, e.g. "OrderService" — used in namespaces and file names.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Swagger file name inside <see cref="GeneratorConfig.SwaggerDir"/>. Optional when the service
    /// comes from the catalog (the catalog's <c>Contract</c> is used).
    /// </summary>
    public string Swagger { get; set; } = string.Empty;

    /// <summary>Per-service additions to <see cref="GeneratorConfig.TypeMappings"/> (a service whose DTOs use other types).</summary>
    public Dictionary<string, string>? TypeMappings { get; set; }

    /// <summary>Per-service override of <see cref="GeneratorConfig.PropertyNaming"/>.</summary>
    public string? PropertyNaming { get; set; }

    /// <summary>False: no builders for this service (e.g. it has no DTO classes yet).</summary>
    public bool Builders { get; set; } = true;

    /// <summary>False: no test scaffold for this service.</summary>
    public bool Scaffolds { get; set; } = true;
}

public sealed class BuilderSettings
{
    /// <summary>e.g. "MyProduct.Steps/Builders/{service}/Generated"</summary>
    public string OutputDir { get; set; } = string.Empty;

    /// <summary>e.g. "MyProduct.Steps.Builders.{service}"</summary>
    public string Namespace { get; set; } = string.Empty;

    /// <summary>Namespace of the DTOs the builders construct, e.g. "MyProduct.Clients.{service}"</summary>
    public string DtoNamespace { get; set; } = string.Empty;

    /// <summary>
    /// Product-specific default values, evaluated before the built-in heuristics (first match wins),
    /// e.g. <c>{ "type": "string", "nameContains": "sku", "expression": "Faker.Commerce.Ean13()" }</c>.
    /// </summary>
    public List<DefaultValueRule> Defaults { get; set; } = new();
}

public sealed class ScaffoldSettings
{
    /// <summary>e.g. "MyProduct.Tests/Generated"</summary>
    public string OutputDir { get; set; } = string.Empty;

    /// <summary>e.g. "MyProduct.Tests.{service}"</summary>
    public string Namespace { get; set; } = string.Empty;

    /// <summary>".cs.txt" (default, not compiled) or ".cs".</summary>
    public string FileExtension { get; set; } = ".cs.txt";
}

internal static class TemplateExtensions
{
    public static string ForService(this string template, string serviceName)
        => template.Replace("{service}", serviceName);
}
