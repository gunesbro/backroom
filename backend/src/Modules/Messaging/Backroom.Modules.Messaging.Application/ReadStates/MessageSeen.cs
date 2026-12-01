namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// Who has seen a message, for its author only (docs/contracts/phase-2.md, flow 2 "Seen"): in channels a <paramref name="Count"/> and no
/// names, in DMs and group DMs the <paramref name="Accounts"/> (at most 8). Exactly one of the two is set.
/// </summary>
internal sealed record MessageSeen(int? Count, IReadOnlyList<Guid>? Accounts);
