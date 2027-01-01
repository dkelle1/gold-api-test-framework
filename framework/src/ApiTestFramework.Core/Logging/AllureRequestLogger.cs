using System.Text;
using Allure.Net.Commons;
using ApiTestFramework.Core.Client;
using ApiTestFramework.Core.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using RestSharp;

namespace ApiTestFramework.Core.Logging;

/// <summary>Which request/response attachments a run keeps.</summary>
public enum AttachmentMode
{
    /// <summary>Every request and response of every test.</summary>
    All,

    /// <summary>Only for tests that did not pass (removed from passed tests in teardown).</summary>
    OnFailure,

    /// <summary>No request/response attachments; failure summaries are still attached.</summary>
    None
}

/// <summary>How requests and responses are written to the report — see the <c>Reporting</c> configuration section.</summary>
public sealed class ReportingSettings
{
    public bool MaskSecrets { get; init; } = true;
    public SecretMasker Masker { get; init; } = new();
    public AttachmentMode Attachments { get; init; } = AttachmentMode.All;

    /// <summary>Longest body written to an attachment; 0 = unlimited.</summary>
    public int MaxBodyChars { get; init; }

    public static ReportingSettings FromConfiguration(ReportingConfig config) => new()
    {
        MaskSecrets = config.MaskSecrets,
        Masker = SecretMasker.FromConfiguration(config),
        Attachments = Enum.TryParse<AttachmentMode>(config.Attachments, ignoreCase: true, out var mode)
            ? mode
            : throw new InvalidOperationException(
                $"Unknown Reporting:Attachments '{config.Attachments}'. Supported: All, OnFailure, None."),
        MaxBodyChars = Math.Max(config.MaxBodyChars, 0),
    };
}

