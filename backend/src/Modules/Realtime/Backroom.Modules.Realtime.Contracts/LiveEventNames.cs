namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// Names of the server-to-client methods. Payloads are versioned by name (<c>MessagePosted.v2</c>; Phase 1 had
/// <c>MessagePosted</c>), because clients may talk to cells on different versions.
/// </summary>
public static class LiveEventNames
{
    public const string MessagePostedV2 = "MessagePosted.v2";
    public const string MessageEdited = "MessageEdited";
    public const string MessageDeleted = "MessageDeleted";
    public const string ReactionsChanged = "ReactionsChanged";
    public const string PinChanged = "PinChanged";
    public const string PollChanged = "PollChanged";
    public const string ThreadSummaryChanged = "ThreadSummaryChanged";
    public const string ReadStateChanged = "ReadStateChanged";
    public const string SeenChanged = "SeenChanged";
    public const string ReadStatesReset = "ReadStatesReset";
    public const string ConversationPrefsChanged = "ConversationPrefsChanged";
    public const string SidebarSectionsChanged = "SidebarSectionsChanged";
    public const string SavedChanged = "SavedChanged";
    public const string ScheduledChanged = "ScheduledChanged";
    public const string ChannelCreated = "ChannelCreated";
    public const string SessionRevoked = "SessionRevoked";
    public const string PresenceChanged = "PresenceChanged";
    public const string NotificationRequested = "NotificationRequested";
    public const string ActivityAdded = "ActivityAdded";
    public const string ConversationUpdated = "ConversationUpdated";
    public const string MembershipChanged = "MembershipChanged";
    public const string FileRejected = "FileRejected";
    public const string FileReady = "FileReady";
    public const string HistoryBoundaryChanged = "HistoryBoundaryChanged";
    public const string UserTyping = "UserTyping";
}
