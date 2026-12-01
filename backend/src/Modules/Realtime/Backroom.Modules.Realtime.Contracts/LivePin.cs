using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>Who pinned a message and when, in <c>PinChanged</c> (docs/contracts/phase-2.md, owner decision of 2026-11-30).</summary>
/// <param name="By">The account that pinned it.</param>
/// <param name="At">When, ISO 8601 UTC (round-trip format).</param>
[MessagePackObject]
public sealed record LivePin(
    [property: Key("by")] Guid By,
    [property: Key("at")] string At);
