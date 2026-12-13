using System.Net;

namespace OneDriveMcp.Graph;

/// <summary>Graph answered with an error status, after any retries.</summary>
public sealed class GraphException(HttpStatusCode status, string? code, string message, TimeSpan? retryAfter = null)
    : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    /// <summary>Graph's error code, for example <c>itemNotFound</c>.</summary>
    public string? Code { get; } = code;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}
