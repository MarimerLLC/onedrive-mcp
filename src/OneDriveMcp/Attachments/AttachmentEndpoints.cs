using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace OneDriveMcp.Attachments;

/// <summary>
/// <c>/attachments</c>: stage a file for <c>upload_file</c>. Same shape as Adjutant's endpoints,
/// which RockBot's attachment gateway already speaks.
/// </summary>
public static class AttachmentEndpoints
{
    public sealed record UploadResponse(string AttachmentId, string Name, string? ContentType, long Size, DateTimeOffset ExpiresAt);

    public static RouteGroupBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/attachments").DisableAntiforgery();
        group.MapPost("/", UploadAsync);
        group.MapGet("/{attachmentId}", Download);
        group.MapDelete("/{attachmentId}", Delete);
        return group;
    }

    private static async Task<IResult> UploadAsync(HttpRequest request, AttachmentStore store, CancellationToken cancellationToken)
    {
        // The multipart body is streamed straight to the store, which enforces its own caps.
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = store.MaxFileBytes + 1024 * 1024;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
        {
            return Results.Problem(
                title: "Multipart form-data required",
                detail: "POST a multipart/form-data body with exactly one file part.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var reader = new MultipartReader(boundary, request.Body);
        StagedAttachment? staged = null;
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.IsFileDisposition())
                continue;

            if (staged is not null)
            {
                store.Remove(staged.Id);
                return Results.Problem(
                    title: "Exactly one file required",
                    detail: "The body has more than one file part.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // filename* is already decoded; plain filename usually arrives quoted ("a b.pdf").
            var name = disposition.FileNameStar.HasValue && disposition.FileNameStar.Length > 0
                ? disposition.FileNameStar.Value
                : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
            var (entry, failure) = await store.StageAsync(name, section.ContentType, section.Body, cancellationToken);
            switch (failure)
            {
                case StageFailure.TooLarge:
                    return Results.Problem(
                        title: "Attachment too large",
                        detail: $"Each file must be {store.MaxFileBytes:N0} bytes or less.",
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                case StageFailure.StoreFull:
                    return Results.Problem(
                        title: "Attachment store full",
                        detail: "Too many staged files are waiting. Try again after some are used or expire.",
                        statusCode: StatusCodes.Status507InsufficientStorage);
            }
            staged = entry;
        }

        if (staged is null)
        {
            return Results.Problem(
                title: "Exactly one file required",
                detail: "The body has no file part.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Created(
            $"/attachments/{staged.Id}",
            new UploadResponse(staged.Id, staged.Name, staged.ContentType, staged.Size, staged.ExpiresAt));
    }

    private static IResult Download(string attachmentId, AttachmentStore store)
    {
        var entry = store.Find(attachmentId);
        return entry is null
            ? NotFound()
            : Results.File(entry.FilePath, entry.ContentType ?? "application/octet-stream", entry.Name);
    }

    private static IResult Delete(string attachmentId, AttachmentStore store) =>
        store.Remove(attachmentId) ? Results.NoContent() : NotFound();

    private static IResult NotFound() => Results.Problem(
        title: "Attachment not found",
        detail: "The attachment ID is unknown, expired, or was already used by upload_file.",
        statusCode: StatusCodes.Status404NotFound);
}
