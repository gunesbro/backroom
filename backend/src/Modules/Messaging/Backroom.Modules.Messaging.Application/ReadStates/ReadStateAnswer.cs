namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// The answer of <c>PUT .../read-state</c>: the person's read state after the request. With <paramref name="Stale"/> the automatic read named
/// an older version: the read position did not move (only <c>seen_seq</c> may have, which is committed), and the state is the current one,
/// which the client adopts (<c>409 messaging.read_state_stale</c>).
/// </summary>
internal sealed record ReadStateAnswer(long LastReadSeq, long Version, string Epoch, bool Stale);
