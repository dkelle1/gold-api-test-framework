using System.Globalization;
using ApiTestFramework.OpenApi.Generator;
using ApiTestFramework.OpenApi.Models;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;

namespace ApiTestFramework.OpenApi.Loader;

/// <summary>Controls how schemas are turned into C#-facing definitions.</summary>
public sealed class SchemaExtractionOptions
{
    /// <summary>
    /// OpenAPI type → CLR type, keyed by <c>type</c> or <c>type:format</c> (e.g. <c>"string:uuid": "Guid"</c>,
    /// <c>"number:double": "double"</c>). Entries override the built-in mapping, which is: <c>string</c> →
    /// <c>string</c> (<c>date-time</c> → <c>DateTimeOffset</c>), <c>integer</c> → <c>int</c>
    /// (<c>int64</c> → <c>long</c>), <c>number</c> → <c>decimal</c>, <c>boolean</c> → <c>bool</c>.
    /// Must match the types of the DTO classes the builders construct.
    /// </summary>
    public IReadOnlyDictionary<string, string> TypeMappings { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>How JSON property names map to C# property names — must match the DTO classes.</summary>
    public PropertyNaming PropertyNaming { get; init; } = PropertyNaming.NSwag;
}

/// <summary>Schemas found by <see cref="SchemaExtractor.ExtractRequestSchemas"/> plus what could not be handled.</summary>
public sealed record SchemaExtractionResult(
    IReadOnlyList<SchemaDefinition> Schemas,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Extracts <see cref="SchemaDefinition"/>s from an OpenAPI document.
/// <para>
/// <see cref="GetRequestSchemas(OpenApiDocument)"/> returns only the schemas reachable from
/// request bodies (transitively, through nested objects, arrays and nullable wrappers) —
/// exactly the set the test-data builders are generated for. <c>allOf</c> compositions are
/// flattened, so a schema carries the properties of everything it is composed of.
/// </para>
/// </summary>
public static class SchemaExtractor
{
    /// <summary>
    /// Returns the transitive closure of schemas referenced by any request body
    /// in the document. Enums are included so generators can reference them.
    /// </summary>
    public static IReadOnlyList<SchemaDefinition> GetRequestSchemas(OpenApiDocument document)
        => ExtractRequestSchemas(document).Schemas;

    /// <summary>
    /// Like <see cref="GetRequestSchemas(OpenApiDocument)"/>, with configurable type mapping and
    /// naming, and with warnings for request bodies no builder can be generated for.
    /// </summary>
    public static SchemaExtractionResult ExtractRequestSchemas(
        OpenApiDocument document,
        SchemaExtractionOptions? options = null)
    {
        var context = new Context(
            document.Components?.Schemas ?? new Dictionary<string, OpenApiSchema>(),
            options ?? new SchemaExtractionOptions());

        // Roots: request body schema refs from all operations and all media types
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (path, pathItem) in document.Paths ?? new OpenApiPaths())
        {
            foreach (var (method, operation) in pathItem?.Operations ?? new Dictionary<OperationType, OpenApiOperation>())
            {
                var content = operation?.RequestBody?.Content;
                if (content is null || content.Count == 0)
                    continue;

                var rooted = false;
                foreach (var media in content.Values)
                {
                    var refId = RootReference(media?.Schema, context);
                    if (refId is null)
                        continue;

                    rooted = true;
                    if (visited.Add(refId))
                        queue.Enqueue(refId);
                }

                var body = OpenApiSpecLoader.PreferredContent(content);
                if (!rooted && body is not null && IsObjectLike(body))
                {
                    context.Warnings.Add(
                        $"{method.ToString().ToUpperInvariant()} {path}: the request body is an inline schema - " +
                        "no builder is generated. Move it to components/schemas and reference it with $ref.");
                }
            }
        }

        var result = new List<SchemaDefinition>();
        var typeNames = new Dictionary<string, string>(StringComparer.Ordinal);

        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!context.Components.TryGetValue(name, out var schema))
            {
                context.Warnings.Add($"Schema '{name}' is referenced but not defined in components/schemas.");
                continue;
            }

            var definition = ToDefinition(name, schema, context);

            if (typeNames.TryGetValue(definition.Name, out var other))
            {
                context.Warnings.Add(
                    $"Schemas '{other}' and '{name}' both map to the C# type '{definition.Name}' - '{name}' is skipped.");
                continue;
            }

            typeNames[definition.Name] = name;
            result.Add(definition);

            // Follow nested refs
            foreach (var refId in definition.Properties
                         .Select(p => p.RefSchema)
                         .Where(r => r is not null)
                         .Cast<string>())
            {
                if (visited.Add(refId))
                    queue.Enqueue(refId);
            }
        }

