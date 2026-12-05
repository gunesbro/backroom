using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Backroom.BuildingBlocks.Application.Accounts;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.BuildingBlocks.Presentation.Errors;
using Backroom.BuildingBlocks.Presentation.Organizations;
using Backroom.BuildingBlocks.Presentation.Persistence;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.Saved;

namespace Backroom.Modules.Messaging.Presentation;

public static partial class MessagingEndpoints
{
    /// <summary>A body of one field with an ISO time.</summary>
    private const int MaxSavedRequestBytes = 1024;

    // Saved messages and reminders (behind Features:SavedItems): personal, 60 writes a minute per account and organization.
    private static void MapSavedEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/saved", ListSavedAsync).InOrganization();
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/saved/{messageId:guid}", SaveMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SavedWriteRateLimitPolicy.Name);
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/saved/{messageId:guid}", UnsaveMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SavedWriteRateLimitPolicy.Name);
    }

    private static async Task<IResult> SaveMessageAsync(
        Guid messageId, HttpRequest request, ICurrentAccount account, MessageService messages, CancellationToken cancellationToken)
    {
        // The body is optional ({ remindAt? }) and small.
        var body = await ReadSavedBodyAsync(request, cancellationToken);
        if (!body.IsSuccess)
        {
            return body.ToHttpResult(_ => TypedResults.NoContent());
        }

        var result = await messages.SaveAsync(account.AccountId, messageId, body.GetValueOrThrow(), cancellationToken);
        return result.ToHttpResult(state => TypedResults.Ok(new SavedStateResponse(messageId, state.RemindAt)));
    }

    private static async Task<IResult> UnsaveMessageAsync(Guid messageId, ICurrentAccount account, MessageService messages, CancellationToken cancellationToken) =>
        (await messages.UnsaveAsync(account.AccountId, messageId, cancellationToken)).ToHttpResult();

    private static async Task<IResult> ListSavedAsync(
        string? tab, string? after, int? limit, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.ListSavedAsync(account.AccountId, tab, after, limit, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new SavedItemsResponse(
                [.. page.Items.Select(item => new SavedItemResponse(item.ConversationId, item.ThreadId, item.SavedAt, item.RemindAt, ToResponse(item.Message)))],
                page.Next,
                page.Epoch)));
    }

    private static SavedResponse? ToSaved(SavedState? saved) => saved is null ? null : new SavedResponse(saved.RemindAt);

    /// <summary>Reads the optional JSON body (at most <see cref="MaxSavedRequestBytes"/>); nothing sent is no body, and a body that is not JSON is <c>400 messaging.saved_invalid</c> with reason <c>body</c>.</summary>
    private static async Task<Result<JsonElement?>> ReadSavedBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is 0)
        {
            return Result<JsonElement?>.Success(null);
        }

        using var buffer = MemoryPool<byte>.Shared.Rent(MaxSavedRequestBytes + 1);
        var length = 0;
        while (length <= MaxSavedRequestBytes)
        {
            var read = await request.Body.ReadAsync(buffer.Memory[length..(MaxSavedRequestBytes + 1)], cancellationToken);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        if (length == 0)
        {
            return Result<JsonElement?>.Success(null);
        }

        if (length > MaxSavedRequestBytes)
        {
            return MessageService.SavedInvalid.WithReason("body");
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.Memory[..length]);
            return Result<JsonElement?>.Success(document.RootElement.Clone());
        }
        catch (JsonException)
        {
            return MessageService.SavedInvalid.WithReason("body");
        }
    }
}
