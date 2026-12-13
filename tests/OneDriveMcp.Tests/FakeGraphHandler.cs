using System.Net;
using System.Text;

namespace OneDriveMcp.Tests;

/// <summary>Answers Graph and download requests from a list of routes; records every request.</summary>
internal sealed class FakeGraphHandler : HttpMessageHandler
{
    private readonly List<(Func<HttpRequestMessage, bool> Match, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _routes = [];

    public List<(string Method, string Url, string? Authorization)> Requests { get; } = [];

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

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request.Method.Method, Uri.UnescapeDataString(request.RequestUri!.ToString()),
            request.Headers.Authorization?.ToString()));
        foreach (var (match, respond) in _routes)
            if (match(request))
                return Task.FromResult(respond(request));
        return Task.FromResult(NotFound());
    }
}