/// <summary>
/// Attaches full request and response details to the current Allure step/test.
/// Automatically called from ApiClient after each request execution. Credentials are masked
/// (<see cref="SecretMasker"/>) unless <c>Reporting:MaskSecrets</c> is false.
/// </summary>
public static class AllureRequestLogger
{
    internal const string RequestPrefix = "Request — ";
    internal const string ResponsePrefix = "Response — ";

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Include,
        Converters = { new StringEnumConverter() }
    };

    private static readonly object Lock = new();
    private static ReportingSettings? _settings;

    /// <summary>Active settings; built from configuration on first use.</summary>
    public static ReportingSettings Settings
    {
        get
        {
            lock (Lock)
            {
                return _settings ??= ReportingSettings.FromConfiguration(ConfigurationProvider.Current.Reporting);
            }
        }
        set
        {
            lock (Lock) { _settings = value; }
        }
    }

    /// <summary>Back to the settings described by configuration.</summary>
    public static void ResetSettings()
    {
        lock (Lock) { _settings = null; }
    }

    /// <summary>
    /// Logs full request details as an Allure attachment.
    /// </summary>
    public static void AttachRequest(RestRequest request, string baseUrl, string serviceName)
    {
        var settings = Settings;
        if (settings.Attachments == AttachmentMode.None)
            return;

        TryAddAttachment(
            $"{RequestPrefix}{request.Method} {request.Resource}",
            "text/plain",
            Encoding.UTF8.GetBytes(FormatRequest(request, baseUrl, serviceName, settings)),
            ".txt");
    }

    internal static string FormatRequest(RestRequest request, string baseUrl, string serviceName, ReportingSettings settings)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== REQUEST [{serviceName}] ===");
        sb.AppendLine($"Method:   {request.Method}");
        sb.AppendLine($"URL:      {MaskUrl(baseUrl + request.Resource, settings)}");
        sb.AppendLine();

        // Headers
        var headers = request.Parameters
            .Where(p => p.Type == ParameterType.HttpHeader)
            .ToList();
        if (headers.Any())
        {
            sb.AppendLine("Headers:");
            foreach (var h in headers)
                sb.AppendLine($"  {h.Name}: {MaskHeader(h.Name, h.Value?.ToString(), settings)}");
            sb.AppendLine();
        }

        // Query parameters
        var queryParams = request.Parameters
            .Where(p => p.Type == ParameterType.QueryString)
            .ToList();
        if (queryParams.Any())
        {
            sb.AppendLine("Query Parameters:");
            foreach (var q in queryParams)
            {
                var value = q.Value?.ToString();
                sb.AppendLine($"  {q.Name}={(settings.MaskSecrets ? settings.Masker.MaskParameter(q.Name, value) : value)}");
            }
            sb.AppendLine();
        }

        // Body
        var bodyParam = request.Parameters
            .FirstOrDefault(p => p.Type == ParameterType.RequestBody);
        if (bodyParam != null)
        {
            sb.AppendLine("Body:");
            sb.AppendLine(FormatContent(FormatBody(bodyParam.Value), settings));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Request body as text: strings as-is, objects (AddJsonBody) serialized the way RestSharp
    /// sends them (camelCase JSON unless configured otherwise) — not their type name.
    /// </summary>
    internal static string FormatBody(object? value) => value switch
    {
        null => "(null)",
        string text => text,
        _ => System.Text.Json.JsonSerializer.Serialize(value, ApiJson.Options)
    };

    /// <summary>
    /// Logs full response details as an Allure attachment.
    /// </summary>
    public static void AttachResponse(RestResponse response, string serviceName)
    {
        var settings = Settings;
        if (settings.Attachments == AttachmentMode.None)
            return;

        TryAddAttachment(
            $"{ResponsePrefix}{(int)response.StatusCode} {response.StatusCode}",
            "text/plain",
            Encoding.UTF8.GetBytes(FormatResponse(response, serviceName, settings)),
            ".txt");
    }

    internal static string FormatResponse(RestResponse response, string serviceName, ReportingSettings settings)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== RESPONSE [{serviceName}] ===");
        sb.AppendLine($"Status:       {(int)response.StatusCode} {response.StatusCode}");
        sb.AppendLine($"Content-Type: {response.ContentType ?? "(none)"}");
        sb.AppendLine($"Duration:     (see Allure timeline)");
        sb.AppendLine($"URL:          {MaskUrl(response.ResponseUri?.ToString(), settings)}");
        sb.AppendLine();

        // Response headers
        if (response.Headers != null && response.Headers.Any())
        {
            sb.AppendLine("Response Headers:");
            foreach (var h in response.Headers)
                sb.AppendLine($"  {h.Name}: {MaskHeader(h.Name, h.Value?.ToString(), settings)}");
            sb.AppendLine();
        }

        // Body
        sb.AppendLine("Body:");
        if (!string.IsNullOrWhiteSpace(response.Content))
        {
            sb.AppendLine(FormatContent(response.Content, settings));
        }
        else
        {
            sb.AppendLine("  (empty)");
        }

        // Error info
        if (response.ErrorException != null)
        {
            sb.AppendLine();
            sb.AppendLine("Error Exception:");
            sb.AppendLine($"  {response.ErrorException.GetType().Name}: {response.ErrorException.Message}");
            if (response.ErrorException.InnerException != null)
                sb.AppendLine($"  Inner: {response.ErrorException.InnerException.Message}");
        }

        if (!string.IsNullOrWhiteSpace(response.ErrorMessage))
        {
            sb.AppendLine($"Error Message: {response.ErrorMessage}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Attaches a failure summary when a status code assertion fails.
    /// </summary>
    public static void AttachFailureSummary(RestResponse response, string reason)
    {
        var settings = Settings;
        var sb = new StringBuilder();
        sb.AppendLine("=== ASSERTION FAILURE ===");
        sb.AppendLine($"Reason:       {reason}");
        sb.AppendLine($"Status Code:  {(int)response.StatusCode} {response.StatusCode}");
        sb.AppendLine($"URL:          {MaskUrl(response.ResponseUri?.ToString(), settings)}");
        sb.AppendLine();
        sb.AppendLine("Response Body:");
        if (!string.IsNullOrWhiteSpace(response.Content))
            sb.AppendLine(FormatContent(response.Content, settings));
        else
            sb.AppendLine("  (empty)");

        if (response.ErrorException != null)
        {
            sb.AppendLine();
            sb.AppendLine($"Exception:    {response.ErrorException.GetType().Name}: {response.ErrorException.Message}");
        }

        TryAddAttachment(
            "FAILURE DETAILS",
            "text/plain",
            Encoding.UTF8.GetBytes(sb.ToString()),
            ".txt");
    }

    /// <summary>
    /// Attaches a DTO comparison (expected vs actual) to Allure.
    /// </summary>
    public static void AttachDtoComparison<T>(T? expected, T? actual, string label = "DTO Comparison")
    {
        var settings = Settings;
        var sb = new StringBuilder();
        sb.AppendLine($"=== {label} ===");
        sb.AppendLine();
        sb.AppendLine("--- Expected ---");
        sb.AppendLine(SerializeObject(expected, settings));
        sb.AppendLine();
        sb.AppendLine("--- Actual ---");
        sb.AppendLine(SerializeObject(actual, settings));

        TryAddAttachment(
            label,
            "text/plain",
            Encoding.UTF8.GetBytes(sb.ToString()),
            ".txt");
    }

    /// <summary>
    /// Attaches a JSON body to Allure.
    /// </summary>
    public static void AttachJson(object? obj, string label)
    {
        var json = SerializeObject(obj, Settings);
        TryAddAttachment(
            label,
            "application/json",
            Encoding.UTF8.GetBytes(json),
            ".json");
    }

    /// <summary>Attaches plain text (e.g. a cleanup failure) to the current test.</summary>
    public static void AttachText(string label, string text) =>
        TryAddAttachment(label, "text/plain", Encoding.UTF8.GetBytes(text), ".txt");

    /// <summary>
    /// <see cref="AttachmentMode.OnFailure"/>: removes the request/response attachments of the current test
    /// (and deletes their files). Called by <c>BaseTest</c> in teardown for tests that passed.
    /// Returns the number of attachments removed.
    /// </summary>
    public static int DiscardRequestAttachments()
    {
        var removed = 0;
        try
        {
            var lifecycle = AllureLifecycle.Instance;
            var directory = lifecycle.ResultsDirectory;
            lifecycle.UpdateTestCase(result =>
            {
                removed += Discard(result.attachments, directory);
                removed += Discard(result.steps, directory);
            });
        }
        catch (InvalidOperationException)
        {
            // No Allure test context — nothing was attached
        }
        return removed;
    }

    private static int Discard(List<StepResult>? steps, string directory)
    {
        if (steps is null)
            return 0;

        var removed = 0;
        foreach (var step in steps)
        {
            removed += Discard(step.attachments, directory);
            removed += Discard(step.steps, directory);
        }
        return removed;
    }

    private static int Discard(List<Attachment>? attachments, string directory)
    {
        if (attachments is null)
            return 0;

        var traffic = attachments
            .Where(a => a.name is not null &&
                        (a.name.StartsWith(RequestPrefix, StringComparison.Ordinal) ||
                         a.name.StartsWith(ResponsePrefix, StringComparison.Ordinal)))
            .ToList();

        foreach (var attachment in traffic)
        {
            attachments.Remove(attachment);
            try
            {
                if (!string.IsNullOrEmpty(attachment.source))
                    File.Delete(Path.Combine(directory, attachment.source));
            }
            catch (IOException)
            {
                // The report still works with an orphaned file
            }
        }
        return traffic.Count;
    }

    private static string MaskHeader(string? name, string? value, ReportingSettings settings) =>
        settings.MaskSecrets ? settings.Masker.MaskHeader(name, value) : value ?? string.Empty;

    private static string MaskUrl(string? url, ReportingSettings settings) =>
        settings.MaskSecrets ? settings.Masker.MaskUrl(url) : url ?? string.Empty;

    /// <summary>Pretty-prints JSON, masks credentials and applies the size limit.</summary>
    internal static string FormatContent(string content, ReportingSettings settings)
    {
        string text;
        if (settings.MaskSecrets)
            text = settings.Masker.MaskBody(content);
        else
            text = SecretMasker.TryParseJson(content)?.ToString(Formatting.Indented) ?? content;

        return Truncate(text, settings.MaxBodyChars);
    }

    private static string Truncate(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars)
            return text;

        return text[..maxChars] + System.Environment.NewLine +
               $"... (truncated: {maxChars} of {text.Length} characters shown, see Reporting:MaxBodyChars)";
    }

    private static string SerializeObject(object? obj, ReportingSettings settings)
    {
        if (obj == null) return "(null)";
        try
        {
            var json = JsonConvert.SerializeObject(obj, JsonSettings);
            return settings.MaskSecrets ? settings.Masker.MaskBody(json) : json;
        }
        catch
        {
            return obj.ToString() ?? "(null)";
        }
    }

    /// <summary>
    /// Safely adds an Allure attachment, silently skipping if no Allure context is active
    /// (e.g., during GlobalSetup before any test has started).
    /// </summary>
    private static void TryAddAttachment(string name, string type, byte[] content, string extension)
    {
        try
        {
            AllureApi.AddAttachment(name, type, content, extension);
        }
        catch (InvalidOperationException)
        {
            // No Allure context (e.g., running in SetUpFixture) — skip silently
        }
    }
}
