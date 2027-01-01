using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SharpYaml;
using SharpYaml.Serialization;

namespace ApiTestFramework.OpenApi.Loader;

/// <summary>Result of <see cref="OpenApiSpecNormalizer.Normalize"/>.</summary>
/// <param name="Json">The document as JSON (OpenAPI 3.0.x, or Swagger 2.0 passed through).</param>
/// <param name="SourceVersion">Version the source declared, e.g. <c>3.1.0</c>.</param>
/// <param name="Converted">True when the document was down-converted from OpenAPI 3.1.</param>
/// <param name="Notes">What the conversion changed or dropped — worth showing to a human.</param>
public sealed record NormalizedSpec(string Json, string SourceVersion, bool Converted, IReadOnlyList<string> Notes);

/// <summary>
/// Brings a contract into the shape the OpenAPI reader understands:
/// <list type="bullet">
/// <item>YAML is converted to JSON;</item>
/// <item>OpenAPI 3.1 is down-converted to 3.0 (type arrays, <c>null</c> alternatives, numeric
/// <c>exclusiveMinimum</c>, <c>const</c>, <c>examples</c>, JSON-Schema-only keywords);</item>
/// <item>operations that declare <c>security: []</c> (or an empty requirement) are marked with
/// <see cref="AnonymousExtension"/>, because the reader cannot tell "no security" from "not specified".</item>
/// </list>
/// The conversion is lossy only where 3.0 has no equivalent; every such case is reported in
/// <see cref="NormalizedSpec.Notes"/>.
/// </summary>
public static class OpenApiSpecNormalizer
{
    /// <summary>Extension put on operations that explicitly opt out of security.</summary>
    public const string AnonymousExtension = "x-atf-anonymous";

    private const string TargetVersion = "3.0.3";

    private static readonly string[] HttpMethods =
        ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    /// <summary>Objects whose keys are names chosen by the API author, not keywords.</summary>
    private static readonly HashSet<string> NameMaps = new(StringComparer.Ordinal)
    {
        "properties", "patternProperties", "$defs", "definitions", "schemas", "responses", "headers",
        "paths", "callbacks", "securitySchemes", "requestBodies", "links", "content", "encoding",
        "variables", "mapping", "parameters", "pathItems", "webhooks", "examples", "dependentSchemas"
    };

    /// <summary>Values that are payload data — never walked, never rewritten.</summary>
    private static readonly HashSet<string> DataKeywords = new(StringComparer.Ordinal)
    {
        "example", "default", "enum", "const"
    };

    /// <summary>JSON Schema 2020-12 keywords OpenAPI 3.0 does not know.</summary>
    private static readonly string[] UnsupportedKeywords =
    [
        "$schema", "$id", "$anchor", "$comment", "$dynamicRef", "$dynamicAnchor", "$vocabulary",
        "unevaluatedProperties", "unevaluatedItems", "prefixItems", "contains", "minContains", "maxContains",
        "dependentRequired", "dependentSchemas", "propertyNames", "if", "then", "else",
        "contentMediaType", "contentSchema", "patternProperties"
    ];

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Normalizes a JSON or YAML contract.</summary>
    /// <param name="text">Contract text.</param>
    /// <param name="markAnonymousOperations">Add <see cref="AnonymousExtension"/> to operations without
    /// security. Switch off when the result is written back as a contract file.</param>
    public static NormalizedSpec Normalize(string text, bool markAnonymousOperations = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("The contract is empty.");

        var root = Parse(text) as JsonObject
            ?? throw new InvalidOperationException("The contract is not a JSON/YAML object.");

        var version = (root["openapi"] ?? root["swagger"])?.ToString() ?? string.Empty;
        if (version.Length == 0)
            throw new InvalidOperationException(
                "The contract declares neither 'openapi' nor 'swagger' - is this an OpenAPI document?");

        var notes = new List<string>();
        var converted = false;

        if (version.StartsWith("3.1", StringComparison.Ordinal))
        {
            converted = true;
            root["openapi"] = TargetVersion;
            DowngradeDocument(root, notes);
        }

        if (markAnonymousOperations)
            MarkAnonymousOperations(root);

        return new NormalizedSpec(root.ToJsonString(WriteOptions), version, converted, notes);
    }

