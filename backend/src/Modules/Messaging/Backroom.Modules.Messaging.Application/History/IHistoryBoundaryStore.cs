namespace Backroom.Modules.Messaging.Application.History;

/// <summary>The boundary probe, in the current unit of work (row-level security limits it to the entered organization).</summary>
internal interface IHistoryBoundaryStore
{
    /// <summary>
    /// The conversation's boundary for <paramref name="visibleFrom"/> in one statement: a bounded range read of <c>messages_conversation_created_idx</c>
    /// and one probe of the <c>(conversation_id, seq)</c> index. <see langword="null"/> for a conversation the organization does not have.
    /// </summary>
    Task<BoundaryProbe?> ProbeAsync(Guid conversationId, DateTimeOffset visibleFrom, CancellationToken cancellationToken);
}
