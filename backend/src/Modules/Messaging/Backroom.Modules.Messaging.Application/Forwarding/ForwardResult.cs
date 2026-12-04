using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>One target of a forward request: a conversation, or the accounts of a DM or group DM to open or reuse (exactly one of the two).</summary>
internal sealed record ForwardTargetInput(Guid? ConversationId, IReadOnlyList<Guid>? AccountIds);

/// <summary>The copies a forward made (<paramref name="Created"/>) or, for a retried call, found again, in the order the targets were named.</summary>
internal sealed record ForwardOutcome(IReadOnlyList<ForwardedCopyRef> Copies, bool Created, string Epoch);

/// <summary>
/// A refused forward. <paramref name="TargetIndex"/> is the index in the request's <c>targets</c> of the one that was refused (the same answer for an
/// unknown, an unreadable and an unpostable conversation); <paramref name="Remaining"/> how many more copies the original takes.
/// </summary>
internal sealed record ForwardRefusal(Error Error, int? TargetIndex = null, int? Remaining = null);

/// <summary>Either the copies or the refusal.</summary>
internal sealed class ForwardResult
{
    private ForwardResult(ForwardOutcome? outcome, ForwardRefusal? refusal)
    {
        Outcome = outcome;
        Refusal = refusal;
    }

    public ForwardOutcome? Outcome { get; }

    public ForwardRefusal? Refusal { get; }

    public static ForwardResult Of(ForwardOutcome outcome) => new(outcome, null);

    public static ForwardResult Refuse(Error error, int? targetIndex = null, int? remaining = null) => new(null, new ForwardRefusal(error, targetIndex, remaining));
}
