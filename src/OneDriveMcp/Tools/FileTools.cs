using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OneDriveMcp.Accounts;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tools;

/// <summary>The <c>Download</c> configuration section.</summary>
public sealed class DownloadOptions
{
    public const string SectionName = "Download";

    /// <summary>Largest file <c>download_file</c> returns inline as an embedded resource.</summary>
    public long InlineMaxBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>Largest file <c>read_text_file</c> returns as text.</summary>
    public long TextMaxBytes { get; set; } = 256 * 1024;
}

[McpServerToolType]
public sealed class FileTools(AccountResolver accounts, GraphClient graph, IOptions<DownloadOptions> options)
{
    private static readonly FileExtensionContentTypeProvider MimeTypes = new();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly DownloadOptions _options = options.Value;

    [McpServerTool(Name = "read_text_file", Title = "Read a OneDrive text file",
        ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Returns the content of a small text file in OneDrive (Markdown, plain text, JSON, CSV, code " +
        "and the like) as text, for you to read. Word, Excel, PDF, images and other binary files " +
        "are refused; use download_file to save those for the host instead.")]
    public Task<string> ReadTextFile(
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(DriveTools.PathDescription)] string? path = null,
        [Description(DriveTools.ItemIdDescription)] string? itemId = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var file = await GetFileAsync(name, item, cancellationToken);
            var mime = MimeTypeOf(file);
            if (IsKnownBinary(mime))
                throw new McpException(
                    $"{file.Name} is {mime}, not text. Use download_file to save it for the host.");
            if (file.Size > _options.TextMaxBytes)
                throw new McpException(
                    $"{file.Name} is {file.Size:N0} bytes, over read_text_file's {_options.TextMaxBytes:N0}-byte limit. " +
                    "Use download_file to save it for the host instead.");

            var bytes = await graph.DownloadAsync(name, ItemAddress.From(null, file.Id), _options.TextMaxBytes, cancellationToken);
            return DecodeText(bytes)
                ?? throw new McpException($"{file.Name} is not valid text. Use download_file to save it for the host.");
        });
    }

    [McpServerTool(Name = "download_file", Title = "Download a OneDrive file",
        ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Downloads a file from OneDrive and returns it to the host as an embedded file, which the " +
        "host saves; the file's bytes do not enter your context. Use it for any file you need as a " +
        "file (to attach, convert or process), including Word, Excel, PDF and images. To read a small " +
        "text file yourself, use read_text_file. Files over 25 MiB are refused for now.")]
    public Task<CallToolResult> DownloadFile(
        [Description(DriveTools.AccountDescription)] string? account = null,
        [Description(DriveTools.PathDescription)] string? path = null,
        [Description(DriveTools.ItemIdDescription)] string? itemId = null,
        CancellationToken cancellationToken = default)
    {
        var name = accounts.Resolve(account);
        var item = ItemAddress.From(path, itemId);

        return ToolErrors.RunAsync(name, item, async () =>
        {
            var file = await GetFileAsync(name, item, cancellationToken);
            if (file.Size > _options.InlineMaxBytes)
                throw new McpException(
                    $"{file.Name} is {file.Size:N0} bytes, over download_file's {_options.InlineMaxBytes:N0}-byte limit. " +
                    "Larger downloads are not supported yet.");

            var bytes = await graph.DownloadAsync(name, ItemAddress.From(null, file.Id), _options.InlineMaxBytes, cancellationToken);
            var mime = MimeTypeOf(file);
            var fileName = file.Name ?? file.Id;

            var summary = JsonSerializer.Serialize(new
            {
                account = name,
                name = fileName,
                id = file.Id,
                path = file.Path,
                size = bytes.LongLength,
                mimeType = mime,
                note = "The file is attached as an embedded resource for the host to save.",
            }, ToolJson.Options);

            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock { Text = summary },
                    new EmbeddedResourceBlock
                    {
                        Resource = BlobResourceContents.FromBytes(
                            bytes,
                            $"onedrive://{name}/items/{Uri.EscapeDataString(file.Id)}/{Uri.EscapeDataString(fileName)}",
                            mime),
                    },
                ],
            };
        });
    }

    private async Task<DriveItem> GetFileAsync(string account, ItemAddress item, CancellationToken cancellationToken)
    {
        var found = await graph.GetJsonAsync<DriveItem>(
            account, $"{item.ItemUrl}?$select={DriveTools.ListSelect}", cancellationToken);
        if (!found.IsFile)
            throw new McpException(
                $"{item.Display} is a {found.Kind}, not a file." +
                (found.IsFolder ? " Use list_folder to see what is in it." : ""));
        return found;
    }

    internal static string MimeTypeOf(DriveItem file)
    {
        var mime = file.File?.MimeType;
        if (!string.IsNullOrWhiteSpace(mime) && mime != "application/octet-stream")
            return mime;
        return MimeTypes.TryGetContentType(file.Name ?? "", out var guessed) ? guessed : "application/octet-stream";
    }

    internal static bool IsKnownBinary(string mime) =>
        mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && mime != "image/svg+xml"
        || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
        || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
        || mime.StartsWith("font/", StringComparison.OrdinalIgnoreCase)
        || mime is "application/pdf" or "application/zip" or "application/x-zip-compressed"
            or "application/gzip" or "application/x-7z-compressed" or "application/msword"
            or "application/vnd.ms-excel" or "application/vnd.ms-powerpoint" or "application/onenote"
        || mime.StartsWith("application/vnd.openxmlformats-officedocument.", StringComparison.OrdinalIgnoreCase)
        || mime.StartsWith("application/vnd.ms-", StringComparison.OrdinalIgnoreCase)
        || mime.StartsWith("application/vnd.oasis.opendocument.", StringComparison.OrdinalIgnoreCase);

    /// <summary>UTF-8 (with or without BOM) or UTF-16 with a BOM; null if the bytes aren't text.</summary>
    internal static string? DecodeText(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            return Encoding.Unicode.GetString(span[2..]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            return Encoding.BigEndianUnicode.GetString(span[2..]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            span = span[3..];
        if (span.Contains((byte)0))
            return null;

        try
        {
            return StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
