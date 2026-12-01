namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// The person's read state of a conversation in their list: <paramref name="UnreadCount"/> counts the messages after
/// <paramref name="LastReadSeq"/> that are not deleted and not their own, capped at <see cref="Cap"/> (shown as "99+").
/// </summary>
internal sealed record UnreadState(long LastReadSeq, long Version, int UnreadCount)
{
    public const int Cap = 100;
}
