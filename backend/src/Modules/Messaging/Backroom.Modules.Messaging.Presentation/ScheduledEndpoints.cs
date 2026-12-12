using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Backroom.BuildingBlocks.Application.Accounts;
using Backroom.BuildingBlocks.Presentation.Errors;
using Backroom.BuildingBlocks.Presentation.Organizations;
using Backroom.BuildingBlocks.Presentation.Persistence;
using Backroom.Modules.Messaging.Application.Scheduled;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// Scheduled messages and the off-hours check (docs/contracts/phase-2.md, "Server details (step 18)"). Scheduled messages are behind
/// <c>Features:ScheduledMessages</c> and personal: the caller's account comes from the token, never from the request. The recipient hours are behind
/// <c>Features:DirectMessages</c>.
/// </summary>
internal static class ScheduledEndpoints
{
    /// <summary>A body of 32 KB of blocks (or 4,000 characters of text at up to four bytes each in UTF-8), the addressing and a time, plus the JSON around them.</summary>
    private const long MaxRequestBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapScheduledEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/scheduled-messages", ListAsync).InOrganization();
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/scheduled-messages", CreateAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(ScheduledWriteRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/scheduled-messages/{id:guid}", GetAsync).InOrganization();
        endpoints.MapPatch("/api/v1/orgs/{orgId:guid}/scheduled-messages/{id:guid}", UpdateAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(ScheduledWriteRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/scheduled-messages/{id:guid}", DeleteAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(ScheduledWriteRateLimitPolicy.Name);
        // Sends through the regular send path in the request, so it shares the send limit.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/scheduled-messages/{id:guid}/send-now", SendNowAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SendRateLimitPolicy.Name);
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/dms/{conversationId:guid}/recipient-hours", RecipientHoursAsync).InOrganization();
        return endpoints;
    }

    private static async Task<IResult> ListAsync(string? after, int? limit, ICurrentAccount account, ScheduledMessageService service, CancellationToken cancellationToken) =>
        (await service.ListAsync(account.AccountId, after, limit, cancellationToken))
            .ToHttpResult(page => TypedResults.Ok(new ScheduledMessagesResponse([.. page.Items.Select(ToResponse)], page.Next)));

    private static async Task<IResult> CreateAsync(
        CreateScheduledMessageRequest request, ICurrentAccount account, ScheduledMessageService service, CancellationToken cancellationToken) =>
        (await service.CreateAsync(
            account.AccountId,
            new ScheduledMessageService.CreateRequest(
                request.ConversationId, request.ThreadRootMessageId, request.ReplyToMessageId, request.AlsoSendToChannel, request.Text, request.Blocks, request.SendAt, request.Attachments),
            cancellationToken))
            .ToHttpResult(entry => TypedResults.Created((string?)null, ToResponse(entry)));

    private static async Task<IResult> GetAsync(Guid id, ICurrentAccount account, ScheduledMessageService service, CancellationToken cancellationToken) =>
        (await service.GetAsync(account.AccountId, id, cancellationToken)).ToHttpResult(entry => TypedResults.Ok(ToResponse(entry)));

    private static async Task<IResult> UpdateAsync(
        Guid id, UpdateScheduledMessageRequest request, ICurrentAccount account, ScheduledMessageService service, CancellationToken cancellationToken) =>
        (await service.UpdateAsync(account.AccountId, id, new ScheduledMessageService.PatchRequest(request.Text, request.Blocks, request.SendAt, request.Attachments), cancellationToken))
            .ToHttpResult(entry => TypedResults.Ok(ToResponse(entry)));

    private static async Task<IResult> DeleteAsync(Guid id, ICurrentAccount account, ScheduledMessageService service, CancellationToken cancellationToken) =>
        (await service.DeleteAsync(account.AccountId, id, cancellationToken)).ToHttpResult();

    private static async Task<IResult> SendNowAsync(Guid id, ICurrentAccount account, ScheduledMessageService service, CancellationToken cancellationToken) =>
        (await service.SendNowAsync(account.AccountId, id, cancellationToken))
            .ToHttpResult(sent => TypedResults.Ok(new ScheduledSentResponse(sent.ConversationId, sent.MessageId, sent.ThreadId)));

    private static async Task<IResult> RecipientHoursAsync(
        Guid conversationId, ICurrentAccount account, RecipientHoursService service, CancellationToken cancellationToken) =>
        (await service.GetAsync(account.AccountId, conversationId, cancellationToken))
            .ToHttpResult(hours => TypedResults.Ok(new RecipientHoursListResponse(
                [.. hours.Select(item => new RecipientHoursResponse(item.AccountId, item.OutsideHours, item.LocalTime, item.NextStart))])));

    private static ScheduledMessageResponse ToResponse(ScheduledEntry entry) => new(
        entry.Id, entry.ConversationId, entry.ThreadRootMessageId, entry.ReplyToMessageId, entry.AlsoSendToChannel, entry.Text, entry.BlocksJson, entry.SendAt, entry.Status,
        entry.FailureCode, entry.FailedAt, entry.CreatedAt, entry.UpdatedAt);
}
