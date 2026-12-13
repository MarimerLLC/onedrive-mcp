using System.Net;
using ModelContextProtocol;
using OneDriveMcp.Accounts;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

/// <summary>
/// Turns failures into <see cref="McpException"/>s, whose messages reach the caller as an
/// <c>isError</c> result. A failure never comes back as a successful result.
/// </summary>
internal static class ToolErrors
{
    private const string CheckFirst = " If this was a change, check whether it happened before trying again.";

    /// <param name="conflictAt">
    /// Where a name conflict would be (the destination folder) when that differs from
    /// <paramref name="item"/>, for the "already exists" message.
    /// </param>
    public static async Task<T> RunAsync<T>(
        string account, ItemAddress? item, Func<Task<T>> action, ItemAddress? conflictAt = null)
    {
        try
        {
            return await action();
        }
        catch (NotSignedInException ex)
        {
            throw new McpException(ex.Message, ex);
        }
        catch (FileTooLargeException ex)
        {
            throw new McpException(ex.Message, ex);
        }
        catch (GraphException ex)
        {
            throw new McpException(Describe(ex, account, item, conflictAt), ex);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            throw new McpException($"OneDrive didn't answer in time for account '{account}'.{CheckFirst}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"Couldn't reach OneDrive for account '{account}': {ex.Message}.{CheckFirst}", ex);
        }
        catch (IOException ex)
        {
            throw new McpException($"Couldn't read the file to send: {ex.Message}", ex);
        }
    }

    internal static string Describe(GraphException ex, string account, ItemAddress? item, ItemAddress? conflictAt = null)
    {
        var what = item?.Display ?? "the request";
        return ex.Status switch
        {
            HttpStatusCode.NotFound =>
                $"Nothing found at {what} in account '{account}'. Check the path with list_folder or search.",
            HttpStatusCode.Unauthorized =>
                $"OneDrive rejected account '{account}''s sign-in. An operator may need to run: onedrive-mcp signin {account}",
            HttpStatusCode.Forbidden =>
                $"Account '{account}' is not allowed to do this with {what} ({ex.Code ?? "accessDenied"}): {ex.Message}",
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable when
                ex.Status == HttpStatusCode.TooManyRequests || ex.RetryAfter is not null =>
                $"OneDrive is throttling account '{account}'." +
                (ex.RetryAfter is { } wait ? $" Try again in {Math.Ceiling(wait.TotalSeconds)} seconds." : " Try again shortly."),
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway =>
                $"OneDrive didn't complete the request for {what} in account '{account}' ({(int)ex.Status}).{CheckFirst}",
            HttpStatusCode.Conflict when string.Equals(ex.Code, "nameAlreadyExists", StringComparison.OrdinalIgnoreCase) =>
                $"An item with that name already exists in {conflictAt?.Display ?? "the destination folder"} " +
                $"in account '{account}'. Pass conflictBehavior 'replace' to overwrite it or 'rename' to keep both.",
            HttpStatusCode.Conflict =>
                $"OneDrive reported a conflict for {what} ({ex.Code ?? "conflict"}): {ex.Message}",
            HttpStatusCode.InsufficientStorage =>
                $"Account '{account}''s OneDrive is out of space ({ex.Code ?? "quotaLimitReached"}).",
            HttpStatusCode.RequestEntityTooLarge =>
                $"OneDrive refused the file as too large ({ex.Code ?? "tooLarge"}): {ex.Message}",
            HttpStatusCode.BadRequest =>
                $"OneDrive refused the request for {what} ({ex.Code ?? "invalidRequest"}): {ex.Message}",
            _ =>
                $"OneDrive returned {(int)ex.Status} for {what} in account '{account}' ({ex.Code ?? "error"}): {ex.Message}",
        };
    }
}
