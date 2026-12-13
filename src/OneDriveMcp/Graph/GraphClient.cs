using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OneDriveMcp.Accounts;

namespace OneDriveMcp.Graph;

/// <summary>Retry behavior for throttled Graph calls.</summary>
public sealed class GraphRetryOptions
{
    public int MaxRetries { get; set; } = 3;

    /// <summary>Longest wait honored from a <c>Retry-After</c> header; longer ones fail instead.</summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Replaced in tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;
}

/// <summary>
/// Microsoft Graph over plain HTTP, authenticated per account. Redirects are not followed with the
/// bearer token attached: file content is fetched from the redirect target by a separate client.
/// </summary>
public sealed class GraphClient(
    HttpClient http,
    IHttpClientFactory httpClientFactory,
    ITokenSource tokens,
    IOptions<GraphRetryOptions> retryOptions,
    ILogger<GraphClient> logger)
{
    public const string BaseUrl = "https://graph.microsoft.com/v1.0/";

    /// <summary>Named client for pre-authenticated download URLs. Never carries a Graph token.</summary>
    public const string ContentClientName = "OneDriveContent";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly GraphRetryOptions _retry = retryOptions.Value;

    public Task<T> GetJsonAsync<T>(string account, string relativeUrl, CancellationToken cancellationToken) =>
        GetJsonAsync<T>(account, new Uri(relativeUrl, UriKind.Relative), cancellationToken);

    /// <summary>GET a Graph URL, relative to <see cref="BaseUrl"/> or absolute on Graph's own host.</summary>
    public async Task<T> GetJsonAsync<T>(string account, Uri url, CancellationToken cancellationToken)
    {
        if (url.IsAbsoluteUri && !url.AbsoluteUri.StartsWith(BaseUrl, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only Graph URLs may carry an account's token.", nameof(url));

        using var response = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
        return result ?? throw new GraphException(response.StatusCode, null, "Graph returned an empty response.");
    }

    /// <summary>
    /// The bytes of a file. Fails, without reading the rest, once more than
    /// <paramref name="maxBytes"/> arrive.
    /// </summary>
    public async Task<byte[]> DownloadAsync(string account, ItemAddress item, long maxBytes, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            account, () => new HttpRequestMessage(HttpMethod.Get, item.Relation("content")), cancellationToken);

        if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect
            && response.Headers.Location is { } location)
        {
            // The redirect target is a short-lived pre-authenticated URL; the Graph token stays here.
            var content = httpClientFactory.CreateClient(ContentClientName);
            using var redirected = await content.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!redirected.IsSuccessStatusCode)
                throw new GraphException(redirected.StatusCode, null, $"Downloading the file content failed with {(int)redirected.StatusCode}.");
            return await ReadCappedAsync(redirected, maxBytes, cancellationToken);
        }

        return await ReadCappedAsync(response, maxBytes, cancellationToken);
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new FileTooLargeException(response.Content.Headers.ContentLength.Value, maxBytes);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new FileTooLargeException(null, maxBytes);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// Sends with the account's token, retrying throttling (429, 503, 504). Returns success and
    /// redirect responses; throws <see cref="GraphException"/> for the rest.
    /// </summary>
    internal async Task<HttpResponseMessage> SendAsync(
        string account, Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetAccessTokenAsync(account, cancellationToken);
            using var request = createRequest();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode || (int)response.StatusCode is >= 300 and < 400)
                return response;

            using (response)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                var throttled = response.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

                if (throttled && attempt < _retry.MaxRetries)
                {
                    var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
                    if (delay <= _retry.MaxDelay)
                    {
                        logger.LogInformation(
                            "Graph returned {Status} for {Account}; retrying in {Delay}", (int)response.StatusCode, account, delay);
                        await _retry.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cancellationToken);
                        continue;
                    }
                }

                throw await ToExceptionAsync(response, retryAfter, cancellationToken);
            }
        }
    }

    private static async Task<GraphException> ToExceptionAsync(
        HttpResponseMessage response, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        GraphErrorBody? error = null;
        try
        {
            error = (await response.Content.ReadFromJsonAsync<GraphErrorEnvelope>(Json, cancellationToken))?.Error;
        }
        catch (JsonException)
        {
            // Not a Graph error body; the status alone will do.
        }

        return new GraphException(
            response.StatusCode,
            error?.Code,
            error?.Message ?? $"Graph returned {(int)response.StatusCode} {response.ReasonPhrase}.",
            retryAfter);
    }
}

/// <summary>A file is larger than the caller allows.</summary>
public sealed class FileTooLargeException(long? size, long maxBytes)
    : Exception(size is { } s
        ? $"The file is {s:N0} bytes, over the {maxBytes:N0}-byte limit."
        : $"The file is over the {maxBytes:N0}-byte limit.")
{
    public long? Size { get; } = size;
    public long MaxBytes { get; } = maxBytes;
}
