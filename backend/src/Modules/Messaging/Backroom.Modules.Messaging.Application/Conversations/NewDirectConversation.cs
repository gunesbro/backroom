namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>A DM or group DM to insert: no name, owner or members yet.</summary>
/// <param name="Kind"><c>dm</c> or <c>group_dm</c>.</param>
internal sealed record NewDirectConversation(Guid Id, Guid OrgId, string Kind, string PairKey, Guid CreatedBy, DateTimeOffset CreatedAt);
