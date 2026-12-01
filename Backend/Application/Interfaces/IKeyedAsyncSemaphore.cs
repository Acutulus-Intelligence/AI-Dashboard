namespace Application.Interfaces;

/// <summary>A ref-counted keyed semaphore with bounded acquisition time.</summary>
public interface IKeyedAsyncSemaphore
{
    /// <summary>Returns a lease, or null when the timeout elapses before a slot is available.</summary>
    Task<IDisposable?> TryAcquireAsync(
        string key,
        int maxCount,
        TimeSpan timeout,
        CancellationToken ct = default);
}
