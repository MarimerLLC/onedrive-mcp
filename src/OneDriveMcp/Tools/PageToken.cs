using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

/// <summary>
/// An opaque continuation token: Graph's <c>@odata.nextLink</c> bound to the account and the tool
/// that produced it, so it can't be replayed against another account or point anywhere but Graph.
/// </summary>
internal static class PageToken
{
    private sealed record Payload(string Account, string Tool, string Next);

    public static string? Create(string account, string tool, string? nextLink) =>
        nextLink is null
            ? null
            : WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new Payload(account, tool, nextLink)));

    /// <exception cref="McpException">The token is malformed or belongs to another account or tool.</exception>
    public static Uri Read(string token, string account, string tool)
    {
        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(WebEncoders.Base64UrlDecode(token.Trim()));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            payload = null;
        }

        if (payload is null
            || !string.Equals(payload.Account, account, StringComparison.Ordinal)
            || !string.Equals(payload.Tool, tool, StringComparison.Ordinal)
            || !payload.Next.StartsWith(GraphClient.BaseUrl, StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(payload.Next, UriKind.Absolute, out var next))
        {
            throw new McpException(
                $"'pageToken' is not a token {tool} returned for account '{account}'. " +
                "Pass back nextPageToken exactly as it came, with the same account.");
        }

        return next;
    }
}
