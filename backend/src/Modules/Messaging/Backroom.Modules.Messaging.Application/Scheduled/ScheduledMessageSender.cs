using System.Text.Json;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// Sends a stored scheduled message through the regular send path as its author (<see cref="MessageService.SendAsync"/>, or <see cref="MessageService.ReplyAsync"/>
/// for a thread reply), so the access, membership, archive, body and quote checks are the ones a live send meets. The client message id is the scheduled
/// row's own id: a crash or a repeated event after the message was stored finds it (<c>Created</c> false) and sends nothing twice. The HTTP send rate limit is an
/// endpoint concern and does not apply here (a person has at most 100 drafts and the dispatch job works in bounded batches).
/// </summary>
internal sealed class ScheduledMessageSender(MessageService messages)
{
    public async Task<Result<ScheduledSent>> SendAsync(ScheduledEntry row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        using var document = row.BlocksJson is null ? null : JsonDocument.Parse(row.BlocksJson);
        JsonElement? blocks = document?.RootElement;
        if (row.ThreadRootMessageId is { } root)
        {
            var reply = await messages.ReplyAsync(
                row.AccountId, row.ConversationId, root, row.Id, row.Text, blocks, row.AlsoSendToChannel, attachments: null, cancellationToken);
            return reply.IsSuccess
                ? new ScheduledSent(row.ConversationId, reply.GetValueOrThrow().Sent.Message.Id, reply.GetValueOrThrow().ThreadId)
                : reply.Error;
        }

        var sent = await messages.SendAsync(row.AccountId, row.ConversationId, row.Id, row.Text, blocks, row.ReplyToMessageId, attachments: null, cancellationToken);
        return sent.IsSuccess
            ? new ScheduledSent(row.ConversationId, sent.GetValueOrThrow().Message.Id, null)
            : sent.Error;
    }

    /// <summary>The code a failed draft shows its author: the refusal's code without the module prefix, with its reason when it has one.</summary>
    /// <summary>The code of a draft the dispatch job gave up on (attempts ran out).</summary>
    public const string DeliveryFailed = "delivery_failed";

    public static string FailureCode(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var code = error.Code.StartsWith("messaging.", StringComparison.Ordinal) ? error.Code["messaging.".Length..] : error.Code;
        var full = error.Reason is { } reason ? code + "." + reason : code;
        return full.Length <= 100 ? full : full[..100];
    }
}
