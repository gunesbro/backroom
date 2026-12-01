namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// One person's read state of one conversation (docs/adr/0011, "Read state on the server"). <paramref name="SeenSeq"/> only ever grows: it
/// is the highest <paramref name="LastReadSeq"/> the person ever had, so "mark unread" does not take back "seen".
/// </summary>
internal sealed record ReadState(long LastReadSeq, long SeenSeq, long Version);
