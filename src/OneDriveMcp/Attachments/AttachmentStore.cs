using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace OneDriveMcp.Attachments;

/// <summary>The <c>Attachments</c> configuration section.</summary>
public sealed class AttachmentOptions
{
    public const string SectionName = "Attachments";

    /// <summary>
    /// Where staged files are written, in a subfolder the store owns. Only this server uses it; the
    /// container mounts an emptyDir.
    /// </summary>
    public string? Directory { get; set; }

    public TimeSpan TimeToLive { get; set; } = TimeSpan.FromMinutes(30);

    public long MaxFileBytes { get; set; } = 256L * 1024 * 1024;

    public long MaxTotalBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>The store's own subfolder, so clearing it can't touch anything else in <see cref="Directory"/>.</summary>
    public string ResolveDirectory() =>
        Path.Combine(
            string.IsNullOrWhiteSpace(Directory) ? Path.GetTempPath() : Directory,
            "onedrive-mcp-staging");
}

public sealed record StagedAttachment(string Id, string Name, string? ContentType, long Size, DateTimeOffset ExpiresAt, string FilePath);

public enum StageFailure { None, TooLarge, StoreFull }

/// <summary>
/// Files staged over HTTP for a later <c>upload_file</c>, kept on disk with a time-to-live.
/// The index is in memory: a restart forgets staged files and deletes them.
/// </summary>
public sealed class AttachmentStore
{
    private readonly ConcurrentDictionary<string, StagedAttachment> _entries = new(StringComparer.Ordinal);
    private readonly AttachmentOptions _options;
    private readonly TimeProvider _time;
    private readonly string _directory;
    private long _totalBytes;

    public AttachmentStore(IOptions<AttachmentOptions> options, TimeProvider time)
    {
        _options = options.Value;
        _time = time;
        _directory = _options.ResolveDirectory();

        // Anything here is from a previous run, whose index is gone.
        if (System.IO.Directory.Exists(_directory))
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*.bin"))
                TryDeleteFile(file);
        }
        System.IO.Directory.CreateDirectory(_directory);
    }

    public long MaxFileBytes => _options.MaxFileBytes;

    /// <summary>Copies <paramref name="content"/> to disk, enforcing the per-file and total caps.</summary>
    public async Task<(StagedAttachment? Entry, StageFailure Failure)> StageAsync(
        string? name, string? contentType, Stream content, CancellationToken cancellationToken)
    {
        var id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        var path = Path.Combine(_directory, id + ".bin");
        long written = 0;
        var failure = StageFailure.None;

        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    if (written + read > _options.MaxFileBytes)
                    {
                        failure = StageFailure.TooLarge;
                        break;
                    }
                    if (Interlocked.Add(ref _totalBytes, read) > _options.MaxTotalBytes)
                    {
                        Interlocked.Add(ref _totalBytes, -read);
                        failure = StageFailure.StoreFull;
                        break;
                    }
                    written += read;
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
        }
        catch
        {
            Interlocked.Add(ref _totalBytes, -written);
            TryDeleteFile(path);
            throw;
        }

        if (failure != StageFailure.None)
        {
            Interlocked.Add(ref _totalBytes, -written);
            TryDeleteFile(path);
            return (null, failure);
        }

        var entry = new StagedAttachment(
            id,
            SafeName(name) ?? id,
            string.IsNullOrWhiteSpace(contentType) ? null : contentType,
            written,
            _time.GetUtcNow() + _options.TimeToLive,
            path);
        _entries[id] = entry;
        return (entry, StageFailure.None);
    }

    /// <summary>The entry, unless it is unknown or expired.</summary>
    public StagedAttachment? Find(string id)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return null;
        if (entry.ExpiresAt > _time.GetUtcNow())
            return entry;
        Remove(id);
        return null;
    }

    public bool Remove(string id)
    {
        if (!_entries.TryRemove(id, out var entry))
            return false;
        Interlocked.Add(ref _totalBytes, -entry.Size);
        TryDeleteFile(entry.FilePath);
        return true;
    }

    public int RemoveExpired()
    {
        var now = _time.GetUtcNow();
        var removed = 0;
        foreach (var (id, entry) in _entries)
            if (entry.ExpiresAt <= now && Remove(id))
                removed++;

        // Files whose delete failed earlier (still open on Windows) are no longer indexed; retry them
        // once they are older than the time-to-live. A file still being staged keeps getting written,
        // so it never looks that old.
        foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*.bin"))
        {
            if (!_entries.ContainsKey(Path.GetFileNameWithoutExtension(file))
                && File.GetLastWriteTimeUtc(file) + _options.TimeToLive <= now.UtcDateTime)
                TryDeleteFile(file);
        }
        return removed;
    }

    /// <summary>The last path segment of a client-supplied name, or null if nothing usable is left.</summary>
    internal static string? SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var last = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        return string.IsNullOrEmpty(last) || last is "." or ".." ? null : last;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // A reader still has it open; eviction will try again.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Deletes expired staged files every minute.</summary>
internal sealed class AttachmentEvictionService(AttachmentStore store, ILogger<AttachmentEvictionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var removed = store.RemoveExpired();
            if (removed > 0)
                logger.LogInformation("Removed {Count} expired staged attachments", removed);
        }
    }
}
