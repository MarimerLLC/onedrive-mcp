using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

/// <summary>What tools return for an item. Nulls are left out of the JSON.</summary>
internal sealed record ItemSummary(
    string Name,
    string Id,
    string Kind,
    string? Path,
    long? Size,
    DateTimeOffset? Modified,
    string? MimeType,
    int? ChildCount)
{
    public static ItemSummary From(DriveItem item) => new(
        item.Name ?? "",
        item.Id,
        item.Kind,
        item.Path,
        item.Size,
        item.LastModifiedDateTime,
        item.File?.MimeType,
        item.Folder?.ChildCount);
}

/// <summary><see cref="ItemSummary"/> plus what <c>get_item</c> adds.</summary>
internal sealed record ItemDetails(
    string Name,
    string Id,
    string Kind,
    string? Path,
    long? Size,
    DateTimeOffset? Created,
    DateTimeOffset? Modified,
    string? MimeType,
    int? ChildCount,
    string? ParentId,
    string? WebUrl)
{
    public static ItemDetails From(DriveItem item) => new(
        item.Name ?? "",
        item.Id,
        item.Kind,
        item.Path,
        item.Size,
        item.CreatedDateTime,
        item.LastModifiedDateTime,
        item.File?.MimeType,
        item.Folder?.ChildCount,
        item.ParentReference?.Id,
        item.WebUrl);
}
