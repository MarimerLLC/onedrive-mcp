using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OneDriveMcp.Accounts;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

[McpServerToolType]
public sealed class SharingTools(AccountResolver accounts, ITokenSource tokens, GraphClient graph, TimeProvider time)
{
    [McpServerTool(Name = "create_sharing_link", Title = "Create a OneDrive sharing link",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(
        "Creates a link that shares a OneDrive file or folder, and returns its URL. 'type' is 'view' " +
        "(default) or 'edit'. 'scope' is 'organization' (people in the work account's organization; " +
        "the default for work accounts) or 'anonymous' (anyone who has the link, including people " +
        "outside; with 'edit' they can change or delete the item). Personal accounts only offer " +
        "'anonymous', and you must ask for it explicitly. If a link of the same type and scope " +
        "already exists, OneDrive returns that one; if a requested expiry can't be set on it, the call " +
        "fails and says which link is still active. Each call with expiresInDays counts from now.")]
    public Task<string> CreateSharingLink(
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(DriveTools.PathDescription)] string? path = null,
        [Description(DriveTools.ItemIdDescription)] string? itemId = null,
        [Description("'view' (default) or 'edit'.")] string type = "view",
        [Description("'organization' or 'anonymous'. Leave out for 'organization' on a work account; personal accounts must pass 'anonymous'.")] string? scope = null,
        [Description("Days until the link stops working, 1 to 365. Leave out for no expiry. Personal accounts may need a Microsoft 365 subscription for this.")] int? expiresInDays = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);
        if (item.Path == "/")
            throw new McpException(NotTheDrive);

