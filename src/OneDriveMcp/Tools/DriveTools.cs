using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OneDriveMcp.Accounts;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

[McpServerToolType]
public sealed class DriveTools(AccountResolver accounts, GraphClient graph)
{
    internal const string ListSelect = "id,name,size,lastModifiedDateTime,file,folder,package,parentReference";

    internal const string AccountDescription =
        "Account name from list_accounts. May be left out when only one account is configured.";
    internal const string PathDescription =
        "OneDrive path from the drive root, for example '/Documents/Reports'. Not a local disk path.";
    internal const string ItemIdDescription =
        "Item ID from list_folder, get_item or search. Use instead of 'path'.";

    [McpServerTool(Name = "list_folder", Title = "List a OneDrive folder",
        ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists the items in a OneDrive folder: name, id, kind (folder, file or package), path, size, " +
        "last modified time and MIME type. Folders come first. Leave out 'path' and 'itemId' for the " +
        "drive root. When there are more items, the result has a nextPageToken; pass it back as " +
        "'pageToken' with the same account to get the next page.")]
    public Task<string> ListFolder(
        [Description(AccountDescription)] string? account = null,
        [Description(PathDescription + " Leave out for the drive root.")] string? path = null,
        [Description(ItemIdDescription)] string? itemId = null,
        [Description("Items per page, 1 to 200. Default 100.")] int top = 100,
        [Description("nextPageToken from a previous list_folder call.")] string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var folder = pageToken is null ? ItemAddress.From(path, itemId, defaultToRoot: true) : null;
        if (top is < 1 or > 200)
            throw new McpException("'top' must be from 1 to 200.");

        return ToolErrors.RunAsync(name, folder, async () =>
        {
            var url = pageToken is not null
                ? PageToken.Read(pageToken, name, "list_folder")
                : new Uri($"{folder!.Relation("children")}?$top={top}&$select={ListSelect}", UriKind.Relative);

            var page = await graph.GetJsonAsync<DriveItemPage>(name, url, cancellationToken);
            var items = page.Value
                .OrderBy(i => i.IsFolder ? 0 : 1)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(ItemSummary.From);

            return JsonSerializer.Serialize(new
            {
                account = name,
                folder = folder?.Path ?? folder?.ItemId,
                items,
                nextPageToken = PageToken.Create(name, "list_folder", page.NextLink),
            }, ToolJson.Options);
        });
    }

    [McpServerTool(Name = "get_item", Title = "Get OneDrive item details",
        ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Gets one OneDrive item's details: name, id, kind, path, size, created and modified times, " +
        "MIME type, child count for folders, parent id and its web URL. Use it to check that a path " +
        "exists or to turn an item ID from search into a path.")]
    public Task<string> GetItem(
        [Description(AccountDescription)] string? account = null,
        [Description(PathDescription)] string? path = null,
        [Description(ItemIdDescription)] string? itemId = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var found = await graph.GetJsonAsync<DriveItem>(name, item.ItemUrl, cancellationToken);
            return JsonSerializer.Serialize(ItemDetails.From(found), ToolJson.Options);
        });
    }

    [McpServerTool(Name = "search", Title = "Search OneDrive",
        ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Searches one account's OneDrive by file name and content. Returns matching items with their " +
        "id; 'path' is included when OneDrive reports it, otherwise call get_item with the id. " +
        "Results are in OneDrive's relevance order. Use nextPageToken as with list_folder.")]
    public Task<string> Search(
        [Description("Words to search for.")] string query,
        [Description(AccountDescription)] string? account = null,
        [Description("Results per page, 1 to 50. Default 25.")] int top = 25,
        [Description("nextPageToken from a previous search call.")] string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        if (pageToken is null && string.IsNullOrWhiteSpace(query))
            throw new McpException("'query' is required.");
        if (top is < 1 or > 50)
            throw new McpException("'top' must be from 1 to 50.");

        return ToolErrors.RunAsync(name, null, async () =>
        {
            var q = Uri.EscapeDataString(query.Trim().Replace("'", "''"));
            var url = pageToken is not null
                ? PageToken.Read(pageToken, name, "search")
                : new Uri($"me/drive/root/search(q='{q}')?$top={top}&$select={ListSelect}", UriKind.Relative);

            var page = await graph.GetJsonAsync<DriveItemPage>(name, url, cancellationToken);
            return JsonSerializer.Serialize(new
            {
                account = name,
                items = page.Value.Select(ItemSummary.From),
                nextPageToken = PageToken.Create(name, "search", page.NextLink),
            }, ToolJson.Options);
        });
    }
}
