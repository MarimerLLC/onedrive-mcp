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
    public static async Task<T> RunAsync<T>(string account, ItemAddress? item, Func<Task<T>> action)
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
            throw new McpException(Describe(ex, account, item), ex);
        }
    }

    internal static string Describe(GraphException ex, string account, ItemAddress? item)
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
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                $"OneDrive is throttling account '{account}'." +
                (ex.RetryAfter is { } wait ? $" Try again in {Math.Ceiling(wait.TotalSeconds)} seconds." : " Try again shortly."),
            HttpStatusCode.Conflict =>
                $"An item with that name already exists at {what} in account '{account}'. " +
                "Pass conflictBehavior 'replace' to overwrite it or 'rename' to keep both.",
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
