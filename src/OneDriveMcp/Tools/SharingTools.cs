using System.ComponentModel;
using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OneDriveMcp.Accounts;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

[McpServerToolType]
public sealed class SharingTools(AccountResolver accounts, GraphClient graph, TimeProvider time)
{
    [McpServerTool(Name = "create_sharing_link", Title = "Create a OneDrive sharing link",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(
        "Creates a link that shares a OneDrive file or folder, and returns its URL. 'type' is 'view' " +
        "(default) or 'edit'. 'scope' is 'organization' (people in the work account's organization; " +
        "the default for work accounts) or 'anonymous' (anyone who has the link, including people " +
        "outside). Personal accounts only offer 'anonymous', and you must ask for it explicitly. If " +
        "a link of the same type and scope already exists, OneDrive returns that one.")]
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
            throw new McpException("Share a folder or file, not the whole drive.");

        var linkType = type?.Trim().ToLowerInvariant() switch
        {
            null or "" or "view" => "view",
            "edit" => "edit",
            _ => throw new McpException("'type' must be 'view' or 'edit'."),
        };

        var personal = accounts.KindOf(name) == "personal";
        var linkScope = scope?.Trim().ToLowerInvariant() switch
        {
            null or "" when personal => throw new McpException(
                $"Account '{name}' is a personal account, whose only link is 'anonymous': anyone who has the " +
                "link can open it. Pass scope 'anonymous' to create one."),
            null or "" => "organization",
            "organization" when personal => throw new McpException(
                $"Account '{name}' is a personal account, which has no organization. Its only link is " +
                "'anonymous' (anyone who has the link); pass scope 'anonymous' if that is what you want."),
            "organization" => "organization",
            "anonymous" => "anonymous",
            _ => throw new McpException("'scope' must be 'organization' or 'anonymous'."),
        };

        if (expiresInDays is < 1 or > 365)
            throw new McpException("'expiresInDays' must be from 1 to 365.");

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var body = new Dictionary<string, object> { ["type"] = linkType, ["scope"] = linkScope };
            if (expiresInDays is { } days)
                body["expirationDateTime"] = time.GetUtcNow().AddDays(days).ToString("yyyy-MM-ddTHH:mm:ssZ");

            var (permission, status) = await graph.SendJsonWithStatusAsync<Permission>(
                name, HttpMethod.Post, item.Relation("createLink"), body, cancellationToken);
            if (permission?.Link?.WebUrl is null)
                throw new GraphException(HttpStatusCode.BadGateway, null, "OneDrive created the link but didn't return its URL.");

            return JsonSerializer.Serialize(new
            {
                account = name,
                item = item.Path ?? item.ItemId,
                link = new
                {
                    url = permission.Link.WebUrl,
                    type = permission.Link.Type ?? linkType,
                    scope = permission.Link.Scope ?? linkScope,
                    expires = permission.ExpirationDateTime,
                },
                permissionId = permission.Id,
                reusedExisting = status == HttpStatusCode.OK,
            }, ToolJson.Options);
        });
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
