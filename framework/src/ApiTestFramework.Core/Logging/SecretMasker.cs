using System.Text.RegularExpressions;
using ApiTestFramework.Core.Auth;
using ApiTestFramework.Core.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ApiTestFramework.Core.Logging;

/// <summary>
/// Replaces credentials in what the framework writes to reports: authentication headers, cookies and
/// JSON properties / query or form parameters that carry passwords, tokens or keys. Reports get
/// uploaded to CI servers and shared in tickets — a token must not travel with them.
/// </summary>
public sealed class SecretMasker
{
    public const string Mask = "***";

    private static readonly string[] BuiltInHeaders =
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "Api-Key", "X-Auth-Token"
    };

    private static readonly string[] BuiltInFields =
    {
        "password", "newPassword", "oldPassword", "currentPassword", "confirmPassword", "passwd", "pwd",
        "secret", "clientSecret", "token", "accessToken", "refreshToken", "idToken", "apiKey", "privateKey",
        "authorization"
    };

    private readonly HashSet<string> _headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fields = new(StringComparer.OrdinalIgnoreCase);

    public SecretMasker(IEnumerable<string>? extraHeaders = null, IEnumerable<string>? extraFields = null)
    {
        foreach (var header in BuiltInHeaders.Concat(extraHeaders ?? Enumerable.Empty<string>()))
            if (!string.IsNullOrWhiteSpace(header))
                _headers.Add(header.Trim());
        foreach (var field in BuiltInFields.Concat(extraFields ?? Enumerable.Empty<string>()))
            if (!string.IsNullOrWhiteSpace(field))
                _fields.Add(Normalize(field));
    }

    /// <summary>Built-in names plus <c>Reporting:SensitiveHeaders/SensitiveFields</c> and the active provider's header.</summary>
    public static SecretMasker FromConfiguration(ReportingConfig reporting)
    {
        var headers = new List<string>(reporting.SensitiveHeaders);
        try
        {
            headers.Add(AuthenticationContext.Provider.HeaderName);
        }
        catch (Exception)
        {
            // A provider that cannot be built yet must not break reporting
        }
        return new SecretMasker(headers, reporting.SensitiveFields);
    }

    public bool IsSensitiveHeader(string? name) => name is not null && _headers.Contains(name);

    /// <summary>Property / parameter names are compared without case, '_' and '-' (access_token = accessToken).</summary>
    public bool IsSensitiveField(string? name) => name is not null && _fields.Contains(Normalize(name));

    /// <summary>Masks a header value, keeping the scheme of "Bearer xyz" style values for readability.</summary>
    public string MaskHeader(string? name, string? value)
    {
        if (value is null || !IsSensitiveHeader(name))
            return value ?? string.Empty;
        if (value.Length == 0)
            return value;

        var space = value.IndexOf(' ');
        var hasScheme = space > 0 && space < value.Length - 1 && space <= 20 && !value.Contains('=') && !value.Contains(';');
        return hasScheme ? value[..space] + " " + Mask : Mask;
    }

    public string MaskParameter(string? name, string? value) =>
        IsSensitiveField(name) && !string.IsNullOrEmpty(value) ? Mask : value ?? string.Empty;

    /// <summary>Masks sensitive query parameters of a URL; everything else is returned unchanged.</summary>
    public string MaskUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return url ?? string.Empty;
        var query = url.IndexOf('?');
        return query < 0 ? url : url[..(query + 1)] + MaskPairs(url[(query + 1)..]);
    }

    /// <summary>
    /// Masks a body: sensitive properties anywhere in a JSON document (returned indented), or sensitive
    /// fields of a form-encoded body. Other text is returned as it is.
    /// </summary>
    public string MaskBody(string body, bool indent = true)
    {
        if (TryParseJson(body) is { } json)
        {
            MaskToken(json);
            return json.ToString(indent ? Formatting.Indented : Formatting.None);
        }

        return LooksLikeForm(body) ? MaskPairs(body) : body;
    }

    internal static JToken? TryParseJson(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
            return null;

        try
        {
            // Dates and big numbers stay exactly as the service sent them
            using var reader = new JsonTextReader(new StringReader(text))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal
            };
            var token = JToken.ReadFrom(reader);
            return reader.Read() ? null : token;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void MaskToken(JToken token)
    {
        switch (token)
        {
            case JObject obj:
                foreach (var property in obj.Properties())
                {
                    if (IsSensitiveField(property.Name))
                    {
                        if (property.Value.Type != JTokenType.Null)
                            property.Value = Mask;
                    }
                    else
                    {
                        MaskToken(property.Value);
                    }
                }
                break;

            case JArray array:
                foreach (var item in array)
                    MaskToken(item);
                break;
        }
    }

    private string MaskPairs(string pairs) =>
        Regex.Replace(pairs, @"(?<![^&])([^=&#]+)=([^&#]*)", match =>
        {
            var name = match.Groups[1].Value;
            return IsSensitiveField(Uri.UnescapeDataString(name)) && match.Groups[2].Length > 0
                ? name + "=" + Mask
                : match.Value;
        });

    private static bool LooksLikeForm(string body) =>
        body.Length > 0 && body.Contains('=') && !body.Any(char.IsWhiteSpace) && body[0] != '<';

    private static string Normalize(string name) =>
        name.Replace("_", string.Empty).Replace("-", string.Empty).Trim();
}
