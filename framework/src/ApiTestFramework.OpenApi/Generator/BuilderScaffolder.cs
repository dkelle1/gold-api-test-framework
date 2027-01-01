using ApiTestFramework.OpenApi.Models;
using System.Globalization;
using System.Text;

namespace ApiTestFramework.OpenApi.Generator;

/// <summary>
/// A product-specific default for generated builders: "a property that looks like this gets that
/// value". All conditions that are set must hold; names are compared case-insensitively against the
/// JSON property name. Rules are evaluated in order, before the built-in heuristics.
/// </summary>
public sealed class DefaultValueRule
{
    /// <summary>CLR type of the property (<c>string</c>, <c>int</c>, <c>decimal</c>, …). Omit for any type.</summary>
    public string? Type { get; set; }

    /// <summary>OpenAPI <c>format</c> of the property (<c>uuid</c>, <c>date</c>, …).</summary>
    public string? Format { get; set; }

    /// <summary>Exact JSON property name.</summary>
    public string? Name { get; set; }

    /// <summary>Substring of the JSON property name.</summary>
    public string? NameContains { get; set; }

    /// <summary>Suffix of the JSON property name.</summary>
    public string? NameEndsWith { get; set; }

    /// <summary>Exact schema name.</summary>
    public string? Schema { get; set; }

    /// <summary>Substring of the schema name.</summary>
    public string? SchemaContains { get; set; }

    /// <summary>
    /// C# expression assigned in <c>ApplyDefaults()</c>; <c>Faker</c> (Bogus) is in scope.
    /// Null or empty means "no safe default — the test must provide the value".
    /// </summary>
    public string? Expression { get; set; }

    internal bool Matches(SchemaDefinition schema, SchemaPropertyDefinition property)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;

        return (Type is null || string.Equals(Type, property.ClrType, StringComparison.Ordinal))
               && (Format is null || string.Equals(Format, property.Format, ignoreCase))
               && (Name is null || string.Equals(Name, property.JsonName, ignoreCase))
               && (NameContains is null || property.JsonName.Contains(NameContains, ignoreCase))
               && (NameEndsWith is null || property.JsonName.EndsWith(NameEndsWith, ignoreCase))
               && (Schema is null || string.Equals(Schema, schema.SchemaName, ignoreCase)
                                  || string.Equals(Schema, schema.Name, ignoreCase))
               && (SchemaContains is null || schema.SchemaName.Contains(SchemaContains, ignoreCase));
    }
}

/// <summary>Settings of <see cref="BuilderScaffolder"/>.</summary>
public sealed class BuilderOptions
{
    /// <summary>How to regenerate the file, shown in the header (e.g. the script or command your project uses).</summary>
    public string RegenerateHint { get; init; } = "ApiTestFramework.Generator.Cli";

    /// <summary>Product-specific defaults, evaluated before the built-in heuristics (first match wins).</summary>
    public IReadOnlyList<DefaultValueRule> DefaultRules { get; init; } = Array.Empty<DefaultValueRule>();
}

/// <summary>
/// Generates fluent test-data builder classes (C#) from OpenAPI request schemas.
/// <para>
/// Each object schema becomes a <c>partial</c> builder class with:
/// Bogus-based defaults (contract constraints, then name/type heuristics), <c>WithX(value)</c> setters,
/// nested-builder overloads <c>WithX(Action&lt;XBuilder&gt;)</c> for object
/// properties, and <c>AddX / ClearX</c> methods for collections.
/// Hand-written customizations live in separate partial files and hook in via
/// <c>OnDefaultsApplied()</c> / <c>OnBeforeBuild(instance)</c> — they survive
/// regeneration.
/// </para>
/// </summary>
public static class BuilderScaffolder
{
    /// <summary>
    /// Generates one builder file per object schema.
    /// Returns a map of file name (e.g. <c>CreateOrderRequestBuilder.g.cs</c>) to file content.
    /// </summary>
    /// <param name="schemas">Request schemas (see SchemaExtractor.GetRequestSchemas).</param>
    /// <param name="dtoNamespace">Namespace of the DTO classes, e.g. MyProduct.Clients.OrderService.</param>
    /// <param name="builderNamespace">Namespace for the generated builders.</param>
    /// <param name="sourceName">Name of the swagger source, used in the file header.</param>
    /// <param name="regenerateHint">How to regenerate the file, shown in the header
    /// (e.g. the script or command your project uses).</param>
    public static IReadOnlyDictionary<string, string> GenerateBuilders(
        IReadOnlyList<SchemaDefinition> schemas,
        string dtoNamespace,
        string builderNamespace,
        string sourceName,
        string regenerateHint = "ApiTestFramework.Generator.Cli")
        => GenerateBuilders(schemas, dtoNamespace, builderNamespace, sourceName,
            new BuilderOptions { RegenerateHint = regenerateHint });

