using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Messaging.Application.History;

/// <summary>
/// The plan's visibility boundary for the reads and writes of one request (docs/contracts/phase-2.md, flow 12). <c>visible_from = now −
/// visibleHistoryDays</c> of the entered organization, from <see cref="TimeProvider"/>; per conversation the boundary is the number found by one probe
/// (<see cref="IHistoryBoundaryStore"/>), kept in the node's <see cref="HistoryBoundaryCache"/>. With the flag off or without a limit nothing is
/// computed and nothing is filtered (<see langword="null"/> everywhere).
/// <para>
/// Reads compare <c>seq</c> only, never <c>created_at</c>: the store passes the boundary number into the same statement as the read. Reads over many
/// conversations (the list, sync) take <see cref="VisibleFromAsync"/> and probe each row inside their own statement instead.
/// </para>
/// </summary>
internal sealed class HistoryBoundaries(
    PlanLimitsFeature feature,
    IOrganizationLimits limits,
    IHistoryBoundaryStore store,
    HistoryBoundaryCache cache,
    IOrganizationContext context,
    TimeProvider timeProvider)
{
    // One limits read and one clock reading per request and organization (a scoped service), so every read of a request uses the same moment; keyed by the
    // entered organization, so a scope that enters another one never reuses the first one's limit.
    private (Guid? OrganizationId, int Days, DateTimeOffset VisibleFrom) _current;

    /// <summary>The organization's visible-from moment, or <see langword="null"/> when nothing is hidden (flag off or no limit).</summary>
    public async ValueTask<DateTimeOffset?> VisibleFromAsync(CancellationToken cancellationToken)
    {
        if (await CurrentAsync(cancellationToken) is not { } current)
        {
            return null;
        }

        return current.VisibleFrom;
    }

    /// <summary>The conversation's boundary, or <see langword="null"/> when nothing is hidden.</summary>
    public async ValueTask<HistoryBoundary?> GetAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        if (await CurrentAsync(cancellationToken) is not { } current)
        {
            return null;
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        if (!cache.TryGet(organizationId, conversationId, current.Days, current.VisibleFrom, out var probe))
        {
            // A conversation the organization does not have hides everything (the callers have refused it already); it is not cached.
            if (await store.ProbeAsync(conversationId, current.VisibleFrom, cancellationToken) is not { } found)
            {
                return new HistoryBoundary(current.VisibleFrom, long.MaxValue, HiddenExist: false);
            }

            cache.Set(organizationId, conversationId, current.Days, found);
            probe = found;
        }

        return new HistoryBoundary(current.VisibleFrom, probe.VisibleFromSeq, probe.HiddenExist);
    }

    /// <summary>Whether the message with number <paramref name="seq"/> in the conversation is hidden by the plan.</summary>
    public async ValueTask<bool> HidesAsync(Guid conversationId, long seq, CancellationToken cancellationToken) =>
        await GetAsync(conversationId, cancellationToken) is { } boundary && boundary.Hides(seq);

    private async ValueTask<(int Days, DateTimeOffset VisibleFrom)?> CurrentAsync(CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return null;
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        if (_current.OrganizationId != organizationId)
        {
            var found = await limits.GetAsync(cancellationToken);
            _current = found.VisibleHistoryDays is { } days
                ? (organizationId, days, StoredTime.Now(timeProvider) - TimeSpan.FromDays(days))
                : (organizationId, 0, default);
        }

        return _current.Days > 0 ? (_current.Days, _current.VisibleFrom) : null;
    }
}
