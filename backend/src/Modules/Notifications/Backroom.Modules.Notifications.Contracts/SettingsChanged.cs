using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Notifications.Contracts;

/// <summary>
/// A person's "ignore group mentions" setting changed (docs/contracts/phase-2.md, flow 3 "Mute and group-mention settings in counts",
/// "Integration events"). Messaging keeps the value in its <c>mention_settings</c> projection, because the counts run inside one
/// query where a per-row call is impossible. <paramref name="ConversationId"/> is <see langword="null"/> for the account default.
/// <paramref name="Version"/> grows with every change of the same account and conversation, so a consumer applies only a newer one
/// (events may arrive out of order). Ids and flags only.
/// </summary>
public sealed record SettingsChanged(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid AccountId,
    Guid? ConversationId,
    bool IgnoreGroupMentions,
    long Version) : IIntegrationEvent
{
    public static string EventType => "notifications.settings-changed.v1";
}
