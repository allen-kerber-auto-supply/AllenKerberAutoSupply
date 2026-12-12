using System.Collections.Concurrent;
using AllenKerberAutoSupply.Models;
using Microsoft.Extensions.Caching.Memory;

namespace AllenKerberAutoSupply.Data;

public sealed class InvoiceImageLookupCache(IMemoryCache memoryCache)
{
    private const string KeyPrefix = "invoice-image-lookup";
    private const int MaxEntries = 2_000;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, byte> cacheKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> cacheKeyOrder = new();
    private long _generation;

    public async Task<InvoiceImageLookup?> GetOrCreateAsync(
        string invoiceNumber,
        int storeNumber,
        Func<Task<InvoiceImageLookup?>> loader,
        CancellationToken cancellationToken)
    {
        long currentGeneration = Interlocked.Read(ref _generation);
        string key = CreateKey(invoiceNumber, storeNumber, currentGeneration);
        if (memoryCache.TryGetValue(key, out InvoiceImageLookup? cached) && cached is not null)
            return cached;

        var lookup = await loader();
        cancellationToken.ThrowIfCancellationRequested();
        if (lookup is not null && currentGeneration == Interlocked.Read(ref _generation))
        {
            memoryCache.Set(key, lookup, CacheDuration);
            TrackKey(key);
        }

        return lookup;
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

    private static string CreateKey(string invoiceNumber, int storeNumber, long generation)
    {
        string normalizedInvoiceNumber = InvoiceNumberNormalizer.NormalizeForComparison(invoiceNumber);
        return $"{KeyPrefix}:{generation}:{storeNumber}:{normalizedInvoiceNumber.ToUpperInvariant()}";
    }
}
