using System.Text.Json;
using System.Text.Json.Serialization;
using ApiTestFramework.Core.Configuration;

namespace ApiTestFramework.Core.Client;

/// <summary>
/// The JSON options shared by every <see cref="ApiClient"/> (request and response bodies),
/// <see cref="RequestBuilder"/> and the Allure attachments. Built from the <c>Serialization</c>
/// configuration section; adjust in the global setup when a product needs more:
/// <code>
/// ApiJson.Configure(o => o.Converters.Add(new MyMoneyConverter()));
/// </code>
/// A single service that serializes differently gets its own options via
/// <see cref="ApiClientOptions.JsonOptions"/>.
/// </summary>
public static class ApiJson
{
    private static readonly object Lock = new();
    private static JsonSerializerOptions? _options;

    public static JsonSerializerOptions Options
    {
        get
        {
            lock (Lock)
            {
                return _options ??= Create(ConfigurationProvider.Current.Serialization);
            }
        }
        set
        {
            lock (Lock) { _options = value; }
        }
    }

    /// <summary>Applies <paramref name="configure"/> to a copy of the current options and makes it the default.</summary>
    public static void Configure(Action<JsonSerializerOptions> configure)
    {
        lock (Lock)
        {
            var options = new JsonSerializerOptions(Options);
            configure(options);
            _options = options;
        }
    }

    /// <summary>Back to the options described by configuration.</summary>
    public static void Reset()
    {
        lock (Lock) { _options = null; }
    }

    /// <summary>Web defaults (camelCase, case-insensitive reading) adjusted by <paramref name="config"/>.</summary>
    public static JsonSerializerOptions Create(SerializationConfig config)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = config.NamingPolicy.Replace("_", "").Replace("-", "").ToLowerInvariant() switch
            {
                "" or "camelcase" => JsonNamingPolicy.CamelCase,
                "snakecase" => JsonNamingPolicy.SnakeCaseLower,
                "kebabcase" => JsonNamingPolicy.KebabCaseLower,
                "none" or "pascalcase" => null,
                _ => throw new InvalidOperationException(
                    $"Unknown Serialization:NamingPolicy '{config.NamingPolicy}'. Supported: CamelCase, SnakeCase, KebabCase, None.")
            }
        };

        if (config.EnumsAsStrings)
            options.Converters.Add(new JsonStringEnumConverter());
        if (config.IgnoreNullValues)
            options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;

        return options;
    }
}
