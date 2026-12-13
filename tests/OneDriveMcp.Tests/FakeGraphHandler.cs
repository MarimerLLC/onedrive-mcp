using System.Net;
using System.Text;

namespace OneDriveMcp.Tests;

/// <summary>Answers Graph and download requests from a list of routes; records every request.</summary>
internal sealed class FakeGraphHandler : HttpMessageHandler
{
    private readonly List<(Func<HttpRequestMessage, bool> Match, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _routes = [];

    public List<RecordedRequest> Requests { get; } = [];

    /// <summary>Routes on a fragment of the decoded URL; the first matching route answers.</summary>
    public FakeGraphHandler On(string urlSuffix, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes.Add((r => Uri.UnescapeDataString(r.RequestUri!.ToString()).Contains(urlSuffix, StringComparison.Ordinal), respond));
        return this;
    }

    public FakeGraphHandler OnJson(string urlSuffix, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        On(urlSuffix, _ => Json(json, status));

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage NotFound() =>
        Json("""{"error":{"code":"itemNotFound","message":"The resource could not be found."}}""", HttpStatusCode.NotFound);

    /// <summary>Only routes whose method matches.</summary>
    public FakeGraphHandler On(HttpMethod method, string urlSuffix, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes.Add((r => r.Method == method
            && Uri.UnescapeDataString(r.RequestUri!.ToString()).Contains(urlSuffix, StringComparison.Ordinal), respond));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add(new RecordedRequest(
                request.Method.Method,
                Uri.UnescapeDataString(request.RequestUri!.ToString()),
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentRange?.ToString(),
                body));
        }
        foreach (var (match, respond) in _routes)
            if (match(request))
                return respond(request);
        return NotFound();
    }
}

internal sealed record RecordedRequest(string Method, string Url, string? Authorization, string? ContentRange, byte[]? Body)
{
    public string BodyText => Body is null ? "" : Encoding.UTF8.GetString(Body);
}
