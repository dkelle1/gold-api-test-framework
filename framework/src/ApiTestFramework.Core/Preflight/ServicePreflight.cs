using System.Diagnostics;
using System.Text;
using ApiTestFramework.Core.Configuration;
using Serilog;

namespace ApiTestFramework.Core.Preflight;

public enum PreflightMode
{
    /// <summary>No check.</summary>
    Off,

    /// <summary>Check and log; the run continues whatever the result.</summary>
    Report,

    /// <summary>Tests that declare an unreachable service with <c>[RequiresServices]</c> are skipped.</summary>
    Skip,

    /// <summary>An unreachable service aborts the run before the first test.</summary>
    Fail
}

/// <summary>Result of probing one service.</summary>
public sealed record ServiceHealth(string Service, string Url, bool Reachable, int? StatusCode, string? Error, long ElapsedMs)
{
    public string Describe() => Reachable
        ? $"{Service}: HTTP {StatusCode} in {ElapsedMs} ms ({Url})"
        : $"{Service}: {(StatusCode is null ? Error : $"HTTP {StatusCode}")} ({Url})";
}

public sealed class PreflightReport
{
    public PreflightReport(PreflightMode mode, IReadOnlyList<ServiceHealth> services)
    {
        Mode = mode;
        Services = services;
    }

    public PreflightMode Mode { get; }
    public IReadOnlyList<ServiceHealth> Services { get; }
    public IReadOnlyList<ServiceHealth> Unreachable => Services.Where(s => !s.Reachable).ToList();
    public bool AllReachable => Services.All(s => s.Reachable);

    public string Describe()
    {
        if (Mode == PreflightMode.Off)
            return "Preflight: off";

        var text = new StringBuilder();
        text.AppendLine($"Preflight ({Mode}): {Services.Count - Unreachable.Count} of {Services.Count} service(s) reachable");
        foreach (var service in Services.OrderBy(s => s.Service, StringComparer.OrdinalIgnoreCase))
            text.AppendLine($"  [{(service.Reachable ? "x" : " ")}] {service.Describe()}");
        return text.ToString().TrimEnd();
    }
}

/// <summary>The run was configured to stop when a service cannot be reached (<c>Preflight:Mode=Fail</c>).</summary>
public sealed class PreflightFailedException : Exception
{
    public PreflightFailedException(PreflightReport report)
        : base("Preflight failed - " + report.Unreachable.Count + " service(s) not reachable:" + Environment.NewLine +
               string.Join(Environment.NewLine, report.Unreachable.Select(s => "  " + s.Describe())))
    {
        Report = report;
    }

    public PreflightReport Report { get; }
}

/// <summary>
/// Probes every enabled service once before the tests start, so that an environment problem is one
/// clear line in the log instead of hundreds of failed tests. A service counts as reachable when it
/// answers with any status below 500 (a 401 or 404 on the probe path still proves it is up).
/// <code>
/// await ServicePreflight.RunAsync();     // global setup, after ContainerProvider.Initialize(...)
/// </code>
/// </summary>
public static class ServicePreflight
{
    /// <summary>Runs the check described by the <c>Preflight</c> configuration section.</summary>
    /// <param name="config">Defaults to the process-wide configuration.</param>
    /// <param name="catalog">Defaults to <see cref="ServiceCatalog.Current"/>; receives the result in Skip mode.</param>
    /// <param name="handler">Message handler for the probes (tests); a new HttpClient is used otherwise.</param>
    /// <exception cref="PreflightFailedException">Mode is Fail and a service is unreachable.</exception>
    public static async Task<PreflightReport> RunAsync(
        TestConfiguration? config = null, ServiceCatalog? catalog = null, HttpMessageHandler? handler = null)
    {
        config ??= ConfigurationProvider.Current;
        catalog ??= ServiceCatalog.Current;

        if (!Enum.TryParse<PreflightMode>(config.Preflight.Mode, ignoreCase: true, out var mode))
            throw new InvalidOperationException(
                $"Unknown Preflight:Mode '{config.Preflight.Mode}'. Supported: Off, Report, Skip, Fail.");

        if (mode == PreflightMode.Off)
            return new PreflightReport(mode, Array.Empty<ServiceHealth>());

        using var client = handler is null ? CreateClient(config) : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(Math.Max(config.Preflight.TimeoutSeconds, 1));

        var probes = catalog.Enabled
            .Select(name => (Name: name, Service: catalog.Get(name)))
            .Where(s => !string.IsNullOrWhiteSpace(s.Service.BaseUrl))
            .Select(s => ProbeAsync(client, s.Name, s.Service, config))
            .ToList();
        var report = new PreflightReport(mode, await Task.WhenAll(probes));

        if (report.AllReachable)
            Log.Information("{Preflight}", report.Describe());
        else
            Log.Warning("{Preflight}", report.Describe());

        switch (mode)
        {
            case PreflightMode.Skip:
                foreach (var service in report.Unreachable)
                    catalog.MarkUnavailable(service.Service, service.StatusCode is null
                        ? service.Error ?? "no response"
                        : $"HTTP {service.StatusCode} from {service.Url}");
                break;

            case PreflightMode.Fail when !report.AllReachable:
                throw new PreflightFailedException(report);
        }

        return report;
    }

    private static HttpClient CreateClient(TestConfiguration config)
    {
        var handler = new HttpClientHandler();
        if (config.IgnoreCertificateErrors)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return new HttpClient(handler, disposeHandler: true);
    }

    private static async Task<ServiceHealth> ProbeAsync(
        HttpClient client, string name, ServiceConfig service, TestConfiguration config)
    {
        var path = string.IsNullOrEmpty(service.HealthPath) ? config.Preflight.HealthPath : service.HealthPath;
        var url = service.BaseUrl.TrimEnd('/') + (string.IsNullOrEmpty(path) ? "/" : "/" + path.TrimStart('/'));
        var watch = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (service.SendTenantHeader && !string.IsNullOrEmpty(config.Tenant.Value))
                request.Headers.TryAddWithoutValidation(config.Tenant.HeaderName, config.Tenant.Value);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var status = (int)response.StatusCode;
            return new ServiceHealth(name, url, status < 500, status, null, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            var error = ex is TaskCanceledException
                ? $"no response within {client.Timeout.TotalSeconds:0} s"
                : ex.InnerException?.Message ?? ex.Message;
            return new ServiceHealth(name, url, false, null, error, watch.ElapsedMilliseconds);
        }
    }
}
