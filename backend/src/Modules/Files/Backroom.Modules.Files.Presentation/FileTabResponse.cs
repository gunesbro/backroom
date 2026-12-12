using System.Text.Json.Serialization;

namespace Backroom.Modules.Files.Presentation;

/// <summary>
/// A page of a conversation's Files tab, newest first (docs/contracts/phase-2.md, "Server details (step 25, tabs)"). <c>Next</c> is the opaque <c>before</c> of the
/// following page (<c>null</c> at the end).
/// </summary>
public sealed record FileTabResponse(IReadOnlyList<FileTabItemResponse> Items, string? Next);

/// <summary>One file: its description as a message shows it, who shared it, the message that carries it and when it was shared. For a reply in a thread of the conversation, <c>ThreadId</c> and <c>RootMessageId</c> name the thread (absent otherwise).</summary>
public sealed record FileTabItemResponse(
    Guid FileId, string Name, long Size, string Kind, bool HasThumbnail, Guid SharedBy, Guid MessageId, DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ThreadId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RootMessageId = null);
