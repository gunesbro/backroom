using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// Who has seen the caller's message (docs/contracts/phase-2.md, "HTTP APIs": <c>{ count }</c> in channels, <c>{ accounts }</c> of at most 8 in
/// DMs and group DMs). Exactly one of the two is written.
/// </summary>
public sealed record SeenResponse(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? Accounts);
