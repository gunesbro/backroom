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
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.Polls;

namespace Backroom.Modules.Messaging.Presentation;

public static partial class MessagingEndpoints
{
    /// <summary>A question of 300 characters, 10 options of 100, and the JSON around them, at up to four bytes a character (more when escaped).</summary>
    private const long MaxPollRequestBytes = 16 * 1024;

    private const long MaxPollVoteRequestBytes = 1024;

    // Polls (behind Features:Polls). Creating one is a send and shares the send limit; votes (and withdrawals) are 30 a minute per account and organization.
    private static void MapPollEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/polls", CreatePollAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SendRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxPollRequestBytes));
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/polls/{messageId:guid}", GetPollAsync).InOrganization();
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/polls/{messageId:guid}/vote", VotePollAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(PollVoteRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxPollVoteRequestBytes));
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/polls/{messageId:guid}/vote", RemovePollVoteAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(PollVoteRateLimitPolicy.Name);
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/polls/{messageId:guid}/close", ClosePollAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization();
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/polls/{messageId:guid}/options/{optionId:int}/voters", ListPollVotersAsync).InOrganization();
    }

    private static async Task<IResult> CreatePollAsync(
        Guid conversationId, CreatePollRequest request, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var input = new PollInput(request.ClientMessageId, request.Question, request.Options, request.Multiple, request.Anonymous, request.ResultsVisibility, request.ClosesAt);
        var result = await messages.CreatePollAsync(account.AccountId, conversationId, input, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(sent =>
            {
                var response = new SentPollResponse(ToResponse(sent.Sent.Message, sent.Sent.Epoch), sent.Poll is null ? null : ToResponse(sent.Poll));
                return sent.Sent.Created ? TypedResults.Created((string?)null, response) : (IResult)TypedResults.Ok(response);
            });
    }

    private static async Task<IResult> GetPollAsync(Guid messageId, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToPollResult(await messages.GetPollAsync(account.AccountId, messageId, cancellationToken), httpContext);

    private static async Task<IResult> VotePollAsync(
        Guid messageId, PollVoteRequest request, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToPollResult(await messages.VoteAsync(account.AccountId, messageId, request.OptionIds, cancellationToken), httpContext);

    private static async Task<IResult> RemovePollVoteAsync(Guid messageId, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToPollResult(await messages.RemoveVoteAsync(account.AccountId, messageId, cancellationToken), httpContext);

    private static async Task<IResult> ClosePollAsync(Guid messageId, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToPollResult(await messages.ClosePollAsync(account.AccountId, messageId, cancellationToken), httpContext);

    private static async Task<IResult> ListPollVotersAsync(
        Guid messageId, int optionId, string? after, int? limit, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.ListPollVotersAsync(account.AccountId, messageId, optionId, after, limit, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new PollVotersResponse([.. page.Voters.Select(voter => new PollVoterResponse(voter.AccountId, voter.VotedAt))], page.Next, page.Epoch)));
    }

    private static IResult ToPollResult(Backroom.BuildingBlocks.Domain.Errors.Result<PollView> result, HttpContext httpContext) =>
        IsEpochUnconfirmed(result) ? EpochUnconfirmed(httpContext) : result.ToHttpResult(poll => TypedResults.Ok(ToResponse(poll)));

    private static PollResponse ToResponse(PollView poll) => new(
        poll.MessageId, poll.ConversationId, poll.VersionSeq, poll.Question, poll.Multiple, poll.Anonymous, poll.ResultsVisibility, poll.CreatedAt, poll.ClosesAt,
        poll.ClosedAt, poll.Closed, poll.ResultsVisible, poll.VoterCount, [.. poll.Options.Select(option => new PollOptionResponse(option.OptionId, option.Text, option.VoteCount))],
        poll.MyOptionIds, poll.Epoch);
}
