using System.Text;

namespace ApiTestFramework.OpenApi.Generator;

/// <summary>How a JSON property name becomes a C# property name.</summary>
public enum PropertyNaming
{
    /// <summary>
    /// What NSwag / NJsonSchema generate by default: first letter upper-cased, <c>-</c> starts a new
    /// word, underscores are kept (<c>customer_name</c> → <c>Customer_name</c>,
    /// <c>billing-address</c> → <c>BillingAddress</c>).
    /// </summary>
    NSwag,

    /// <summary>
    /// Every separator starts a new word (<c>customer_name</c> → <c>CustomerName</c>) — for
    /// hand-written DTOs with <c>[JsonPropertyName]</c> attributes.
    /// </summary>
    PascalCase
}

/// <summary>
/// Turns names found in a contract (properties, schemas, operation ids, routes) into valid C#
/// identifiers. Pure functions — the same input always yields the same name.
/// </summary>
public static class CSharpNaming
{
    /// <summary>C# property name for a JSON property.</summary>
    public static string PropertyName(string jsonName, PropertyNaming naming = PropertyNaming.NSwag)
    {
        if (string.IsNullOrEmpty(jsonName))
            return "Property";

        return naming == PropertyNaming.PascalCase
            ? ToIdentifier(jsonName)
            : Sanitize(NSwagPropertyName(jsonName));
    }

    /// <summary>
    /// C# type name for a schema: the last dot-separated segment with characters that are illegal in
    /// an identifier removed (<c>Api.Models.Order</c> → <c>Order</c>, <c>Paged[Order]</c> → <c>PagedOrder</c>).
    /// </summary>
    public static string TypeName(string schemaName)
    {
        if (string.IsNullOrEmpty(schemaName))
            return "Schema";

        var name = schemaName;
        // Generic-looking names keep everything; plain namespaced names keep the last segment.
        if (name.IndexOfAny(['[', '<', '(', '«', '`']) < 0)
        {
            var lastDot = name.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < name.Length - 1)
                name = name[(lastDot + 1)..];
        }

        return ToIdentifier(name, splitUnderscore: false);
    }

    /// <summary>
    /// A PascalCase identifier: every run of characters that cannot be part of an identifier starts a
    /// new word. Underscores are kept unless <paramref name="splitUnderscore"/> is set.
    /// </summary>
    public static string ToIdentifier(string value, bool splitUnderscore = true)
    {
        var sb = new StringBuilder(value.Length);
        var upperNext = true;

        foreach (var c in value)
        {
            var valid = char.IsLetterOrDigit(c) || (c == '_' && !splitUnderscore);
            if (!valid)
            {
                upperNext = true;
                continue;
            }

            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }

        if (sb.Length == 0)
            return "Unnamed";
        if (char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    /// <summary>
    /// Name for an operation that has no <c>operationId</c>: verb + route words, path parameters as
    /// <c>By…</c> (<c>GET /api/orders/{id}</c> → <c>GetApiOrdersById</c>).
    /// </summary>
    public static string OperationName(string method, string path)
    {
        var sb = new StringBuilder(ToIdentifier(method.ToLowerInvariant()));

        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var isParameter = segment.Contains('{');
            var word = ToIdentifier(segment.Replace("{", " ").Replace("}", " "));
            if (word == "Unnamed")
                continue;
            sb.Append(isParameter ? "By" + word : word);
        }

        return sb.ToString();
    }

    /// <summary>Makes <paramref name="name"/> unique within <paramref name="used"/> by appending a counter.</summary>
    public static string Unique(string name, ISet<string> used)
    {
        if (used.Add(name))
            return name;

        for (var i = 2; ; i++)
        {
            var candidate = $"{name}_{i}";
            if (used.Add(candidate))
                return candidate;
        }
    }

    /// <summary>The algorithm of NJsonSchema's CSharpPropertyNameGenerator.</summary>
    private static string NSwagPropertyName(string name)
    {
        name = name
            .Replace("\"", string.Empty).Replace("'", string.Empty).Replace("@", string.Empty)
            .Replace("?", string.Empty).Replace("$", string.Empty)
            .Replace("[", string.Empty).Replace("]", string.Empty)
            .Replace("(", "_").Replace(")", string.Empty)
            .Replace(".", "-").Replace("=", "-").Replace("+", "plus");

        if (name.Length == 0)
            return "Property";

        name = (char.ToUpperInvariant(name[0]) + name[1..]).Replace(" ", "_").Replace("/", "_");

        // dashes -> camel case
        var sb = new StringBuilder(name.Length);
        var upperNext = false;
        foreach (var c in name)
        {
            if (c == '-')
            {
                upperNext = true;
                continue;
            }

            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }

        name = sb.ToString();
        if (name.Length > 0 && char.IsDigit(name[0]))
            name = "_" + name;

        return name.Replace("*", "Star").Replace(":", "_").Replace("#", "_").Replace("&", "And");
    }

    /// <summary>Last line of defence: anything still illegal becomes an underscore.</summary>
    private static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');

        if (sb.Length == 0)
            return "Property";
        if (char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }
}
