using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace ApiTestFramework.Framework.Tests.TestSupport;

/// <summary>A directory under the temp folder that is deleted on dispose.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atf-tests-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    /// <summary>Writes a file (creating sub-directories) and returns its full path.</summary>
    public string Write(string relativePath, string content)
    {
        var full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { /* best effort */ }
    }
}

/// <summary>One request seen by <see cref="RecordingHttpStub"/>.</summary>
public sealed record RecordedRequest(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// In-process HTTP stub: answers with the scripted responses in order (the last one repeats) and
/// records every request it receives.
/// </summary>
public sealed class RecordingHttpStub : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<StubResponse> _responses;
    private readonly StubResponse _fallback;
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();

    public RecordingHttpStub(params int[] statuses)
        : this(statuses.Length == 0
            ? new[] { new StubResponse(200) }
            : statuses.Select(s => new StubResponse(s)).ToArray())
    {
    }

    public RecordingHttpStub(params StubResponse[] responses)
    {
        _responses = new ConcurrentQueue<StubResponse>(responses);
        _fallback = responses[^1];
        BaseUrl = $"http://localhost:{FreePort()}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string BaseUrl { get; }

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

    public RecordedRequest Last => _requests.Last();

    public int Hits => _requests.Count;

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) { return; } // listener stopped

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in context.Request.Headers.AllKeys)
                if (key is not null)
                    headers[key] = context.Request.Headers[key] ?? string.Empty;

            using var reader = new StreamReader(context.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            _requests.Enqueue(new RecordedRequest(
                context.Request.HttpMethod, context.Request.Url!.PathAndQuery, headers, body));

            var response = _responses.TryDequeue(out var scripted) ? scripted : _fallback;
            context.Response.StatusCode = response.Status;
            foreach (var (name, value) in response.Headers)
                context.Response.Headers[name] = value;
            if (response.Body is not null)
            {
                context.Response.ContentType = response.ContentType;
                var bytes = System.Text.Encoding.UTF8.GetBytes(response.Body);
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            context.Response.Close();
        }
    }

    public void Dispose() => _listener.Close();

    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

public sealed record StubResponse(int Status, string? Body = null, string ContentType = "application/json")
{
    public Dictionary<string, string> Headers { get; init; } = new();
}