        return new SchemaExtractionResult(result, context.Warnings);
    }

    private sealed record Context(
        IDictionary<string, OpenApiSchema> Components,
        SchemaExtractionOptions Options)
    {
        public List<string> Warnings { get; } = new();
    }

    /// <summary>Component a request body points at: directly, through a wrapper, or as array items.</summary>
    private static string? RootReference(OpenApiSchema? schema, Context context)
    {
        if (schema is null)
            return null;

        var (resolved, refId, _) = Resolve(schema, context);
        if (refId is not null)
            return IsBuildable(resolved) ? refId : null;

        if (resolved.Type == "array" && resolved.Items is not null)
        {
            var (element, elementRef, _) = Resolve(resolved.Items, context);
            return elementRef is not null && IsBuildable(element) ? elementRef : null;
        }

        return null;
    }

    private static SchemaDefinition ToDefinition(string name, OpenApiSchema schema, Context context)
    {
        var typeName = CSharpNaming.TypeName(name);

        if (schema.Enum is { Count: > 0 })
        {
            return new SchemaDefinition(typeName, IsEnum: true, EnumValues(schema), Array.Empty<SchemaPropertyDefinition>())
            {
                SchemaName = name
            };
        }

        // Own properties plus everything composed in through allOf (base schemas first).
        var order = new List<string>();
        var collected = new Dictionary<string, (OpenApiSchema Schema, string? DeclaredIn)>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.Ordinal);
        Collect(schema, name, declaredIn: null, context, order, collected, required,
            new HashSet<OpenApiSchema>(ReferenceEqualityComparer.Instance));

        var properties = new List<SchemaPropertyDefinition>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var jsonName in order)
        {
            var (propSchema, declaredIn) = collected[jsonName];
            var property = ToProperty(jsonName, propSchema, required.Contains(jsonName), context) with
            {
                DeclaredIn = declaredIn
            };

            if (!usedNames.Add(property.Name))
            {
                context.Warnings.Add(
                    $"Schema '{name}': property '{jsonName}' maps to the C# name '{property.Name}', which is already taken - skipped.");
                continue;
            }

            properties.Add(property);
        }

        return new SchemaDefinition(typeName, IsEnum: false, Array.Empty<string>(), properties) { SchemaName = name };
    }

    private static void Collect(
        OpenApiSchema schema,
        string owner,
        string? declaredIn,
        Context context,
        List<string> order,
        Dictionary<string, (OpenApiSchema Schema, string? DeclaredIn)> collected,
        HashSet<string> required,
        HashSet<OpenApiSchema> visiting)
    {
        if (!visiting.Add(schema))
            return;

        foreach (var part in schema.AllOf ?? [])
        {
            if (part is null)
                continue;

            var partOwner = part.Reference?.Id;
            var target = partOwner is not null && context.Components.TryGetValue(partOwner, out var component)
                ? component
                : part;
            Collect(target, owner, partOwner is not null && partOwner != owner ? partOwner : declaredIn,
                context, order, collected, required, visiting);
        }

        foreach (var (jsonName, propSchema) in schema.Properties ?? new Dictionary<string, OpenApiSchema>())
        {
            if (propSchema is null)
                continue;
            if (!collected.ContainsKey(jsonName))
                order.Add(jsonName);
            collected[jsonName] = (propSchema, declaredIn);
        }

        foreach (var name in schema.Required ?? new HashSet<string>())
            required.Add(name);
    }

    private static SchemaPropertyDefinition ToProperty(
        string jsonName,
        OpenApiSchema schema,
        bool required,
        Context context)
    {
        var name = CSharpNaming.PropertyName(jsonName, context.Options.PropertyNaming);
        var (resolved, refId, nullable) = Resolve(schema, context);
        var readOnly = schema.ReadOnly || resolved.ReadOnly;

        // Array — describe the element type
        if (resolved.Type == "array" && resolved.Items is not null)
        {
            var (element, elementRefId, _) = Resolve(resolved.Items, context);
            var (elementKind, elementType, elementRef) = Describe(element, elementRefId, context);
            return new SchemaPropertyDefinition(
                name, jsonName, PropertyKind.Array, elementType, elementRef,
                elementKind, nullable, required, resolved.Format)
            {
                ReadOnly = readOnly
            };
        }

        var (kind, clrType, propertyRef) = Describe(resolved, refId, context);
        var isDictionary = kind == PropertyKind.Primitive && IsDictionary(resolved);

        return new SchemaPropertyDefinition(
            name, jsonName, kind, clrType, propertyRef,
            PropertyKind.Primitive, nullable, required, resolved.Format)
        {
            MinLength = resolved.MinLength,
            MaxLength = resolved.MaxLength,
            Minimum = Bound(resolved.Minimum, resolved.ExclusiveMinimum, +1, resolved.Type),
            Maximum = Bound(resolved.Maximum, resolved.ExclusiveMaximum, -1, resolved.Type),
            Pattern = string.IsNullOrEmpty(resolved.Pattern) ? null : resolved.Pattern,
            AllowedValues = kind == PropertyKind.Primitive && resolved.Enum is { Count: > 0 }
                ? EnumValues(resolved)
                : Array.Empty<string>(),
            ReadOnly = readOnly,
            IsDictionary = isDictionary
        };
    }

    /// <summary>For integers an exclusive bound moves by one; for other numbers it is kept as is.</summary>
    private static decimal? Bound(decimal? value, bool? exclusive, int step, string? type)
        => value is null ? null : exclusive == true && type == "integer" ? value + step : value;

    /// <summary>
    /// Kind, CLR type and (for objects and enums) the component to follow. A reference to something
    /// that is not a class in the DTO assembly — a primitive alias, a map, a union — is described by
    /// what it points at instead of by its name.
    /// </summary>
    private static (PropertyKind Kind, string ClrType, string? RefSchema) Describe(
        OpenApiSchema schema,
        string? refId,
        Context context)
    {
        if (refId is not null)
        {
            if (schema.Enum is { Count: > 0 })
                return (PropertyKind.Enum, CSharpNaming.TypeName(refId), refId);

            if (IsDictionary(schema))
                return (PropertyKind.Primitive, DictionaryType(schema, context), null);

            if (IsUnion(schema))
                return (PropertyKind.Primitive, CSharpNaming.TypeName(refId), null);

            if (IsObjectLike(schema))
                return (PropertyKind.Object, CSharpNaming.TypeName(refId), refId);

            // alias of a primitive (e.g. a named "Money" string) — the DTO property has the primitive type
            return (PropertyKind.Primitive, MapPrimitive(schema, context), null);
        }

        if (IsDictionary(schema))
            return (PropertyKind.Primitive, DictionaryType(schema, context), null);

        return (PropertyKind.Primitive, MapPrimitive(schema, context), null);
    }

    /// <summary>
    /// Resolves $ref and the "single reference in oneOf/allOf/anyOf" wrapper that generators emit
    /// for nullable or annotated complex properties.
    /// </summary>
    private static (OpenApiSchema Schema, string? RefId, bool Nullable) Resolve(OpenApiSchema schema, Context context)
    {
        var nullable = schema.Nullable;

        if (schema.Reference?.Id is { } directRef && context.Components.TryGetValue(directRef, out var direct))
            return (direct, directRef, nullable);

        if (string.IsNullOrEmpty(schema.Type) && (schema.Properties is null || schema.Properties.Count == 0))
        {
            var members = (schema.OneOf ?? []).Concat(schema.AllOf ?? []).Concat(schema.AnyOf ?? [])
                .Where(s => s is not null)
                .ToList();

            if (members.Count == 1 && members[0].Reference?.Id is { } wrappedRef
                                   && context.Components.TryGetValue(wrappedRef, out var target))
            {
                return (target, wrappedRef, nullable || members[0].Nullable);
            }
        }

        return (schema, null, nullable);
    }

    /// <summary>An object schema a DTO class (and therefore a builder) exists for.</summary>
    private static bool IsBuildable(OpenApiSchema schema)
        => schema.Enum is not { Count: > 0 } && IsObjectLike(schema) && !IsUnion(schema) && !IsDictionary(schema);

    private static bool IsObjectLike(OpenApiSchema schema)
        => schema.Type == "object"
           || schema.Properties is { Count: > 0 }
           || schema.AllOf is { Count: > 0 }
           || (string.IsNullOrEmpty(schema.Type) && (schema.OneOf is { Count: > 0 } || schema.AnyOf is { Count: > 0 }));

    /// <summary>A choice between several schemas with nothing of its own — no single class to construct.</summary>
    private static bool IsUnion(OpenApiSchema schema)
        => (schema.OneOf is { Count: > 1 } || schema.AnyOf is { Count: > 1 })
           && (schema.Properties is null || schema.Properties.Count == 0)
           && (schema.AllOf is null || schema.AllOf.Count == 0);

    private static bool IsDictionary(OpenApiSchema schema)
        => schema.AdditionalProperties is not null
           && (schema.Properties is null || schema.Properties.Count == 0)
           && (schema.AllOf is null || schema.AllOf.Count == 0);

    private static string DictionaryType(OpenApiSchema schema, Context context)
    {
        var (value, valueRef, _) = Resolve(schema.AdditionalProperties, context);
        var (_, valueType, _) = Describe(value, valueRef, context);
        return $"Dictionary<string, {valueType}>";
    }

    private static string MapPrimitive(OpenApiSchema schema, Context context)
    {
        var mappings = context.Options.TypeMappings;
        var type = schema.Type ?? string.Empty;
        var format = schema.Format ?? string.Empty;

        // 1. configured "type:format"  2. built-in formats  3. configured "type"  4. built-in types
        if (format.Length > 0 && mappings.TryGetValue($"{type}:{format}", out var byFormat))
            return byFormat;

        switch (type, format)
        {
            case ("string", "date-time"): return "DateTimeOffset";
            case ("integer", "int64"): return "long";
        }

        if (type.Length > 0 && mappings.TryGetValue(type, out var byType))
            return byType;

        return type switch
        {
            "string" => "string",
            "integer" => "int",
            "number" => "decimal",
            "boolean" => "bool",
            _ => "object"
        };
    }

    private static IReadOnlyList<string> EnumValues(OpenApiSchema schema)
        => schema.Enum
            .Select(v => v switch
            {
                OpenApiString s => s.Value,
                OpenApiInteger i => i.Value.ToString(CultureInfo.InvariantCulture),
                OpenApiLong l => l.Value.ToString(CultureInfo.InvariantCulture),
                OpenApiDouble d => d.Value.ToString(CultureInfo.InvariantCulture),
                OpenApiFloat f => f.Value.ToString(CultureInfo.InvariantCulture),
                OpenApiBoolean b => b.Value ? "true" : "false",
                OpenApiNull => "null",
                _ => v?.ToString() ?? string.Empty
            })
            .ToList();
}
