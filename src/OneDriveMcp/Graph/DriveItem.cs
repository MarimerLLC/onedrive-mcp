using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneDriveMcp.Graph;

/// <summary>The parts of a Graph <c>driveItem</c> this server reads.</summary>
public sealed class DriveItem
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public long? Size { get; set; }
    public DateTimeOffset? CreatedDateTime { get; set; }
    public DateTimeOffset? LastModifiedDateTime { get; set; }
    public string? WebUrl { get; set; }
    public FileFacet? File { get; set; }
    public FolderFacet? Folder { get; set; }
    public JsonElement? Package { get; set; }
    public JsonElement? Root { get; set; }
    public ItemReference? ParentReference { get; set; }

    public bool IsFolder => Folder is not null;
    public bool IsFile => File is not null;

    public string Kind => this switch
    {
        { Folder: not null } => "folder",
        { File: not null } => "file",
        { Package: not null } => "package",
        _ => "other",
    };

    /// <summary>
    /// The item's path from the drive root (for example <c>/Documents/a.txt</c>), or null when Graph
    /// didn't say where its parent is (search results often leave it out).
    /// </summary>
    public string? Path
    {
        get
        {
            if (Root is not null)
                return "/";
            var parent = ParentReference?.Path;
            if (parent is null || Name is null)
                return null;

            // "/drive/root:" or "/drives/{id}/root:/Documents", percent-encoded on work accounts.
            var marker = parent.IndexOf("root:", StringComparison.Ordinal);
            if (marker < 0)
                return null;
            var parentPath = Uri.UnescapeDataString(parent[(marker + "root:".Length)..]).TrimEnd('/');
            return $"{parentPath}/{Name}";
        }
    }
}

public sealed class FileFacet
{
    public string? MimeType { get; set; }
}

public sealed class FolderFacet
{
    public int? ChildCount { get; set; }
}

public sealed class ItemReference
{
    public string? Id { get; set; }
    public string? DriveId { get; set; }
    public string? Path { get; set; }
}

public sealed class DriveItemPage
{
    public List<DriveItem> Value { get; set; } = [];

    [JsonPropertyName("@odata.nextLink")]
    public string? NextLink { get; set; }
}

internal sealed class GraphErrorEnvelope
{
    public GraphErrorBody? Error { get; set; }
}

internal sealed class GraphErrorBody
{
    public string? Code { get; set; }
    public string? Message { get; set; }
}
