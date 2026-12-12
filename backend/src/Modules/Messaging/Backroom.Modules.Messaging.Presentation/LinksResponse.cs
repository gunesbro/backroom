namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A page of a conversation's Links tab, newest message first (docs/contracts/phase-2.md, "Server details (step 25, tabs)"). <c>Next</c> is the opaque
/// <c>before</c> of the following page (<c>null</c> at the end).
/// </summary>
public sealed record LinksResponse(IReadOnlyList<LinkResponse> Items, string? Next);

/// <summary>One link: the address as the message stores it (never fetched), its host, the message it is in, who wrote it and when the message was sent.</summary>
public sealed record LinkResponse(Guid MessageId, string Url, string Host, Guid SharedBy, DateTimeOffset CreatedAt);