        var linkType = type?.Trim().ToLowerInvariant() switch
        {
            null or "" or "view" => "view",
            "edit" => "edit",
            _ => throw new McpException("'type' must be 'view' or 'edit'."),
        };
        var requestedScope = scope?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "organization" => "organization",
            "anonymous" => "anonymous",
            _ => throw new McpException("'scope' must be 'organization' or 'anonymous'."),
        };
        if (expiresInDays is < 1 or > 365)
            throw new McpException("'expiresInDays' must be from 1 to 365.");

        return ToolErrors.RunAsync(name, item, async () =>
        {
            // Configuration says 'consumers' for most personal accounts; the signed-in identity
            // settles it for accounts configured with 'common' or a tenant ID.
            var personal = accounts.KindOf(name) == "personal"
                || (await tokens.GetStateAsync(name, cancellationToken)).IsPersonal;
            var linkScope = requestedScope switch
            {
                null when personal => throw new McpException(
                    $"Account '{name}' is a personal account, whose only link is 'anonymous': anyone who has the " +
                    "link can open it. Pass scope 'anonymous' to create one."),
                null => "organization",
                "organization" when personal => throw new McpException(
                    $"Account '{name}' is a personal account, which has no organization. Its only link is " +
                    "'anonymous' (anyone who has the link); pass scope 'anonymous' if that is what you want."),
                _ => requestedScope,
            };

            // An item ID can name the root as well as '/' can.
            var target = await graph.GetJsonAsync<DriveItem>(name, $"{item.ItemUrl}?$select=id,name,root", cancellationToken);
            if (target.Root is not null)
                throw new McpException(NotTheDrive);
            var address = ItemAddress.From(null, target.Id);

            var before = await ExistingPermissionIdsAsync(name, address, cancellationToken);

            DateTimeOffset? expires = expiresInDays is { } days ? time.GetUtcNow().AddDays(days) : null;
            var body = new Dictionary<string, object> { ["type"] = linkType, ["scope"] = linkScope };
            if (expires is { } at)
                body["expirationDateTime"] = Iso(at);

            var (permission, status) = await graph.SendJsonWithStatusAsync<Permission>(
                name, HttpMethod.Post, address.Relation("createLink"), body, cancellationToken);
            if (permission?.Link?.WebUrl is null || permission.Id is null)
                throw new GraphException(HttpStatusCode.BadGateway, null, "OneDrive created the link but didn't return it.");

            // Graph hands back an existing link of the same type and scope as it is, ignoring the
            // requested expiry. The permission ID says whether it was there before; the status code
            // is the fallback when the item's permissions couldn't be listed.
            // Either signal means reuse: an ID seen before, or 200 (a link created by someone else
            // between the listing and this call has a new ID but still comes back as 200).
            var reused = before?.Contains(permission.Id) == true || status == HttpStatusCode.OK;
            if (reused && expires is { } wanted && !SameMoment(permission.ExpirationDateTime, wanted))
                permission = await SetExpiryAsync(name, address, permission, linkScope, linkType, wanted, cancellationToken);

            return JsonSerializer.Serialize(new
            {
                account = name,
                item = item.Path ?? item.ItemId,
                link = new
                {
                    url = permission.Link!.WebUrl,
                    type = permission.Link.Type ?? linkType,
                    scope = permission.Link.Scope ?? linkScope,
                    expires = permission.ExpirationDateTime,
                },
                permissionId = permission.Id,
                reusedExisting = reused,
                note = linkScope == "anonymous"
                    ? linkType == "edit"
                        ? "Anyone who has this link can change or delete the item."
                        : "Anyone who has this link can open the item."
                    : null,
            }, ToolJson.Options);
        });
    }

    private const string NotTheDrive = "Share a folder or file, not the whole drive.";

    private async Task<HashSet<string>?> ExistingPermissionIdsAsync(string account, ItemAddress item, CancellationToken cancellationToken)
    {
        try
        {
            var page = await graph.GetJsonAsync<PermissionPage>(account, $"{item.Relation("permissions")}?$select=id", cancellationToken);
            return page.Value.Select(p => p.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        }
        catch (GraphException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sets a reused link's expiry, then reads the permission back: Graph v1.0 documents only
    /// <c>roles</c> as updatable, so a PATCH that "succeeds" may have changed nothing. Only an expiry
    /// OneDrive confirms is reported; anything else fails naming the link that is still active.
    /// </summary>
    private async Task<Permission> SetExpiryAsync(
        string account, ItemAddress item, Permission existing, string scope, string type, DateTimeOffset wanted,
        CancellationToken cancellationToken)
    {
        var permissionUrl = item.Relation($"permissions/{Uri.EscapeDataString(existing.Id!)}");
        string reason;
        try
        {
            await graph.SendJsonAsync<Permission>(account, HttpMethod.Patch, permissionUrl,
                new Dictionary<string, object> { ["expirationDateTime"] = Iso(wanted) }, cancellationToken);
            var confirmed = await graph.GetJsonAsync<Permission>(account, permissionUrl, cancellationToken);
            if (SameMoment(confirmed.ExpirationDateTime, wanted))
            {
                return new Permission
                {
                    Id = existing.Id,
                    ExpirationDateTime = confirmed.ExpirationDateTime,
                    Link = confirmed.Link?.WebUrl is null ? existing.Link : confirmed.Link,
                };
            }
            reason = "it accepted the change but kept " +
                (confirmed.ExpirationDateTime is { } kept ? $"the expiry {Iso(kept)}" : "no expiry");
        }
        catch (GraphException ex)
        {
            reason = $"{ex.Code ?? ((int)ex.Status).ToString(CultureInfo.InvariantCulture)}: {ex.Message}";
        }

        var current = existing.ExpirationDateTime is { } e ? $"expiring {Iso(e)}" : "with no expiry";
        throw new McpException(
            $"An {scope} {type} link already exists for this item, {current}, and OneDrive wouldn't give it the " +
            $"requested expiry ({reason}). That link is still active: {existing.Link?.WebUrl} . To get an " +
            "expiring link, remove the existing one in OneDrive (Manage access) and ask again.");
    }

    internal static string Iso(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Within an hour: OneDrive may round what it stores.</summary>
    private static bool SameMoment(DateTimeOffset? actual, DateTimeOffset wanted) =>
        actual is { } a && (a - wanted).Duration() <= TimeSpan.FromHours(1);

    private sealed class PermissionPage
    {
        public List<Permission> Value { get; set; } = [];
    }

    private sealed class Permission
    {
        public string? Id { get; set; }
        public DateTimeOffset? ExpirationDateTime { get; set; }
        public SharingLink? Link { get; set; }
    }

    private sealed class SharingLink
    {
        public string? Type { get; set; }
        public string? Scope { get; set; }
        public string? WebUrl { get; set; }
    }
}