    // ------------------------------------------------------------------ parsing

    private static JsonNode? Parse(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length > 0 && trimmed[0] == '{')
        {
            try
            {
                return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"The contract is not valid JSON: {ex.Message}", ex);
            }
        }

        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            return stream.Documents.Count == 0 ? null : FromYaml(stream.Documents[0].RootNode);
        }
        catch (YamlException ex)
        {
            throw new InvalidOperationException($"The contract is not valid YAML: {ex.Message}", ex);
        }
    }

    private static JsonNode? FromYaml(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode map:
                var obj = new JsonObject();
                foreach (var (key, value) in map.Children)
                    obj[(key as YamlScalarNode)?.Value ?? key.ToString() ?? string.Empty] = FromYaml(value);
                return obj;

            case YamlSequenceNode sequence:
                var array = new JsonArray();
                foreach (var item in sequence.Children)
                    array.Add(FromYaml(item));
                return array;

            case YamlScalarNode scalar:
                return FromYamlScalar(scalar);

            default:
                return null;
        }
    }

    private static JsonNode? FromYamlScalar(YamlScalarNode scalar)
    {
        var value = scalar.Value ?? string.Empty;
        if (scalar.Style != ScalarStyle.Plain)
            return JsonValue.Create(value);

        switch (value)
        {
            case "" or "~" or "null" or "Null" or "NULL":
                return null;
            case "true" or "True" or "TRUE":
                return JsonValue.Create(true);
            case "false" or "False" or "FALSE":
                return JsonValue.Create(false);
        }

        // "007" or "1e3"-like identifiers stay strings; only plain decimal numbers become numbers.
        var looksNumeric = value.Length > 0 && (char.IsDigit(value[0]) || value[0] == '-')
                           && !(value.Length > 1 && value[0] == '0' && char.IsDigit(value[1]));
        if (looksNumeric)
        {
            if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                return JsonValue.Create(integer);
            if (decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var number))
                return JsonValue.Create(number);
        }

        return JsonValue.Create(value);
    }

    // ------------------------------------------------------------------ 3.1 -> 3.0

    private static void DowngradeDocument(JsonObject root, List<string> notes)
    {
        if (root.Remove("webhooks"))
            notes.Add("webhooks: dropped (not available in OpenAPI 3.0).");
        root.Remove("jsonSchemaDialect");

        if (root["info"] is JsonObject info)
        {
            info.Remove("summary");
            (info["license"] as JsonObject)?.Remove("identifier");
        }

        if (root["paths"] is null)
            root["paths"] = new JsonObject();

        Walk(root, "#", isNameMap: false, notes);
    }

    private static void Walk(JsonNode? node, string pointer, bool isNameMap, List<string> notes)
    {
        switch (node)
        {
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    Walk(array[i], $"{pointer}/{i}", isNameMap: false, notes);
                break;

            case JsonObject obj:
                if (!isNameMap)
                    DowngradeSchemaKeywords(obj, pointer, notes);

                foreach (var (key, child) in obj.ToList())
                {
                    if (!isNameMap && (DataKeywords.Contains(key) || key.StartsWith("x-", StringComparison.Ordinal)))
                        continue;

                    // "examples"/"parameters" are name maps only when they are objects.
                    var childIsNameMap = !isNameMap && NameMaps.Contains(key) && child is JsonObject;
                    Walk(child, $"{pointer}/{key}", childIsNameMap, notes);
                }
                break;
        }
    }

    private static void DowngradeSchemaKeywords(JsonObject obj, string pointer, List<string> notes)
    {
        // type: ["string", "null"]  ->  type: string, nullable: true
        if (obj["type"] is JsonArray types)
        {
            var names = types.Select(t => t?.ToString()).Where(t => t is not null).Cast<string>().ToList();
            var nonNull = names.Where(t => t != "null").ToList();
            if (names.Contains("null"))
                obj["nullable"] = true;

            if (nonNull.Count == 1)
            {
                obj["type"] = nonNull[0];
            }
            else
            {
                obj.Remove("type");
                if (nonNull.Count > 1)
                    notes.Add($"{pointer}: type [{string.Join(", ", nonNull)}] has no 3.0 equivalent - left untyped.");
            }
        }
        else if (obj["type"] is JsonValue single && single.ToString() == "null")
        {
            obj.Remove("type");
            obj["nullable"] = true;
        }

        // anyOf/oneOf: [ X, { type: "null" } ]  ->  X + nullable: true
        foreach (var keyword in new[] { "anyOf", "oneOf" })
        {
            if (obj[keyword] is not JsonArray alternatives)
                continue;

            var nulls = alternatives
                .Where(a => a is JsonObject o && o.Count == 1 && o["type"]?.ToString() == "null")
                .ToList();
            if (nulls.Count == 0)
                continue;

            foreach (var item in nulls)
                alternatives.Remove(item);
            obj["nullable"] = true;
            if (alternatives.Count == 0)
                obj.Remove(keyword);
        }

        // exclusiveMinimum: 5  ->  minimum: 5, exclusiveMinimum: true
        foreach (var (exclusive, inclusive) in new[] { ("exclusiveMinimum", "minimum"), ("exclusiveMaximum", "maximum") })
        {
            if (obj[exclusive] is JsonValue bound && bound.GetValueKind() == JsonValueKind.Number)
            {
                obj[inclusive] = bound.DeepClone();
                obj[exclusive] = true;
            }
        }

        // const: X  ->  enum: [X]   (plus the type the value implies, when none is given)
        if (obj.ContainsKey("const"))
        {
            var constant = obj["const"];
            obj.Remove("const");
            if (!obj.ContainsKey("enum"))
                obj["enum"] = new JsonArray(constant?.DeepClone());

            if (!obj.ContainsKey("type") && constant is JsonValue value)
            {
                var implied = value.GetValueKind() switch
                {
                    JsonValueKind.String => "string",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    JsonValueKind.Number => value.TryGetValue<long>(out _) ? "integer" : "number",
                    _ => null
                };
                if (implied is not null)
                    obj["type"] = implied;
            }
        }

        // examples: [a, b]  ->  example: a      (schema-level only; media-type examples are objects)
        if (obj["examples"] is JsonArray examples)
        {
            if (!obj.ContainsKey("example") && examples.Count > 0)
                obj["example"] = examples[0]?.DeepClone();
            obj.Remove("examples");
        }

        if (obj["contentEncoding"] is JsonValue encoding)
        {
            if (!obj.ContainsKey("format") && encoding.ToString() is "base64" or "base64url")
                obj["format"] = "byte";
            obj.Remove("contentEncoding");
        }

        if (!LooksLikeSchema(obj))
            return;

        foreach (var keyword in UnsupportedKeywords)
        {
            if (obj.Remove(keyword))
                notes.Add($"{pointer}: '{keyword}' dropped (JSON Schema keyword without a 3.0 equivalent).");
        }
    }

    /// <summary>
    /// Keyword removal only touches objects that are recognisably schemas, so an API object that
    /// happens to have a field called e.g. "contains" is left alone.
    /// </summary>
    private static bool LooksLikeSchema(JsonObject obj)
        => obj.ContainsKey("type") || obj.ContainsKey("properties") || obj.ContainsKey("items")
           || obj.ContainsKey("allOf") || obj.ContainsKey("oneOf") || obj.ContainsKey("anyOf")
           || obj.ContainsKey("$ref") || obj.ContainsKey("enum") || obj.ContainsKey("nullable")
           || obj.ContainsKey("additionalProperties") || obj.ContainsKey("format");

    // ------------------------------------------------------------------ security: []

    private static void MarkAnonymousOperations(JsonObject root)
    {
        if (root["paths"] is not JsonObject paths)
            return;

        foreach (var (_, pathItem) in paths)
        {
            if (pathItem is not JsonObject item)
                continue;

            foreach (var method in HttpMethods)
            {
                if (item[method] is not JsonObject operation || operation["security"] is not JsonArray security)
                    continue;

                // [] = no security; [ {}, { bearer: [] } ] = security is optional.
                var anonymous = security.Count == 0 || security.Any(r => r is JsonObject { Count: 0 });
                if (anonymous)
                    operation[AnonymousExtension] = true;
            }
        }
    }
}
