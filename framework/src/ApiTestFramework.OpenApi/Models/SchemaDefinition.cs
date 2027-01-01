namespace ApiTestFramework.OpenApi.Models;

/// <summary>
/// Kind of a schema property, used by the builder scaffolder to decide
/// how to generate defaults and With/Add methods.
/// </summary>
public enum PropertyKind
{
    Primitive,
    Enum,
    Object,
    Array
}

/// <summary>
/// A single property of an object schema, resolved against components/schemas.
/// For <see cref="PropertyKind.Array"/> properties, <see cref="ClrType"/> and
/// <see cref="RefSchema"/> describe the element type.
/// </summary>
public record SchemaPropertyDefinition(
    string Name,
    string JsonName,
    PropertyKind Kind,
    string ClrType,
    string? RefSchema,
    PropertyKind ElementKind,
    bool Nullable,
    bool Required,
    string? Format)
{
    /// <summary><c>minLength</c> of a string property.</summary>
    public int? MinLength { get; init; }

    /// <summary><c>maxLength</c> of a string property.</summary>
    public int? MaxLength { get; init; }

    /// <summary><c>minimum</c> of a numeric property.</summary>
    public decimal? Minimum { get; init; }

    /// <summary><c>maximum</c> of a numeric property.</summary>
    public decimal? Maximum { get; init; }

    /// <summary><c>pattern</c> of a string property (not evaluated — reported next to the default).</summary>
    public string? Pattern { get; init; }

    /// <summary>Values of an inline <c>enum</c> (a named enum schema is <see cref="PropertyKind.Enum"/> instead).</summary>
    public IReadOnlyList<string> AllowedValues { get; init; } = Array.Empty<string>();

    /// <summary><c>readOnly</c>: the server sets the value, a request should not.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>True for <c>additionalProperties</c> maps; <see cref="ClrType"/> is then a dictionary type.</summary>
    public bool IsDictionary { get; init; }

    /// <summary>Schema the property was inherited from through <c>allOf</c>, when not declared by the schema itself.</summary>
    public string? DeclaredIn { get; init; }
}

/// <summary>
/// A named schema from an OpenAPI document (object or enum),
/// flattened into a form the code generators can consume.
/// <see cref="Name"/> is a valid C# type name.
/// </summary>
public record SchemaDefinition(
    string Name,
    bool IsEnum,
    IReadOnlyList<string> EnumValues,
    IReadOnlyList<SchemaPropertyDefinition> Properties)
{
    private readonly string? _schemaName;

    /// <summary>Name of the schema in the contract (<c>components/schemas</c> key); differs from
    /// <see cref="Name"/> when that key is not a valid C# identifier.</summary>
    public string SchemaName
    {
        get => _schemaName ?? Name;
        init => _schemaName = value;
    }
}