    /// <summary>
    /// Generates one builder file per object schema, with product-specific default rules.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GenerateBuilders(
        IReadOnlyList<SchemaDefinition> schemas,
        string dtoNamespace,
        string builderNamespace,
        string sourceName,
        BuilderOptions options)
    {
        var result = new Dictionary<string, string>();
        var objects = schemas.Where(s => !s.IsEnum).ToList();
        var recursive = FindRecursiveProperties(objects);

        foreach (var schema in objects)
        {
            result[$"{schema.Name}Builder.g.cs"] =
                GenerateBuilder(schema, dtoNamespace, builderNamespace, sourceName, options, recursive);
        }

        return result;
    }

    /// <summary>
    /// Object properties whose default would construct the owning schema again
    /// (<c>Category.parent → Category</c>, or a longer loop) — following them would never terminate.
    /// </summary>
    private static HashSet<(string Schema, string Property)> FindRecursiveProperties(IReadOnlyList<SchemaDefinition> schemas)
    {
        var bySchemaName = schemas.ToDictionary(s => s.SchemaName, StringComparer.Ordinal);
        var result = new HashSet<(string, string)>();

        foreach (var schema in schemas)
        {
            foreach (var property in schema.Properties.Where(HasNestedDefault))
            {
                if (Reaches(property.RefSchema!, schema.SchemaName, bySchemaName, new HashSet<string>(StringComparer.Ordinal)))
                    result.Add((schema.SchemaName, property.Name));
            }
        }

        return result;
    }

    private static bool HasNestedDefault(SchemaPropertyDefinition property)
        => property.Kind == PropertyKind.Object && property.RefSchema is not null
           && !(property.Nullable && !property.Required) && !property.ReadOnly;

    private static bool Reaches(
        string from,
        string target,
        IReadOnlyDictionary<string, SchemaDefinition> schemas,
        HashSet<string> visited)
    {
        if (from == target)
            return true;
        if (!visited.Add(from) || !schemas.TryGetValue(from, out var schema))
            return false;

        return schema.Properties
            .Where(HasNestedDefault)
            .Any(p => Reaches(p.RefSchema!, target, schemas, visited));
    }

    private static string GenerateBuilder(
        SchemaDefinition schema,
        string dtoNamespace,
        string builderNamespace,
        string sourceName,
        BuilderOptions options,
        HashSet<(string Schema, string Property)> recursive)
    {
        var type = schema.Name;
        var builder = $"{type}Builder";
        var sb = new StringBuilder();
        var defaults = schema.Properties.ToDictionary(p => p.Name, p => GetDefault(schema, p, options, recursive));

        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("//     Generated by ApiTestFramework.Generator.Cli — do not edit by hand.");
        sb.AppendLine($"//     Source: {sourceName} (schema: {schema.SchemaName})");
        sb.AppendLine($"//     Regenerate: {options.RegenerateHint}");
        sb.AppendLine($"//     Custom logic belongs in a hand-written partial class {builder} (separate file).");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Bogus;");
        sb.AppendLine($"using {dtoNamespace};");
        sb.AppendLine();
        sb.AppendLine($"namespace {builderNamespace};");
        sb.AppendLine();
        sb.AppendLine($"/// <summary>Fluent test-data builder for <see cref=\"{type}\"/>.</summary>");
        sb.AppendLine($"public partial class {builder}");
        sb.AppendLine("{");
        sb.AppendLine("    private static readonly Faker Faker = new();");
        sb.AppendLine($"    private readonly {type} _instance = new();");
        sb.AppendLine();
        sb.AppendLine($"    public {builder}()");
        sb.AppendLine("    {");
        sb.AppendLine("        ApplyDefaults();");
        sb.AppendLine("        OnDefaultsApplied();");
        sb.AppendLine("    }");
        sb.AppendLine();

        AppendApplyDefaults(sb, schema, defaults);

        if (schema.Properties.Any(p => !(p.Nullable && !p.Required) && defaults[p.Name].UsesFit))
        {
            sb.AppendLine("    /// <summary>Makes a generated text respect the contract's minLength / maxLength.</summary>");
            sb.AppendLine("    private static string Fit(string value, int minLength, int maxLength)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (value.Length < minLength) value += Faker.Random.AlphaNumeric(minLength - value.Length);");
            sb.AppendLine("        return value.Length > maxLength ? value[..maxLength] : value;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        sb.AppendLine("    // Partial hooks — implement in a non-generated partial file to customize;");
        sb.AppendLine("    // customizations survive regeneration.");
        sb.AppendLine("    partial void OnDefaultsApplied();");
        sb.AppendLine($"    partial void OnBeforeBuild({type} instance);");
        sb.AppendLine();
        sb.AppendLine($"    public {type} Build()");
        sb.AppendLine("    {");
        sb.AppendLine("        OnBeforeBuild(_instance);");
        sb.AppendLine("        return _instance;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Escape hatch for edge cases the fluent API does not cover (e.g. explicit nulls).</summary>");
        sb.AppendLine($"    public {builder} With(Action<{type}> mutate)");
        sb.AppendLine("    {");
        sb.AppendLine("        mutate(_instance);");
        sb.AppendLine("        return this;");
        sb.AppendLine("    }");

        foreach (var prop in schema.Properties)
        {
            sb.AppendLine();
            AppendPropertyMethods(sb, builder, prop);
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendApplyDefaults(
        StringBuilder sb,
        SchemaDefinition schema,
        IReadOnlyDictionary<string, DefaultValue> defaults)
    {
        sb.AppendLine("    private void ApplyDefaults()");
        sb.AppendLine("    {");

        var any = false;
        foreach (var prop in schema.Properties)
        {
            // Optional (nullable, not required) properties stay null by default.
            if (prop.Nullable && !prop.Required) continue;

            var value = defaults[prop.Name];
            if (value.Expression is null)
            {
                var hint = value.Reason is not null
                    ? $"        // {prop.Name}: {value.Reason} — provide via With{prop.Name}(...)"
                    : prop.Kind == PropertyKind.Array
                        ? $"        // {prop.Name}: starts empty — add entries via Add{Singular(prop.Name)}(...)"
                        : $"        // {prop.Name}: no safe default — provide via With{prop.Name}(...)";
                sb.AppendLine(hint);
                continue;
            }

            if (value.Note is not null)
                sb.AppendLine($"        // {prop.Name}: {value.Note}");
            sb.AppendLine($"        _instance.{prop.Name} = {value.Expression};");
            any = true;
        }

        if (!any && schema.Properties.Count == 0)
            sb.AppendLine("        // schema has no properties");

        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void AppendPropertyMethods(StringBuilder sb, string builder, SchemaPropertyDefinition prop)
    {
        switch (prop.Kind)
        {
            case PropertyKind.Array:
                AppendArrayMethods(sb, builder, prop);
                break;

            case PropertyKind.Object:
                sb.AppendLine($"    public {builder} With{prop.Name}({prop.ClrType} value)");
                sb.AppendLine("    {");
                sb.AppendLine($"        _instance.{prop.Name} = value;");
                sb.AppendLine("        return this;");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    /// <summary>Configures {prop.Name} through its own builder (nested DTO).</summary>");
                sb.AppendLine($"    public {builder} With{prop.Name}(Action<{prop.ClrType}Builder> configure)");
                sb.AppendLine("    {");
                sb.AppendLine($"        var nested = new {prop.ClrType}Builder();");
                sb.AppendLine("        configure(nested);");
                sb.AppendLine($"        _instance.{prop.Name} = nested.Build();");
                sb.AppendLine("        return this;");
                sb.AppendLine("    }");
                break;

            default:
                sb.AppendLine($"    public {builder} With{prop.Name}({prop.ClrType} value)");
                sb.AppendLine("    {");
                sb.AppendLine($"        _instance.{prop.Name} = value;");
                sb.AppendLine("        return this;");
                sb.AppendLine("    }");
                break;
        }
    }

    private static void AppendArrayMethods(StringBuilder sb, string builder, SchemaPropertyDefinition prop)
    {
        var element = prop.ClrType;
        var singular = Singular(prop.Name);

        sb.AppendLine($"    public {builder} With{prop.Name}(List<{element}> value)");
        sb.AppendLine("    {");
        sb.AppendLine($"        _instance.{prop.Name} = value;");
        sb.AppendLine("        return this;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public {builder} Add{singular}({element} value)");
        sb.AppendLine("    {");
        sb.AppendLine($"        (_instance.{prop.Name} ??= new List<{element}>()).Add(value);");
        sb.AppendLine("        return this;");
        sb.AppendLine("    }");

        if (prop.ElementKind == PropertyKind.Object)
        {
            sb.AppendLine();
            sb.AppendLine($"    /// <summary>Adds a {element} configured through its own builder (nested DTO in a collection).</summary>");
            sb.AppendLine($"    public {builder} Add{singular}(Action<{element}Builder> configure)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var nested = new {element}Builder();");
            sb.AppendLine("        configure(nested);");
            sb.AppendLine($"        (_instance.{prop.Name} ??= new List<{element}>()).Add(nested.Build());");
            sb.AppendLine("        return this;");
            sb.AppendLine("    }");
        }

        sb.AppendLine();
        sb.AppendLine($"    public {builder} Clear{prop.Name}()");
        sb.AppendLine("    {");
        sb.AppendLine($"        _instance.{prop.Name}?.Clear();");
        sb.AppendLine("        return this;");
        sb.AppendLine("    }");
    }

    /// <summary>
    /// Default of one property: the expression, or why there is none.
    /// </summary>
    /// <param name="Expression">C# expression, or null when the test has to provide the value.</param>
    /// <param name="Reason">Why there is no default, when that is worth more than "no safe default".</param>
    /// <param name="Note">Comment printed above the assignment (e.g. a pattern the value may not satisfy).</param>
    /// <param name="UsesFit">The expression calls the generated <c>Fit</c> helper.</param>
    private readonly record struct DefaultValue(string? Expression, string? Reason = null, string? Note = null, bool UsesFit = false);

    /// <summary>
    /// Default for a property, in this order: product rules (<see cref="BuilderOptions.DefaultRules"/>),
    /// contract constraints (inline enum, format, min/max), name heuristics, type fallback.
    /// Returns no expression when there is no safe default (ids, collections, recursive references).
    /// </summary>
    private static DefaultValue GetDefault(
        SchemaDefinition schema,
        SchemaPropertyDefinition prop,
        BuilderOptions options,
        HashSet<(string Schema, string Property)> recursive)
    {
        if (prop.ReadOnly)
            return new DefaultValue(null, Reason: "read-only in the contract, set by the server");

        switch (prop.Kind)
        {
            case PropertyKind.Enum:
                return new DefaultValue($"Faker.PickRandom<{prop.ClrType}>()");

            case PropertyKind.Object:
                return recursive.Contains((schema.SchemaName, prop.Name))
                    ? new DefaultValue(null, Reason: $"recursive reference back to {schema.Name}")
                    : new DefaultValue($"new {prop.ClrType}Builder().Build()");

            case PropertyKind.Array:
                // Collections start empty — element defaults (e.g. ids of other entities)
                // cannot be guessed; tests add entries explicitly.
                return new DefaultValue(null);
        }

        var rule = options.DefaultRules.FirstOrDefault(r => r.Matches(schema, prop));
        if (rule is not null)
            return new DefaultValue(string.IsNullOrWhiteSpace(rule.Expression) ? null : rule.Expression);

        if (prop.IsDictionary)
            return new DefaultValue(null);

        if (prop.AllowedValues.Count > 0)
        {
            var literals = prop.AllowedValues.Select(v => Literal(v, prop.ClrType)).ToList();
            if (literals.All(l => l is not null))
                return new DefaultValue($"Faker.PickRandom(new[] {{ {string.Join(", ", literals)} }})");
        }

        var name = prop.JsonName.ToLowerInvariant();
        var isId = name.EndsWith("id");
        var format = prop.Format?.ToLowerInvariant();

        switch (prop.ClrType)
        {
            case "string":
                return StringDefault(prop, name, format, isId);

            case "int":
                if (isId) return new DefaultValue(null); // ids must come from the test
                return name.Contains("quantity")
                    ? new DefaultValue(IntRange(prop, 1, 5, "Int"))
                    : new DefaultValue(IntRange(prop, 1, 100, "Int"));

            case "long":
                return new DefaultValue(IntRange(prop, 1, 100, "Long"));

            case "decimal":
                return new DefaultValue($"Math.Round(Faker.Random.Decimal({Number(prop.Minimum ?? 1, "m")}, {Number(prop.Maximum ?? Math.Max(999, (prop.Minimum ?? 1) + 998), "m")}), 2)");

            case "double":
                return new DefaultValue($"Math.Round(Faker.Random.Double({Number(prop.Minimum ?? 1)}, {Number(prop.Maximum ?? Math.Max(999, (prop.Minimum ?? 1) + 998))}), 2)");

            case "float":
                return new DefaultValue($"(float)Math.Round(Faker.Random.Double({Number(prop.Minimum ?? 1)}, {Number(prop.Maximum ?? Math.Max(999, (prop.Minimum ?? 1) + 998))}), 2)");

            case "bool":
                return new DefaultValue("true");

            case "DateTimeOffset":
                return new DefaultValue("DateTimeOffset.UtcNow");

            case "DateTime":
                return new DefaultValue("DateTime.UtcNow");

            case "DateOnly":
                return new DefaultValue("DateOnly.FromDateTime(DateTime.UtcNow)");

            case "Guid":
                return isId ? new DefaultValue(null) : new DefaultValue("Guid.NewGuid()");

            case "Uri":
                return new DefaultValue("new Uri(Faker.Internet.Url())");

            case "byte[]":
                return new DefaultValue("Faker.Random.Bytes(16)");

            default:
                return new DefaultValue(null);
        }
    }

    private static DefaultValue StringDefault(SchemaPropertyDefinition prop, string name, string? format, bool isId)
    {
        // Formats first: the value has to parse on the server.
        switch (format)
        {
            case "uuid" or "guid":
                // a random id of another entity never exists — ids must come from the test
                return isId ? new DefaultValue(null) : new DefaultValue("Guid.NewGuid().ToString()");
            case "date":
                return new DefaultValue("DateTime.UtcNow.ToString(\"yyyy-MM-dd\")");
            case "date-time":
                return new DefaultValue("DateTime.UtcNow.ToString(\"O\")");
            case "email":
                return new DefaultValue("Faker.Internet.Email()");
            case "uri" or "url":
                return new DefaultValue("Faker.Internet.Url()");
            case "hostname":
                return new DefaultValue("Faker.Internet.DomainName()");
            case "ipv4":
                return new DefaultValue("Faker.Internet.Ip()");
            case "ipv6":
                return new DefaultValue("Faker.Internet.Ipv6()");
            case "byte":
                return new DefaultValue("Convert.ToBase64String(Faker.Random.Bytes(16))");
            case "decimal" or "number" or "double" or "float" or "money":
                // a number transported as text
                return new DefaultValue("Faker.Random.Decimal(1, 999).ToString(\"0.00\", System.Globalization.CultureInfo.InvariantCulture)");
        }

        // (expression, free text) — free text can be cut or padded to minLength / maxLength
        (string Expression, bool FreeText) choice = name switch
        {
            _ when name.Contains("email") => ("Faker.Internet.Email()", false),
            _ when name.Contains("password") => ("\"TestPass123!\"", false),
            _ when name.Contains("username") => ("Faker.Internet.UserName() + Faker.Random.Number(1000, 9999)", false),
            _ when name.Contains("firstname") || name.Contains("first_name") => ("Faker.Name.FirstName()", true),
            _ when name.Contains("lastname") || name.Contains("last_name") || name.Contains("surname") => ("Faker.Name.LastName()", true),
            _ when name.EndsWith("name") => ("Faker.Name.FullName()", true),
            _ when name.Contains("description") => ("Faker.Lorem.Sentence()", true),
            _ when name.Contains("street") => ("Faker.Address.StreetAddress()", true),
            _ when name.Contains("city") => ("Faker.Address.City()", true),
            _ when name.Contains("postal") || name.Contains("zip") => ("Faker.Address.ZipCode()", false),
            _ when name.Contains("country") => ("Faker.Address.Country()", true),
            _ when name.Contains("currency") => ("Faker.Finance.Currency().Code", false),
            _ when name.Contains("note") => ("Faker.Lorem.Sentence()", true),
            _ when name.Contains("phone") => ("Faker.Phone.PhoneNumber()", false),
            _ when name.EndsWith("url") || name.EndsWith("uri") => ("Faker.Internet.Url()", false),
            _ => ("Faker.Lorem.Word()", true)
        };

        var note = prop.Pattern is null
            ? null
            : $"the contract requires the pattern {prop.Pattern.Replace("\r", " ").Replace("\n", " ")} — adjust the default in OnDefaultsApplied() if it does not match";

        var constrained = prop.MinLength is > 0 || prop.MaxLength is not null;
        if (!constrained || !choice.FreeText)
            return new DefaultValue(choice.Expression, Note: note);

        var min = prop.MinLength ?? 0;
        var max = prop.MaxLength ?? int.MaxValue;
        if (max < min) max = min;

        return new DefaultValue(
            $"Fit({choice.Expression}, {min.ToString(CultureInfo.InvariantCulture)}, {(max == int.MaxValue ? "int.MaxValue" : max.ToString(CultureInfo.InvariantCulture))})",
            Note: note,
            UsesFit: true);
    }

    /// <summary><c>Faker.Random.Int(lo, hi)</c> with the heuristic range moved inside the contract's minimum / maximum.</summary>
    private static string IntRange(SchemaPropertyDefinition prop, long defaultLow, long defaultHigh, string method)
    {
        var (floor, ceiling) = method == "Int" ? ((long)int.MinValue, (long)int.MaxValue) : (long.MinValue, long.MaxValue);
        var low = prop.Minimum is { } minimum ? Clamp(Math.Ceiling(minimum), floor, ceiling) : defaultLow;
        var high = prop.Maximum is { } maximum ? Clamp(Math.Floor(maximum), floor, ceiling) : defaultHigh;

        if (prop.Minimum is not null && prop.Maximum is null && high < low)
            high = low > ceiling - (defaultHigh - defaultLow) ? ceiling : low + (defaultHigh - defaultLow);
        if (prop.Maximum is not null && prop.Minimum is null && low > high)
            low = high;
        if (high < low)
            high = low;

        return $"Faker.Random.{method}({low.ToString(CultureInfo.InvariantCulture)}, {high.ToString(CultureInfo.InvariantCulture)})";
    }

    private static long Clamp(decimal value, long floor, long ceiling)
        => value <= floor ? floor : value >= ceiling ? ceiling : (long)value;

    /// <summary>Numeric literal; fractions get <paramref name="suffix"/> (a bare 0.5 is a double in C#).</summary>
    private static string Number(decimal value, string suffix = "")
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return text.Contains('.') ? text + suffix : text;
    }

    /// <summary>C# literal for an inline enum value, or null when the type has no simple literal.</summary>
    private static string? Literal(string value, string clrType) => clrType switch
    {
        "string" => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        "int" or "long" when long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) => value,
        "decimal" when decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) => value + "m",
        "double" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) => value + "d",
        _ => null
    };

    private static string Singular(string name)
    {
        if (name.EndsWith("ies", StringComparison.Ordinal))
            return name[..^3] + "y";
        if (name.EndsWith("s", StringComparison.Ordinal) && name.Length > 1)
            return name[..^1];
        return name + "Entry";
    }
}
