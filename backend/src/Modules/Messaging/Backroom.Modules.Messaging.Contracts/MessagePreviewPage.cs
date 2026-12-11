namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// Previews of a list of entries (the bell): <see cref="Texts"/> as <see cref="IMessagePreviews.ReadAsync"/> answers them, and <see cref="Hidden"/>, the ids
/// of readable messages the organization's plan hides (docs/contracts/phase-2.md, flow 12): a caller leaves their entries out entirely, so no actor, kind or
/// time of hidden history is shown.
/// </summary>
public sealed record MessagePreviewPage(IReadOnlyDictionary<Guid, string> Texts, IReadOnlySet<Guid> Hidden);
