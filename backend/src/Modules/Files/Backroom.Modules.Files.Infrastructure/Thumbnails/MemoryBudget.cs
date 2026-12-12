namespace Backroom.Modules.Files.Infrastructure.Thumbnails;

/// <summary>
/// A budget of bytes shared by the decodes that run at once (docs/contracts/phase-2.md, "Server details (step 25, thumbnails)"): a decode asks for what it will hold and waits until
/// that fits, in order of arrival, so a few large images never hold more than the budget together. A request larger than the whole budget runs alone.
/// </summary>
internal sealed class MemoryBudget(long capacity)
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Bytes, TaskCompletionSource Ready)> _waiting = new();
    private long _used;

    public long Capacity => capacity;

    /// <summary>Bytes handed out now (for tests).</summary>
    public long Used
    {
        get
        {
            lock (_lock)
            {
                return _used;
            }
        }
    }

    /// <summary>Waits until <paramref name="bytes"/> fit (or the budget is empty, for a request larger than the budget) and returns the lease that gives them back.</summary>
    public async Task<Lease> AcquireAsync(long bytes, CancellationToken cancellationToken)
    {
        var wanted = Math.Clamp(bytes, 0, capacity);
        TaskCompletionSource? ready = null;
        lock (_lock)
        {
            if (_waiting.Count == 0 && _used + wanted <= capacity)
            {
                _used += wanted;
            }
            else
            {
                ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Enqueue((wanted, ready));
            }
        }

        if (ready is not null)
        {
            try
            {
                await ready.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Either the grant never came (the entry is dropped when it reaches the front) or it came as we gave up: give it back.
                if (!ready.TrySetCanceled())
                {
                    Release(wanted);
                }

                throw;
            }
        }

        return new Lease(this, wanted);
    }

    private void Release(long bytes)
    {
        lock (_lock)
        {
            _used -= bytes;
            while (_waiting.Count > 0)
            {
                var (next, signal) = _waiting.Peek();
                if (signal.Task.IsCompleted)
                {
                    _waiting.Dequeue();
                    continue;
                }

                if (_used + next > capacity)
                {
                    break;
                }

                _waiting.Dequeue();
                _used += next;
                signal.SetResult();
            }
        }
    }

    /// <summary>Gives the bytes back when disposed (more than once is harmless).</summary>
    public sealed class Lease : IDisposable
    {
        private readonly MemoryBudget _budget;
        private long _bytes;

        internal Lease(MemoryBudget budget, long bytes)
        {
            _budget = budget;
            _bytes = bytes;
        }

        public void Dispose()
        {
            var bytes = Interlocked.Exchange(ref _bytes, 0);
            if (bytes > 0)
            {
                _budget.Release(bytes);
            }
        }
    }
}
