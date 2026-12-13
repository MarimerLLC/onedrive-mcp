using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OneDriveMcp.Accounts;
using OneDriveMcp.Attachments;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

/// <summary>One file for <c>upload_file</c>.</summary>
public sealed class UploadFileArg
{
    [Description("Name for the file in OneDrive. Required with base64Content; with attachmentId it defaults to the staged file's name.")]
    public string? Name { get; set; }

    [Description("The file's bytes, base64-encoded. For small files only.")]
    public string? Base64Content { get; set; }

    [Description("ID returned by this server's POST /attachments, for larger files. Used up by the upload.")]
    public string? AttachmentId { get; set; }

    [Description("A local file path, only for hosts that replace it with base64Content or attachmentId before the call (RockBot's attachment gateway does). This server can't read local paths.")]
    public string? Path { get; set; }
}

[McpServerToolType]
public sealed class WriteTools(
    AccountResolver accounts,
    GraphClient graph,
    AttachmentStore attachments,
    IOptions<UploadOptions> uploadOptions,
    IOptions<GraphRetryOptions> retryOptions)
{
    private const string ConflictDescription =
        "What to do if an item with the same name exists: 'fail' (default), 'replace' or 'rename'.";

    private readonly UploadOptions _upload = uploadOptions.Value;
    private readonly GraphRetryOptions _retry = retryOptions.Value;

    [McpServerTool(Name = "upload_file", Title = "Upload files to OneDrive",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Uploads one or more files into a OneDrive folder. Each item in 'files' gives the bytes as " +
        "base64Content (small files) or attachmentId (larger files staged with this server's " +
        "POST /attachments). If your host turns local file paths into file bytes, as RockBot does, " +
        "pass { \"path\": \"<local path>\" } items instead. Existing files are not overwritten unless " +
        "conflictBehavior is 'replace'; OneDrive keeps their previous versions.")]
    public async Task<string> UploadFile(
        [Description("The files to upload.")] List<UploadFileArg> files,
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description("Destination folder's OneDrive path, for example '/Documents/Reports'. Leave out (with folderId) for the drive root.")] string? folder = null,
        [Description("Destination folder's item ID, instead of 'folder'.")] string? folderId = null,
        [Description(ConflictDescription)] string conflictBehavior = "fail",
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var destination = ItemAddress.From(folder, folderId, defaultToRoot: true);
        var conflict = ValidateConflict(conflictBehavior);
        if (files is not { Count: > 0 })
            throw new McpException("'files' needs at least one file.");

        // Check every item before uploading any, so a bad item doesn't leave a partial upload.
        var plan = files.Select((file, i) => Plan(file, i)).ToList();
        var reused = plan.Where(p => p.StagedId is not null).GroupBy(p => p.StagedId).FirstOrDefault(g => g.Count() > 1);
        if (reused is not null)
            throw new McpException($"attachmentId '{reused.Key}' appears more than once; each staged file can be uploaded once.");

        var uploaded = new List<ItemSummary>();
        foreach (var (fileName, open, staged) in plan)
        {
            try
            {
                var item = await ToolErrors.RunAsync(name, destination, async () =>
                {
                    await using var stream = open();
                    return await graph.UploadAsync(
                        name, destination.ChildUrl(fileName), stream, stream.Length, conflict, cancellationToken);
                }, conflictAt: destination);
                uploaded.Add(ItemSummary.From(item));
                if (staged is not null)
                    attachments.Remove(staged);
            }
            catch (McpException ex) when (uploaded.Count > 0)
            {
                throw new McpException(
                    $"Uploaded {string.Join(", ", uploaded.Select(u => u.Name))}, then {fileName} failed: {ex.Message}", ex);
            }
        }

        return JsonSerializer.Serialize(new { account = name, uploaded }, ToolJson.Options);
    }

    private (string Name, Func<Stream> Open, string? StagedId) Plan(UploadFileArg file, int index)
    {
        var label = $"files[{index}]";
        if (!string.IsNullOrWhiteSpace(file.Path))
            throw new McpException(
                $"{label} has a local 'path', which this server can't read. Send the file as base64Content, " +
                "or stage it with POST /attachments and send its attachmentId.");

        var hasInline = !string.IsNullOrEmpty(file.Base64Content);
        var hasStaged = !string.IsNullOrWhiteSpace(file.AttachmentId);
        if (hasInline == hasStaged)
            throw new McpException($"{label} must set exactly one of 'base64Content' or 'attachmentId'.");

        if (hasInline)
        {
            if (string.IsNullOrWhiteSpace(file.Name))
                throw new McpException($"{label}.name is required with base64Content.");
            var fileName = ItemAddress.ValidateName(file.Name);
            if ((long)file.Base64Content!.Length * 3 / 4 > _upload.InlineMaxBytes + 2)
                throw new McpException(
                    $"{label} is over the {_upload.InlineMaxBytes:N0}-byte limit for base64Content. Stage it with POST /attachments instead.");
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(file.Base64Content);
            }
            catch (FormatException)
            {
                throw new McpException($"{label}.base64Content is not valid base64.");
            }
            return (fileName, () => new MemoryStream(bytes, writable: false), null);
        }

        var entry = attachments.Find(file.AttachmentId!.Trim())
            ?? throw new McpException(
                $"{label}.attachmentId '{file.AttachmentId}' is unknown, expired or already used. Stage the file again.");
        var stagedName = ItemAddress.ValidateName(string.IsNullOrWhiteSpace(file.Name) ? entry.Name : file.Name);
        return (stagedName, () => File.OpenRead(entry.FilePath), entry.Id);
    }

    [McpServerTool(Name = "write_text_file", Title = "Write a OneDrive text file",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Creates a text file in OneDrive (Markdown, plain text, JSON, CSV and the like) from a string, " +
        "saved as UTF-8. Missing parent folders are not created; use create_folder first. To change " +
        "an existing file, pass conflictBehavior 'replace'; OneDrive keeps the previous version.")]
    public Task<string> WriteTextFile(
        [Description("OneDrive path of the file, including its name, for example '/Notes/todo.md'.")] string path,
        [Description("The file's text.")] string content,
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(ConflictDescription)] string conflictBehavior = "fail",
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var (parent, fileName) = ItemAddress.From(path, null).SplitParent();
        var conflict = ValidateConflict(conflictBehavior);
        var bytes = Encoding.UTF8.GetBytes(content ?? "");
        if (bytes.LongLength > _upload.InlineMaxBytes)
            throw new McpException($"The text is over the {_upload.InlineMaxBytes:N0}-byte limit.");

        return ToolErrors.RunAsync(name, ItemAddress.From(path, null), async () =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var item = await graph.UploadAsync(name, parent.ChildUrl(fileName), stream, bytes.LongLength, conflict, cancellationToken);
            return JsonSerializer.Serialize(new { account = name, written = ItemSummary.From(item) }, ToolJson.Options);
        }, conflictAt: parent);
    }

    [McpServerTool(Name = "create_folder", Title = "Create a OneDrive folder",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Creates a folder in OneDrive, along with any missing parent folders. A folder that already " +
        "exists is left as it is, so this is safe to repeat.")]
    public Task<string> CreateFolder(
        [Description("OneDrive path of the folder, for example '/Projects/2027/Drafts'.")] string path,
        [Description(DriveTools.AccountDescription)] string? account = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var target = ItemAddress.From(path, null);
        if (target.Path == "/")
            throw new McpException("The drive root always exists; give the path of the folder to create.");

        return ToolErrors.RunAsync(name, target, async () =>
        {
            var current = ItemAddress.Root;
            DriveItem? folder = null;
            var created = new List<string>();
            foreach (var segment in target.Path!.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = ItemAddress.From($"{current.Path!.TrimEnd('/')}/{segment}", null);
                folder = await TryGetAsync(name, next, cancellationToken);
                if (folder is null)
                {
                    try
                    {
                        folder = await graph.SendJsonAsync<DriveItem>(name, HttpMethod.Post, current.Relation("children"),
                            new Dictionary<string, object>
                            {
                                ["name"] = segment,
                                ["folder"] = new Dictionary<string, object>(),
                                ["@microsoft.graph.conflictBehavior"] = "fail",
                            }, cancellationToken)
                            ?? throw new GraphException(System.Net.HttpStatusCode.BadGateway, null, "Graph returned no folder.");
                        created.Add(next.Path!);
                    }
                    catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.Conflict)
                    {
                        // Created by someone else since the check; use whatever is there now.
                        folder = await TryGetAsync(name, next, cancellationToken);
                        if (folder is null)
                            throw;
                    }
                }

                if (!folder.IsFolder)
                {
                    throw new McpException($"'{next.Path}' already exists and is a {folder.Kind}, not a folder.");
                }
                current = next;
            }

            return JsonSerializer.Serialize(new
            {
                account = name,
                folder = ItemSummary.From(folder!) with { Path = target.Path },
                created,
            }, ToolJson.Options);
        });
    }

    [McpServerTool(Name = "move_item", Title = "Move or rename a OneDrive item",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Moves a OneDrive file or folder to another folder, renames it, or both. Give the item by " +
        "'path' or 'itemId', and at least one of the destination folder or 'newName'. An existing " +
        "item at the destination is not overwritten unless conflictBehavior is 'replace'.")]
    public Task<string> MoveItem(
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(DriveTools.PathDescription)] string? path = null,
        [Description(DriveTools.ItemIdDescription)] string? itemId = null,
        [Description("Destination folder's OneDrive path. Leave out to keep the item where it is.")] string? destinationFolder = null,
        [Description("Destination folder's item ID, instead of 'destinationFolder'.")] string? destinationFolderId = null,
        [Description("New name. Leave out to keep the current name.")] string? newName = null,
        [Description(ConflictDescription)] string conflictBehavior = "fail",
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);
        var moving = !string.IsNullOrWhiteSpace(destinationFolder) || !string.IsNullOrWhiteSpace(destinationFolderId);
        var renaming = !string.IsNullOrWhiteSpace(newName);
        if (!moving && !renaming)
            throw new McpException("Give a destination folder ('destinationFolder' or 'destinationFolderId'), a 'newName', or both.");
        if (item.Path == "/")
            throw new McpException("The drive root can't be moved or renamed.");
        var conflict = ValidateConflict(conflictBehavior);
        var finalName = renaming ? ItemAddress.ValidateName(newName) : null;
        var destination = moving ? ItemAddress.From(destinationFolder, destinationFolderId) : null;

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var patch = new Dictionary<string, object>();
            if (finalName is not null)
                patch["name"] = finalName;
            if (destination is not null)
            {
                var folder = await RequireFolderAsync(name, destination, cancellationToken);
                patch["parentReference"] = new Dictionary<string, object> { ["id"] = folder.Id };
            }

            var moved = await graph.SendJsonAsync<DriveItem>(name, HttpMethod.Patch,
                $"{item.ItemUrl}?@microsoft.graph.conflictBehavior={conflict}", patch, cancellationToken);
            return JsonSerializer.Serialize(new { account = name, moved = ItemSummary.From(moved!) }, ToolJson.Options);
        }, conflictAt: destination ?? ParentOf(item));
    }

    [McpServerTool(Name = "copy_item", Title = "Copy a OneDrive item",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Copies a OneDrive file or folder into a folder, optionally under a new name. OneDrive copies " +
        "in the background; this waits up to 30 seconds and returns the new item, or reports that the " +
        "copy is still running (check the destination with list_folder later).")]
    public Task<string> CopyItem(
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(DriveTools.PathDescription)] string? path = null,
        [Description(DriveTools.ItemIdDescription)] string? itemId = null,
        [Description("Destination folder's OneDrive path. Leave out (with destinationFolderId) to copy into the same folder, which needs a newName.")] string? destinationFolder = null,
        [Description("Destination folder's item ID, instead of 'destinationFolder'.")] string? destinationFolderId = null,
        [Description("Name for the copy. Leave out to keep the original name.")] string? newName = null,
        [Description(ConflictDescription)] string conflictBehavior = "fail",
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);
        var conflict = ValidateConflict(conflictBehavior);
        var finalName = string.IsNullOrWhiteSpace(newName) ? null : ItemAddress.ValidateName(newName);
        var hasDestination = !string.IsNullOrWhiteSpace(destinationFolder) || !string.IsNullOrWhiteSpace(destinationFolderId);
        if (!hasDestination && finalName is null)
            throw new McpException("Copying into the same folder needs a 'newName'.");

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var source = await graph.GetJsonAsync<DriveItem>(name, $"{item.ItemUrl}?$select=id,name,parentReference", cancellationToken);
            var folder = hasDestination
                ? await RequireFolderAsync(name, ItemAddress.From(destinationFolder, destinationFolderId), cancellationToken)
                : null;
            var parentId = folder?.Id ?? source.ParentReference?.Id
                ?? throw new McpException("The drive root can't be copied.");
            var driveId = folder?.ParentReference?.DriveId ?? source.ParentReference?.DriveId;

            var parentReference = new Dictionary<string, object> { ["id"] = parentId };
            if (driveId is not null)
                parentReference["driveId"] = driveId;
            var body = new Dictionary<string, object> { ["parentReference"] = parentReference };
            if (finalName is not null)
                body["name"] = finalName;

            var monitor = await graph.StartAsyncOperationAsync(
                name, $"{item.Relation("copy")}?@microsoft.graph.conflictBehavior={conflict}", body, cancellationToken);

            var deadline = DateTimeOffset.UtcNow + _retry.OperationWait;
            while (true)
            {
                var status = await graph.GetOperationStatusAsync(monitor, cancellationToken);
                if (string.Equals(status.Status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    // Without the new item's ID, find the copy by name in its folder.
                    var copyUrl = status.ResourceId is { } id
                        ? ItemAddress.From(null, id).ItemUrl
                        : ItemAddress.From(null, parentId).ChildUrl(finalName ?? source.Name ?? "");
                    var copy = await graph.GetJsonAsync<DriveItem>(
                        name, $"{copyUrl}?$select={DriveTools.ListSelect}", cancellationToken);
                    return JsonSerializer.Serialize(new { account = name, copied = ItemSummary.From(copy) }, ToolJson.Options);
                }
                if (string.Equals(status.Status, "failed", StringComparison.OrdinalIgnoreCase))
                    throw new McpException(
                        $"OneDrive could not copy {item.Display}: {status.Error?.Message ?? status.Error?.Code ?? "no reason given"}.");
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    return JsonSerializer.Serialize(new
                    {
                        account = name,
                        status = "inProgress",
                        percentComplete = status.PercentageComplete,
                        note = "OneDrive is still copying. Check the destination folder with list_folder later.",
                    }, ToolJson.Options);
                }
                await _retry.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }, conflictAt: hasDestination ? ItemAddress.From(destinationFolder, destinationFolderId) : ParentOf(item));
    }

    [McpServerTool(Name = "delete_item", Title = "Delete a OneDrive item",
        ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Deletes a OneDrive file or folder, with everything in it. It goes to the OneDrive recycle " +
        "bin, where it can be restored for a while. Give it by 'path' or 'itemId'.")]
    public Task<string> DeleteItem(
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(DriveTools.PathDescription)] string? path = null,
        [Description(DriveTools.ItemIdDescription)] string? itemId = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);
        if (item.Path == "/")
            throw new McpException("The drive root can't be deleted.");

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var found = await graph.GetJsonAsync<DriveItem>(name, $"{item.ItemUrl}?$select=id,name,root,parentReference", cancellationToken);
            if (found.Root is not null)
                throw new McpException("The drive root can't be deleted.");
            await graph.SendJsonAsync<object>(name, HttpMethod.Delete, item.ItemUrl, null, cancellationToken);
            return JsonSerializer.Serialize(new
            {
                account = name,
                deleted = new { name = found.Name, id = found.Id, path = found.Path },
                note = "Moved to the OneDrive recycle bin.",
            }, ToolJson.Options);
        });
    }

    private async Task<DriveItem?> TryGetAsync(string account, ItemAddress item, CancellationToken cancellationToken)
    {
        try
        {
            return await graph.GetJsonAsync<DriveItem>(account, $"{item.ItemUrl}?$select={DriveTools.ListSelect}", cancellationToken);
        }
        catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<DriveItem> RequireFolderAsync(string account, ItemAddress folder, CancellationToken cancellationToken)
    {
        var found = await TryGetAsync(account, folder, cancellationToken)
            ?? throw new McpException($"The destination folder {folder.Display} doesn't exist. Create it with create_folder first.");
        if (!found.IsFolder && found.Root is null)
            throw new McpException($"The destination {folder.Display} is a {found.Kind}, not a folder.");
        return found;
    }

    /// <summary>The folder a path-addressed item is in; null for an item ID, whose folder isn't known.</summary>
    private static ItemAddress? ParentOf(ItemAddress item) =>
        item.Path is { } path && path != "/" ? item.SplitParent().Parent : null;

    private static string ValidateConflict(string? conflictBehavior) =>
        conflictBehavior?.Trim().ToLowerInvariant() switch
        {
            null or "" or "fail" => "fail",
            "replace" => "replace",
            "rename" => "rename",
            _ => throw new McpException("'conflictBehavior' must be 'fail', 'replace' or 'rename'."),
        };
}
