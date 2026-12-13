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

    /// <summary>How long an async operation (copy) is waited for before reporting it still running.</summary>
    public TimeSpan OperationWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Replaced in tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;
}

/// <summary>The <c>Upload</c> configuration section.</summary>
public sealed class UploadOptions
{
    public const string SectionName = "Upload";

    /// <summary>Largest decoded <c>base64Content</c> accepted inline in a tool call.</summary>
    public long InlineMaxBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>Files up to this size go up in one PUT; larger ones use an upload session.</summary>
    public long SimpleUploadMaxBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>Upload session chunk size. Graph requires a multiple of 320 KiB.</summary>
    public int ChunkBytes { get; set; } = 10 * 1024 * 1024;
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
    IOptions<UploadOptions> uploadOptions,
    ILogger<GraphClient> logger)
{
    public const string BaseUrl = "https://graph.microsoft.com/v1.0/";

    /// <summary>Named client for pre-authenticated download and upload URLs. Never carries a Graph token.</summary>
    public const string ContentClientName = "OneDriveContent";

    /// <summary>Named client for copy monitor URLs: no Graph token, and redirects are not followed.</summary>
    public const string MonitorClientName = "OneDriveMonitor";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly GraphRetryOptions _retry = retryOptions.Value;
    private readonly UploadOptions _upload = uploadOptions.Value;

    /// <summary>
    /// Sends a request with an optional JSON body and reads a JSON response; default for an empty
    /// response (204).
    /// </summary>
    public async Task<T?> SendJsonAsync<T>(
        string account, HttpMethod method, string relativeUrl, object? body, CancellationToken cancellationToken) =>
        (await SendJsonWithStatusAsync<T>(account, method, relativeUrl, body, cancellationToken)).Value;

    /// <summary><see cref="SendJsonAsync{T}"/>, plus the success status (for example 200 versus 201).</summary>
    public async Task<(T? Value, HttpStatusCode Status)> SendJsonWithStatusAsync<T>(
        string account, HttpMethod method, string relativeUrl, object? body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(account, () => new HttpRequestMessage(method, relativeUrl)
        {
            Content = body is null ? null : JsonContent.Create(body, options: Json),
        }, cancellationToken);
        return (await ReadJsonOrDefaultAsync<T>(response, cancellationToken), response.StatusCode);
    }

    /// <summary>Starts an async Graph operation (copy) and returns its monitor URL.</summary>
    public async Task<Uri> StartAsyncOperationAsync(
        string account, string relativeUrl, object body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Post, relativeUrl)
        {
            Content = JsonContent.Create(body, options: Json),
        }, cancellationToken);
        return response.Headers.Location
            ?? throw new GraphException(response.StatusCode, null, "Graph accepted the operation but gave no monitor URL.");
    }

    /// <summary>
    /// Reads an async operation's monitor. The URL is pre-authenticated, so no token is sent. A
    /// redirect means it finished; the new item's ID is the last segment of the target.
    /// </summary>
    public async Task<AsyncOperationStatus> GetOperationStatusAsync(Uri monitor, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(MonitorClientName);
        using var response = await client.GetAsync(monitor, cancellationToken);
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } done)
        {
            var target = done.IsAbsoluteUri ? done : new Uri(monitor, done);
            return new AsyncOperationStatus
            {
                Status = "completed",
                ResourceId = Uri.UnescapeDataString(target.Segments[^1].TrimEnd('/')),
            };
        }
        if (!response.IsSuccessStatusCode)
            throw await ToExceptionAsync(response, null, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AsyncOperationStatus>(Json, cancellationToken)
            ?? new AsyncOperationStatus { Status = "inProgress" };
    }

    /// <summary>
    /// Uploads <paramref name="length"/> bytes from <paramref name="content"/> to
    /// <paramref name="childUrl"/> (a <c>…:/name:</c> address): one PUT for small files, an upload
    /// session for larger ones. Session chunks go to a pre-authenticated URL without the token.
    /// </summary>
    public async Task<DriveItem> UploadAsync(
        string account, string childUrl, Stream content, long length, string conflictBehavior, CancellationToken cancellationToken)
    {
        if (length <= _upload.SimpleUploadMaxBytes)
        {
            var bytes = new byte[length];
            await content.ReadExactlyAsync(bytes, cancellationToken);
            using var response = await SendAsync(account, () => new HttpRequestMessage(
                HttpMethod.Put, $"{childUrl}/content?@microsoft.graph.conflictBehavior={conflictBehavior}")
            {
                Content = new ByteArrayContent(bytes),
            }, cancellationToken);
            return await ReadJsonOrDefaultAsync<DriveItem>(response, cancellationToken)
                ?? throw new GraphException(response.StatusCode, null, "Graph returned no item for the upload.");
        }

        var session = await SendJsonAsync<UploadSession>(account, HttpMethod.Post, $"{childUrl}/createUploadSession",
            new Dictionary<string, object>
            {
                ["item"] = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = conflictBehavior },
            }, cancellationToken);
        if (session?.UploadUrl is null || !Uri.TryCreate(session.UploadUrl, UriKind.Absolute, out var uploadUrl)
            || uploadUrl.Scheme != Uri.UriSchemeHttps)
            throw new GraphException(System.Net.HttpStatusCode.BadGateway, null, "Graph returned no usable upload session URL.");

        if (!content.CanSeek)
            throw new ArgumentException("Upload sessions need a seekable stream, to resume after a failed chunk.", nameof(content));

        var client = httpClientFactory.CreateClient(ContentClientName);
        try
        {
            var buffer = new byte[_upload.ChunkBytes];
            long offset = 0;
            var attempt = 0;
            while (true)
            {
                content.Position = offset;
                var count = (int)Math.Min(buffer.Length, length - offset);
                await content.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
                var chunk = new ByteArrayContent(buffer, 0, count);
                chunk.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, length);

                using var response = await client.PutAsync(uploadUrl, chunk, cancellationToken);
                if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
                    return await ReadJsonOrDefaultAsync<DriveItem>(response, cancellationToken)
                        ?? throw new GraphException(response.StatusCode, null, "Graph returned no item for the upload.");
                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    offset += count;
                    attempt = 0;
                    if (offset >= length)
                        throw new GraphException(HttpStatusCode.BadGateway, null, "The upload session ended without creating the file.");
                    continue;
                }

                var retryAfter = RetryAfterOf(response);
                var transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
                if (!transient || attempt >= _retry.MaxRetries || delay > _retry.MaxDelay)
                    throw await ToExceptionAsync(response, retryAfter, cancellationToken);

                attempt++;
                await _retry.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cancellationToken);

                // The failed chunk may have landed anyway (a lost response); go on from wherever the
                // session says it is, so the retry doesn't overlap what it already has.
                offset = await NextExpectedOffsetAsync(client, uploadUrl, cancellationToken) ?? offset;
            }
        }
        catch
        {
            // Abandon the session so OneDrive frees the partial upload. Best effort and brief: the
            // original failure is what the caller needs to see.
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                using var deleted = await client.DeleteAsync(uploadUrl, cancel.Token);
            }
            catch (Exception)
            {
                // It expires on its own.
            }
            throw;
        }
    }

    /// <summary>Where an upload session expects the next byte, or null if it can't say.</summary>
    private static async Task<long?> NextExpectedOffsetAsync(HttpClient client, Uri uploadUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(uploadUrl, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            var status = await response.Content.ReadFromJsonAsync<UploadSession>(Json, cancellationToken);
            var first = status?.NextExpectedRanges?.FirstOrDefault();
            var dash = first?.IndexOf('-') ?? -1;
            return dash > 0 && long.TryParse(first![..dash], out var start) ? start : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta
        ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);

    /// <summary>
    /// 429, or 503 with Retry-After, means Graph throttled the request without doing it, so any
    /// request can be repeated. A bare 503 or 504 may arrive after the work was done, so only reads
    /// are repeated then: retrying a create or copy could duplicate it or turn success into a conflict.
    /// </summary>
    private static bool IsRetryable(HttpMethod method, HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
        || (response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter is not null)
        || (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            && (method == HttpMethod.Get || method == HttpMethod.Head));

    private static async Task<T?> ReadJsonOrDefaultAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            return default;
        return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
    }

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
    public Task<byte[]> DownloadAsync(string account, ItemAddress item, long maxBytes, CancellationToken cancellationToken) =>
        DownloadStreamAsync(account, item, (response, ct) => ReadCappedAsync(response, maxBytes, ct), cancellationToken);

    /// <summary>
    /// Opens a file's content and hands the response to <paramref name="consume"/>, which reads
    /// the body as a stream (nothing is buffered here). Graph's redirect to a pre-authenticated
    /// URL is followed by the content client, so the bearer token never leaves Graph.
    /// </summary>
    public async Task<T> DownloadStreamAsync<T>(
        string account, ItemAddress item, Func<HttpResponseMessage, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            account, () => new HttpRequestMessage(HttpMethod.Get, item.Relation("content")), cancellationToken);

        if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect
            && response.Headers.Location is { } location)
        {
            var content = httpClientFactory.CreateClient(ContentClientName);
            using var redirected = await content.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!redirected.IsSuccessStatusCode)
                throw new GraphException(redirected.StatusCode, null, $"Downloading the file content failed with {(int)redirected.StatusCode}.");
            return await consume(redirected, cancellationToken);
        }

        return await consume(response, cancellationToken);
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
    /// Sends with the account's token, retrying throttling (see <see cref="IsRetryable"/>). Returns success and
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
                var retryAfter = RetryAfterOf(response);
                if (IsRetryable(request.Method, response) && attempt < _retry.MaxRetries)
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

public sealed class UploadSession
{
    public string? UploadUrl { get; set; }
    public List<string>? NextExpectedRanges { get; set; }
}

/// <summary>An async operation's monitor response.</summary>
public sealed class AsyncOperationStatus
{
    /// <summary>notStarted, inProgress, completed, failed, or another value Graph adds.</summary>
    public string? Status { get; set; }
    public string? ResourceId { get; set; }
    public double? PercentageComplete { get; set; }
    public AsyncOperationError? Error { get; set; }
}

public sealed class AsyncOperationError
{
    public string? Code { get; set; }
    public string? Message { get; set; }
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
