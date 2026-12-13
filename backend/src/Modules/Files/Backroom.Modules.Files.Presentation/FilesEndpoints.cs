using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Backroom.BuildingBlocks.Application.Accounts;
using Backroom.BuildingBlocks.Presentation.Errors;
using Backroom.BuildingBlocks.Presentation.Organizations;
using Backroom.Modules.Files.Application.Tabs;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Permissions.Contracts;

namespace Backroom.Modules.Files.Presentation;

public static class FilesEndpoints
{
    /// <summary>The feature flag that turns on the file endpoints (docs/contracts/phase-2.md, "Decisions", 27).</summary>
    public const string FilesFlag = "Features:Files";

    /// <summary>A name of 255 characters (a few bytes each, more when JSON escapes them), a content type and ids.</summary>
    private const long MaxStartRequestBytes = 8 * 1024;

    public static IEndpointRouteBuilder MapFilesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/files/uploads", StartUploadAsync)
            .InOrganization()
            .RequirePermission(SystemRoles.FilesUpload)
            .WithMetadata(new RequestSizeLimitAttribute(MaxStartRequestBytes));
        // The uploader only; the service answers 404 to anyone else.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/files/{fileId:guid}/complete", CompleteAsync)
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(1024));
        // Access is checked again on every request; the signed URL is valid for 60 seconds.
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/files/{fileId:guid}/download", DownloadAsync).InOrganization();
        // The uploader, or a moderator for an attached file of a public channel (the service decides); refused and unknown both answer 404.
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/files/{fileId:guid}", DeleteAsync).InOrganization();
        // The conversation's Files tab (behind Features:Attachments): read access as for history, newest first, keyset-paged.
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/files", ListConversationFilesAsync).InOrganization();

        return endpoints;
    }

    /// <summary>
    /// <c>GET .../files/{fileId}/thumbnails/{size}</c> (size 64 or 360; docs/contracts/phase-2.md, flow 6, step 5), behind <c>Features:Attachments</c> like the thumbnails themselves (the host decides). The same
    /// access check as the download on every request and the same answers (<c>302</c>, or <c>200 { url, expiresAt }</c> for <c>Accept: application/json</c>); the URL shows an inline <c>image/webp</c>. An unknown size, a
    /// file that is not available to the caller and a file without that thumbnail all answer <c>404 files.not_found</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapFileThumbnailEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/files/{fileId:guid}/thumbnails/{size:int}", ThumbnailAsync).InOrganization();
        return endpoints;
    }

    private static async Task<IResult> StartUploadAsync(StartUploadRequest request, ICurrentAccount account, FileService files, CancellationToken cancellationToken)
    {
        var outcome = await files.StartAsync(account.AccountId, request.ConversationId, request.Name, request.Size, request.ContentType, cancellationToken);
        if (outcome.Upload is { } upload)
        {
            return TypedResults.Created(
                (string?)null,
                new StartUploadResponse(
                    upload.FileId, upload.UploadUrl, "PUT", upload.Headers, upload.ExpiresAt,
                    upload.Usage is { QuotaBytes: { } quota } usage ? new QuotaUsageResponse(usage.UsedBytes, quota) : null));
        }

        // 409 files.quota_exceeded carries the counted bytes and the quota, so the client can say how full the organization is.
        if (outcome.Refused is { } refused)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                detail: outcome.Error!.Description,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [ErrorResults.CodeExtension] = outcome.Error.Code,
                    ["usedBytes"] = refused.UsedBytes,
                    ["quotaBytes"] = refused.QuotaBytes,
                });
        }

        return outcome.Error!.ToProblem();
    }

    private static async Task<IResult> CompleteAsync(Guid fileId, ICurrentAccount account, FileService files, CancellationToken cancellationToken)
    {
        var result = await files.CompleteAsync(account.AccountId, fileId, cancellationToken);
        return result.ToHttpResult(file => TypedResults.Ok(new FileResponse(
            file.Id, file.ConversationId, file.Name, file.Size, file.DetectedType ?? file.DeclaredType, FileKindNames.Of(file.Kind), file.Status == Application.Uploads.FileStatus.Ready ? "ready" : "scanning", file.CreatedAt)));
    }

    private static async Task<IResult> DeleteAsync(Guid fileId, ICurrentAccount account, FileService files, CancellationToken cancellationToken) =>
        (await files.DeleteAsync(account.AccountId, fileId, cancellationToken)).ToHttpResult();

    private static async Task<IResult> ListConversationFilesAsync(
        Guid conversationId, string? kind, string? sharedBy, string? before, int? limit, ICurrentAccount account, ConversationFileService tab, CancellationToken cancellationToken)
    {
        var result = await tab.ListAsync(account.AccountId, conversationId, kind, sharedBy, before, limit, cancellationToken);
        return result.ToHttpResult(page => TypedResults.Ok(new FileTabResponse(
            [.. page.Items.Select(item => new FileTabItemResponse(item.FileId, item.Name, item.Size, item.Kind, item.HasThumbnail, item.SharedBy, item.MessageId, item.CreatedAt, item.ThreadId, item.RootMessageId))], page.Next)));
    }

    private static async Task<IResult> DownloadAsync(Guid fileId, HttpRequest request, ICurrentAccount account, FileService files, CancellationToken cancellationToken) =>
        Signed(await files.DownloadAsync(account.AccountId, fileId, cancellationToken), request);

    private static async Task<IResult> ThumbnailAsync(Guid fileId, int size, HttpRequest request, ICurrentAccount account, FileService files, CancellationToken cancellationToken) =>
        Signed(await files.ThumbnailAsync(account.AccountId, fileId, size, cancellationToken), request);

    private static IResult Signed(Backroom.BuildingBlocks.Domain.Errors.Result<FileDownload> result, HttpRequest request)
    {
        // A client that asks for JSON fetches the object itself (a browser script cannot follow a cross-origin redirect to the store); everyone else is redirected.
        var json = request.GetTypedHeaders().Accept.Any(type => type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) && type.Quality is null or > 0);
        return result.ToHttpResult(download => json ? new SignedUrlJson(download.Url, download.ExpiresAt) : new SignedUrlRedirect(download.Url));
    }
}
