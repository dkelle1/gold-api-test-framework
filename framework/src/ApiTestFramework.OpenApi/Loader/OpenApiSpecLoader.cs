using ApiTestFramework.OpenApi.Generator;
using ApiTestFramework.OpenApi.Models;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Exceptions;
using Microsoft.OpenApi.Models;
using Microsoft.OpenApi.Readers;
using Microsoft.OpenApi.Readers.Exceptions;

namespace ApiTestFramework.OpenApi.Loader;

/// <summary>How strictly a contract is read.</summary>
public sealed class OpenApiLoadOptions
{
    /// <summary>
    /// True: every problem the reader reports is an error (the behaviour of <see cref="OpenApiSpecLoader.LoadFromFile"/>).
    /// False (default): the document is used as far as it could be read and the problems are returned
    /// as <see cref="OpenApiLoadResult.Warnings"/> — real-world contracts rarely validate cleanly.
    /// </summary>
    public bool Strict { get; init; }
}

/// <summary>A parsed contract plus what was noticed while reading it.</summary>
/// <param name="Document">The parsed document.</param>
/// <param name="SourceVersion">Version the file declares (<c>2.0</c>, <c>3.0.1</c>, <c>3.1.0</c>, …).</param>
/// <param name="Converted">True when an OpenAPI 3.1 document was down-converted to 3.0.</param>
/// <param name="Warnings">Reader diagnostics and conversion notes.</param>
public sealed record OpenApiLoadResult(
    OpenApiDocument Document,
    string SourceVersion,
    bool Converted,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Loads and parses OpenAPI specification files (JSON or YAML; Swagger 2.0, OpenAPI 3.0 and 3.1).
/// Use <see cref="LoadFromFile"/> or <see cref="Load"/> to get an <see cref="OpenApiDocument"/>,
/// then <see cref="GetEndpoints"/> to extract endpoint definitions.
/// </summary>
public static class OpenApiSpecLoader
{
    /// <summary>
    /// Loads an OpenAPI document and fails on anything the reader reports.
    /// </summary>
    /// <param name="filePath">Absolute or relative path to the contract file.</param>
    public static OpenApiDocument LoadFromFile(string filePath)
        => Load(filePath, new OpenApiLoadOptions { Strict = true }).Document;

    /// <summary>Loads a contract file; see <see cref="OpenApiLoadOptions.Strict"/>.</summary>
    public static OpenApiLoadResult Load(string filePath, OpenApiLoadOptions? options = null)
        => Parse(File.ReadAllText(filePath), filePath, options);

    /// <summary>Parses contract text; <paramref name="sourceName"/> is only used in messages.</summary>
    public static OpenApiLoadResult Parse(string text, string sourceName, OpenApiLoadOptions? options = null)
    {
        options ??= new OpenApiLoadOptions();

        NormalizedSpec normalized;
        try
        {
            normalized = OpenApiSpecNormalizer.Normalize(text);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to parse OpenAPI spec '{sourceName}': {ex.Message}", ex);
        }

        OpenApiDocument? document;
        OpenApiDiagnostic diagnostic;
        try
        {
            document = new OpenApiStringReader().Read(normalized.Json, out diagnostic);
        }
        catch (OpenApiUnsupportedSpecVersionException ex)
        {
            throw new InvalidOperationException(
                $"Failed to parse OpenAPI spec '{sourceName}': version '{normalized.SourceVersion}' is not supported " +
                "(supported: Swagger 2.0, OpenAPI 3.0.x and 3.1.x).", ex);
        }
        catch (OpenApiException ex)
        {
            throw new InvalidOperationException($"Failed to parse OpenAPI spec '{sourceName}': {ex.Message}", ex);
        }

        var errors = diagnostic.Errors.Select(e => string.IsNullOrEmpty(e.Pointer) ? e.Message : $"{e.Message} [{e.Pointer}]").ToList();

        if (document is null)
            throw new InvalidOperationException($"Failed to parse OpenAPI spec '{sourceName}': {string.Join(", ", errors)}");

        if (options.Strict && errors.Count > 0)
            throw new InvalidOperationException($"Failed to parse OpenAPI spec '{sourceName}': {string.Join(", ", errors)}");

        document.Paths ??= new OpenApiPaths();

        var warnings = new List<string>(normalized.Notes);
        warnings.AddRange(errors);
        return new OpenApiLoadResult(document, normalized.SourceVersion, normalized.Converted, warnings);
    }

    /// <summary>
    /// Extracts a flat list of <see cref="EndpointDefinition"/> from an OpenAPI document.
    /// Path-level parameters are merged into every operation of the path, responses that are not a
    /// single status code (<c>default</c>, <c>4XX</c>) go to <see cref="EndpointDefinition.OtherResponses"/>,
    /// and an operation that declares <c>security: []</c> does not require authentication.
    /// </summary>
    public static IReadOnlyList<EndpointDefinition> GetEndpoints(OpenApiDocument document)
    {
        var result = new List<EndpointDefinition>();
        var hasGlobalSecurity = document.SecurityRequirements?.Count > 0;

        foreach (var (path, pathItem) in document.Paths ?? new OpenApiPaths())
        {
            if (pathItem?.Operations is null)
                continue;

            foreach (var (operationType, operation) in pathItem.Operations)
            {
                if (operation is null)
                    continue;

                var method = operationType.ToString().ToUpperInvariant();
                var responses = new Dictionary<int, string?>();
                var otherResponses = new List<string>();

                foreach (var (key, response) in operation.Responses ?? new OpenApiResponses())
                {
                    if (int.TryParse(key, out var code) && code is >= 100 and <= 599)
                        responses.TryAdd(code, ResolveSchemaTypeName(PreferredContent(response?.Content)));
                    else
                        otherResponses.Add(key);
                }

                var requiresAuth = !IsAnonymous(operation) && (operation.Security?.Count > 0 || hasGlobalSecurity);

                var requestContent = operation.RequestBody?.Content;
                var operationId = operation.OperationId?.Trim();
                var derived = string.IsNullOrEmpty(operationId);

                result.Add(new EndpointDefinition(
                    path,
                    method,
                    derived ? CSharpNaming.OperationName(method, path) : operationId!,
                    operation.Tags?.FirstOrDefault()?.Name,
                    ResolveSchemaTypeName(PreferredContent(requestContent)),
                    operation.RequestBody is not null,
                    MergeParameters(pathItem.Parameters, operation.Parameters),
                    responses,
                    requiresAuth)
                {
                    OtherResponses = otherResponses,
                    OperationIdDerived = derived,
                    Deprecated = operation.Deprecated,
                    RequestContentTypes = requestContent?.Keys.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>()
                });
            }
        }

        return result;
    }

    /// <summary>
    /// JSON content when the body offers several media types, otherwise the first one.
    /// </summary>
    internal static OpenApiSchema? PreferredContent(IDictionary<string, OpenApiMediaType>? content)
    {
        if (content is null || content.Count == 0)
            return null;

        var json = content.FirstOrDefault(c => c.Key.Contains("json", StringComparison.OrdinalIgnoreCase)
                                               && !c.Key.Contains("patch", StringComparison.OrdinalIgnoreCase));
        return (json.Value ?? content.First().Value)?.Schema;
    }

    private static bool IsAnonymous(OpenApiOperation operation)
        => operation.Extensions is not null
           && operation.Extensions.TryGetValue(OpenApiSpecNormalizer.AnonymousExtension, out var marker)
           && marker is OpenApiBoolean { Value: true };

    /// <summary>Operation parameters win over path-level ones with the same name and location.</summary>
    private static List<ParameterDefinition> MergeParameters(
        IList<OpenApiParameter>? pathLevel,
        IList<OpenApiParameter>? operationLevel)
    {
        var merged = new List<ParameterDefinition>();
        var index = new Dictionary<(string Name, string In), int>();

        foreach (var parameter in (pathLevel ?? []).Concat(operationLevel ?? []))
        {
            if (parameter is null || string.IsNullOrEmpty(parameter.Name))
                continue;

            var definition = new ParameterDefinition(
                parameter.Name,
                parameter.In?.ToString()?.ToLowerInvariant() ?? "query",
                parameter.Schema?.Type ?? "string",
                parameter.Required);

            var key = (definition.Name, definition.In);
            if (index.TryGetValue(key, out var position))
                merged[position] = definition;
            else
            {
                index[key] = merged.Count;
                merged.Add(definition);
            }
        }

        return merged;
    }

    private static string? ResolveSchemaTypeName(OpenApiSchema? schema)
    {
        if (schema is null)
            return null;

        if (schema.Reference?.Id is not null)
            return schema.Reference.Id;

        if (schema.Type == "array")
        {
            var itemRef = schema.Items?.Reference?.Id;
            if (!string.IsNullOrWhiteSpace(itemRef))
                return $"List<{itemRef}>";
        }

        return null;
    }
}
