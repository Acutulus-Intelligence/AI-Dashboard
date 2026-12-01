using System.Collections.Concurrent;
using Application.Interfaces;

namespace Application.Concurrency;

/// <summary>
/// Partitions concurrent work by key and removes idle entries so long-lived
/// applications do not retain one semaphore per user forever.
/// </summary>
public sealed class KeyedAsyncSemaphore : IKeyedAsyncSemaphore
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public async Task<IDisposable?> TryAcquireAsync(
        string key,
        int maxCount,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (maxCount <= 0) throw new ArgumentOutOfRangeException(nameof(maxCount));

        Entry entry;
        while (true)
        {
            entry = _entries.GetOrAdd(key, _ => new Entry(maxCount));
            lock (entry)
            {
                if (entry.Removed) continue;
                if (entry.MaxCount != maxCount)
                    throw new InvalidOperationException("A keyed semaphore cannot change its maximum count.");

                entry.RefCount++;
                break;
            }
        }

        bool acquired;
        try
        {
            acquired = await entry.Semaphore.WaitAsync(timeout, ct);
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }

        if (!acquired)
        {
            ReleaseReference(key, entry);
            return null;
        }

        return new Lease(this, key, entry);
    }

    private void Release(string key, Entry entry)
    {
        entry.Semaphore.Release();
        ReleaseReference(key, entry);
    }

    private void ReleaseReference(string key, Entry entry)
    {
        lock (entry)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                entry.Removed = true;
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            }
        }
    }

    private sealed class Entry
    {
        public Entry(int maxCount)
        {
            MaxCount = maxCount;
            Semaphore = new SemaphoreSlim(maxCount, maxCount);
        }

        public int MaxCount { get; }
        public SemaphoreSlim Semaphore { get; }
        public int RefCount { get; set; }
        public bool Removed { get; set; }
    }

    private sealed class Lease : IDisposable
    {
        private KeyedAsyncSemaphore? _owner;
        private readonly string _key;
        private readonly Entry _entry;

        public Lease(KeyedAsyncSemaphore owner, string key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(_key, _entry);
        }
    }
}
