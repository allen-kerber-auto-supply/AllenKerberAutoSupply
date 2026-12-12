using System.Collections;
using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace AllenKerberAutoSupply.Data;

public sealed class InvoiceQueryCache(IMemoryCache memoryCache)
{
    private const string KeyPrefix = "invoice-query";
    private const int MaxEntries = 200;
    private const int MaxCollectionItems = 500;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, byte> cacheKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> cacheKeyOrder = new();
    private long _generation;

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<Task<T>> loader,
        CancellationToken cancellationToken)
        where T : class
    {
        long currentGeneration = Interlocked.Read(ref _generation);
        string cacheKey = $"{KeyPrefix}:{currentGeneration}:{key}";
        if (memoryCache.TryGetValue(cacheKey, out T? cached) && cached is not null)
            return cached;

        var result = await loader();
        cancellationToken.ThrowIfCancellationRequested();
        if (currentGeneration == Interlocked.Read(ref _generation) &&
            result is not ICollection { Count: > MaxCollectionItems })
        {
            memoryCache.Set(cacheKey, result, CacheDuration);
            TrackKey(cacheKey);
        }
        return result;
    }

    public void Invalidate() => Interlocked.Increment(ref _generation);

    private void TrackKey(string key)
    {
        if (cacheKeys.TryAdd(key, 0))
            cacheKeyOrder.Enqueue(key);

        while (cacheKeys.Count > MaxEntries && cacheKeyOrder.TryDequeue(out var oldestKey))
        {
            if (cacheKeys.TryRemove(oldestKey, out _))
                memoryCache.Remove(oldestKey);
        }
    }
}
