namespace Backroom.Modules.Files.Application.Tabs;

/// <summary>A page of the Files tab and the cursor of the next one (<see langword="null"/> at the end).</summary>
internal sealed record FileTabPage(IReadOnlyList<FileTabItem> Items, string? Next);

/// <summary>One file of the tab: what a message shows of it, who shared it, the message and when it was uploaded.</summary>
internal sealed record FileTabItem(Guid FileId, string Name, long Size, string Kind, bool HasThumbnail, Guid SharedBy, Guid MessageId, DateTimeOffset CreatedAt, Guid? ThreadId = null, Guid? RootMessageId = null);
