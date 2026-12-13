using ModelContextProtocol;

namespace OneDriveMcp.Graph;

/// <summary>
/// An item in the signed-in user's drive, given by OneDrive path or by item ID, turned into a Graph
/// URL relative to <c>https://graph.microsoft.com/v1.0/</c>.
/// </summary>
public sealed class ItemAddress
{
    private static readonly char[] InvalidNameChars = ['"', '*', ':', '<', '>', '?', '|'];

    private ItemAddress(string? path, string? itemId)
    {
        Path = path;
        ItemId = itemId;
    }

    /// <summary>Normalized path (<c>/</c> for the root), when addressed by path.</summary>
    public string? Path { get; }

    public string? ItemId { get; }

    public static ItemAddress Root { get; } = new("/", null);

    /// <summary>How the caller named it, for messages.</summary>
    public string Display => ItemId is not null ? $"item '{ItemId}'" : $"'{Path}'";

    /// <summary>
    /// From a tool's <c>path</c> and <c>itemId</c> arguments. Exactly one may be given; with neither,
    /// <paramref name="defaultToRoot"/> decides between the root and an error.
    /// </summary>
    /// <exception cref="McpException">Both given, neither given, or the path is not valid.</exception>
    public static ItemAddress From(string? path, string? itemId, bool defaultToRoot = false)
    {
        var hasPath = !string.IsNullOrWhiteSpace(path);
        var hasId = !string.IsNullOrWhiteSpace(itemId);

        if (hasPath && hasId)
            throw new McpException("Give either 'path' or 'itemId', not both.");
        if (hasId)
        {
            var id = itemId!.Trim();
            if (id.Any(c => c is '/' or '\\' or '?' or '#' or ':' || char.IsWhiteSpace(c)))
                throw new McpException($"'{itemId}' is not an item ID. Item IDs come from list_folder, get_item or search.");
            return new ItemAddress(null, id);
        }
        if (hasPath)
            return new ItemAddress(NormalizePath(path!), null);
        if (defaultToRoot)
            return Root;
        throw new McpException("Give the item's OneDrive 'path' (for example '/Documents/report.docx') or its 'itemId'.");
    }

    /// <summary>
    /// <c>/</c>-separated, starting with <c>/</c>, no trailing <c>/</c>. Backslashes count as
    /// separators; <c>.</c>, <c>..</c> and characters OneDrive doesn't allow in names are refused.
    /// </summary>
    public static string NormalizePath(string path)
    {
        var segments = path.Trim().Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                throw new McpException($"'{path}' uses '{segment}'. Give the full path from the drive root, for example '/Documents/Reports'.");
            if (segment.IndexOfAny(InvalidNameChars) >= 0)
                throw new McpException($"'{path}' contains a character OneDrive doesn't allow in names (\" * : < > ? |).");
        }

        return "/" + string.Join('/', segments);
    }

    /// <summary>The item itself, for example <c>me/drive/root:/Documents/a.txt:</c>.</summary>
    public string ItemUrl => ItemId is not null
        ? $"me/drive/items/{Uri.EscapeDataString(ItemId)}"
        : Path == "/"
            ? "me/drive/root"
            : $"me/drive/root:{EncodedPath}:";

    /// <summary>A relation of the item, for example <c>children</c> or <c>content</c>.</summary>
    public string Relation(string name) => ItemId is not null || Path == "/"
        ? $"{ItemUrl}/{name}"
        : $"me/drive/root:{EncodedPath}:/{name}";

    /// <summary>
    /// A child of this folder by name, as a <c>…:/name:</c> address that relations such as
    /// <c>/content</c> can follow. The child need not exist yet.
    /// </summary>
    public string ChildUrl(string name)
    {
        var encoded = Uri.EscapeDataString(ValidateName(name));
        return ItemId is not null
            ? $"me/drive/items/{Uri.EscapeDataString(ItemId)}:/{encoded}:"
            : Path == "/"
                ? $"me/drive/root:/{encoded}:"
                : $"me/drive/root:{EncodedPath}/{encoded}:";
    }

    /// <summary>For a path address: the parent folder and the last segment.</summary>
    /// <exception cref="McpException">Addressed by ID, or the root.</exception>
    public (ItemAddress Parent, string Name) SplitParent()
    {
        if (Path is null || Path == "/")
            throw new McpException("Give the full OneDrive path of the file, including its name, for example '/Notes/todo.md'.");
        var cut = Path.LastIndexOf('/');
        return (cut == 0 ? Root : new ItemAddress(Path[..cut], null), Path[(cut + 1)..]);
    }

    /// <summary>A single item name: no separators, no characters OneDrive forbids, not . or ..</summary>
    public static string ValidateName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new McpException("A file or folder name is required.");
        if (trimmed is "." or ".." || trimmed.IndexOfAny(['/', '\\']) >= 0 || trimmed.IndexOfAny(InvalidNameChars) >= 0)
            throw new McpException($"'{name}' is not a valid OneDrive name. Names can't contain / \\ \" * : < > ? | or be . or ..");
        return trimmed;
    }

    private string EncodedPath => string.Join('/', Path!.Split('/').Select(Uri.EscapeDataString));
}
