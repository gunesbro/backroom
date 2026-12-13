namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>A page of the Links tab and the cursor of the next page (<see langword="null"/> at the end).</summary>
internal sealed record LinkPage(IReadOnlyList<LinkRow> Links, string? Next);
