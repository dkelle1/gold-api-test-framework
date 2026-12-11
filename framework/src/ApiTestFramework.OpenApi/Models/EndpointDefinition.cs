namespace ApiTestFramework.OpenApi.Models;

/// <summary>
/// Represents a parsed API endpoint from an OpenAPI specification.
/// Used as input to TestCaseScaffolder to generate test case definitions.
/// </summary>
public record EndpointDefinition(
    string Path,
    string Method,
    string OperationId,
    string? Tag,
    string? RequestBodySchema,
    bool HasRequestBody,
    IReadOnlyList<ParameterDefinition> Parameters,
    IReadOnlyDictionary<int, string?> Responses,
    bool RequiresAuth)
{
    /// <summary>
    /// Documented responses that are not a single status code — <c>default</c>, <c>4XX</c>, <c>5XX</c>.
    /// They describe a class of answers, so no test case is scaffolded for them.
    /// </summary>
    public IReadOnlyList<string> OtherResponses { get; init; } = Array.Empty<string>();

    /// <summary>True when the contract has no <c>operationId</c> and <see cref="OperationId"/> was derived from the route.</summary>
    public bool OperationIdDerived { get; init; }

    /// <summary>True when the contract marks the operation as deprecated.</summary>
    public bool Deprecated { get; init; }

    /// <summary>Media types the request body accepts, in contract order.</summary>
    public IReadOnlyList<string> RequestContentTypes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Represents a single parameter of an endpoint (path, query, or header).
/// </summary>
public record ParameterDefinition(
    string Name,
    string In,
    string Type,
    bool Required);
