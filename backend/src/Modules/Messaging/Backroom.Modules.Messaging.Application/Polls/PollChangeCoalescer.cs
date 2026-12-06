using Microsoft.Extensions.Logging;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>
/// Keeps the fan-out of <c>PollChanged</c> bounded (docs/contracts/phase-2.md, "Server details (step 19, polls)"): per poll, at most one event per
/// <see cref="Window"/>. The first event of a window goes out at once; events that follow inside it are folded into one trailing event with the highest
/// <c>versionSeq</c>, sent when the window ends. The map is bounded (<see cref="MaxEntries"/>) and entries expire with their window; past the bound
/// an event is published as it comes, without folding, so the bound never drops an event. State is per process: with several nodes the limit is per node,
/// and a poll's own rate limit (30 votes a minute per person) keeps that small.
/// </summary>
internal sealed partial class PollChangeCoalescer(ILiveEventPublisher publisher, TimeProvider timeProvider, ILogger<PollChangeCoalescer> logger)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    public const int MaxEntries = 10_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private long _nextSweep;

    /// <summary>The number of polls in the map (for tests and metrics).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Publishes the event now if its poll has none in the current window; otherwise holds it for the trailing event.</summary>
    public async Task SubmitAsync(PollChangedPayload payload, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetTimestamp();
        var publishNow = false;
        lock (_gate)
        {
            Sweep(now);
            if (_entries.TryGetValue(payload.MessageId, out var entry) && now < entry.WindowEnd)
            {
                if (entry.Pending is null || payload.VersionSeq >= entry.Pending.VersionSeq)
                {
                    entry.Pending = payload;
                }

                entry.Timer ??= timeProvider.CreateTimer(
                    static state => ((Entry)state!).Owner.OnTimerFired((Entry)state!), entry, timeProvider.GetElapsedTime(now, entry.WindowEnd), Timeout.InfiniteTimeSpan);
            }
            else if (entry is not null || _entries.Count < MaxEntries)
            {
                _entries[payload.MessageId] = new Entry(this) { WindowEnd = now + WindowTicks() };
                publishNow = true;
            }
            else
            {
                publishNow = true;
            }
        }

        if (publishNow)
        {
            await publisher.PublishAsync(payload, cancellationToken);
        }
    }

    private long WindowTicks() => (long)(Window.TotalSeconds * timeProvider.TimestampFrequency);

    // Called with the gate held, at most once per window: entries whose window has ended and that hold nothing leave the map.
    private void Sweep(long now)
    {
        if (now < _nextSweep)
        {
            return;
        }

        _nextSweep = now + WindowTicks();
        List<Guid>? expired = null;
        foreach (var (id, entry) in _entries)
        {
            if (entry.Pending is null && entry.Timer is null && now >= entry.WindowEnd)
            {
                (expired ??= []).Add(id);
            }
        }

        if (expired is not null)
        {
            foreach (var id in expired)
            {
                _entries.Remove(id);
            }
        }
    }

    private void OnTimerFired(Entry entry)
    {
        PollChangedPayload? pending;
        lock (_gate)
        {
            pending = entry.Pending;
            entry.Pending = null;
            entry.Timer?.Dispose();
            entry.Timer = null;
            // The trailing event opens the next window.
            entry.WindowEnd = timeProvider.GetTimestamp() + WindowTicks();
        }

        if (pending is not null)
        {
            _ = PublishTrailingAsync(pending);
        }
    }

    private async Task PublishTrailingAsync(PollChangedPayload payload)
    {
        try
        {
            await publisher.PublishAsync(payload, CancellationToken.None);
        }
#pragma warning disable CA1031 // A live event is best effort: whatever the publisher throws must not escape a timer.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogTrailingFailed(logger, exception.GetType().Name, payload.OrgId, payload.ConversationId);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Publishing the live event PollChanged failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogTrailingFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId);

    private sealed class Entry(PollChangeCoalescer owner)
    {
        public PollChangeCoalescer Owner { get; } = owner;

        public long WindowEnd { get; set; }

        public PollChangedPayload? Pending { get; set; }

        public ITimer? Timer { get; set; }
    }
}
