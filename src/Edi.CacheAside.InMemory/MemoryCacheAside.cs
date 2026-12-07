using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;

namespace Edi.CacheAside.InMemory;

public class MemoryCacheAside(IMemoryCache memoryCache, IOptions<CacheAsideOptions>? options = null) : ICacheAside
{
    internal ConcurrentDictionary<string, ConcurrentDictionary<string, CacheEntryRegistration>> CachePartitions { get; } = new();

    private readonly IMemoryCache _memoryCache = memoryCache ?? throw new ArgumentNullException(nameof(memoryCache));
    private readonly CacheAsideOptions _options = options?.Value ?? new CacheAsideOptions();
    // Serialize writes, invalidation and index updates. Factories only hold the per-key semaphore.
    private readonly object _stateLock = new();
    private readonly Dictionary<CacheKey, KeyLock> _keyLocks = new();
    private volatile bool _disposed;

    internal int ActiveKeyLockCount
    {
        get
        {
            lock (_stateLock)
            {
                return _keyLocks.Count;
            }
        }
    }

    public TItem? GetOrCreate<TItem>(string partition, string key, Func<TItem> factory, TimeSpan? expiration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        ThrowIfDisposed();

        var cacheKey = new CacheKey(partition, key);
        var memoryKey = cacheKey.ToMemoryCacheKey();
        if (_memoryCache.TryGetValue(memoryKey, out TItem? cached))
        {
            return cached;
        }

        var keyLock = RegisterKeyLock(cacheKey);
        var lockTaken = false;
        try
        {
            keyLock.Semaphore.Wait();
            lockTaken = true;
            if (_memoryCache.TryGetValue(memoryKey, out cached))
            {
                return cached;
            }

            BeginFill(keyLock);
            var value = factory();
            SetCacheEntry(cacheKey, memoryKey, keyLock, value, expiration);
            return value;
        }
        finally
        {
            ReleaseKeyLock(cacheKey, keyLock, lockTaken);
        }
    }

    public async Task<TItem?> GetOrCreateAsync<TItem>(string partition, string key, Func<Task<TItem>> factory, TimeSpan? expiration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        ThrowIfDisposed();

        var cacheKey = new CacheKey(partition, key);
        var memoryKey = cacheKey.ToMemoryCacheKey();
        if (_memoryCache.TryGetValue(memoryKey, out TItem? cached))
        {
            return cached;
        }

        var keyLock = RegisterKeyLock(cacheKey);
        var lockTaken = false;
        try
        {
            await keyLock.Semaphore.WaitAsync();
            lockTaken = true;
            if (_memoryCache.TryGetValue(memoryKey, out cached))
            {
                return cached;
            }

            BeginFill(keyLock);
            var value = await factory();
            SetCacheEntry(cacheKey, memoryKey, keyLock, value, expiration);
            return value;
        }
        finally
        {
            ReleaseKeyLock(cacheKey, keyLock, lockTaken);
        }
    }

    public void Clear()
    {
        lock (_stateLock)
        {
            ThrowIfDisposed();
            ClearCore();
        }
    }

    public void Remove(string partition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        lock (_stateLock)
        {
            ThrowIfDisposed();
            foreach (var (cacheKey, keyLock) in _keyLocks)
            {
                if (cacheKey.Partition == partition)
                {
                    keyLock.Invalidated = true;
                }
            }

            RemoveCachedPartition(partition);
        }
    }

    public void Remove(string partition, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_stateLock)
        {
            ThrowIfDisposed();
            var cacheKey = new CacheKey(partition, key);
            if (_keyLocks.TryGetValue(cacheKey, out var keyLock))
            {
                keyLock.Invalidated = true;
            }

            RemoveCachedEntry(cacheKey);
        }
    }

    private KeyLock RegisterKeyLock(CacheKey key)
    {
        lock (_stateLock)
        {
            ThrowIfDisposed();
            if (!_keyLocks.TryGetValue(key, out var keyLock))
            {
                keyLock = new KeyLock();
                _keyLocks.Add(key, keyLock);
            }

            keyLock.Users++;
            return keyLock;
        }
    }

    private void ReleaseKeyLock(CacheKey key, KeyLock keyLock, bool lockTaken)
    {
        if (lockTaken)
        {
            keyLock.Semaphore.Release();
        }

        lock (_stateLock)
        {
            if (--keyLock.Users == 0)
            {
                _keyLocks.Remove(key);
                keyLock.Semaphore.Dispose();
            }
        }
    }

    private void BeginFill(KeyLock keyLock)
    {
        lock (_stateLock)
        {
            ThrowIfDisposed();
            keyLock.Invalidated = false;
        }
    }

    private void SetCacheEntry<TItem>(CacheKey key, object memoryKey, KeyLock keyLock, TItem value, TimeSpan? expiration)
    {
        var size = _options.GetEntrySize?.Invoke(value) ?? 1;
        lock (_stateLock)
        {
            if (_disposed || keyLock.Invalidated)
            {
                return;
            }

            var entryOptions = new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = expiration ?? _options.DefaultExpiration,
                Size = size
            };
            var registration = new CacheEntryRegistration();
            entryOptions.RegisterPostEvictionCallback((_, _, _, _) => OnEvicted(key, registration));

            _memoryCache.Set(memoryKey, value, entryOptions);
            if (!registration.Evicted)
            {
                CachePartitions.GetOrAdd(key.Partition, _ => new())[key.Key] = registration;
            }
        }
    }

    private void OnEvicted(CacheKey key, CacheEntryRegistration registration)
    {
        lock (_stateLock)
        {
            registration.Evicted = true;
            UntrackEntry(key, registration);
        }
    }

    private void ClearCore()
    {
        foreach (var keyLock in _keyLocks.Values)
        {
            keyLock.Invalidated = true;
        }

        foreach (var partition in CachePartitions.Keys)
        {
            RemoveCachedPartition(partition);
        }
    }

    private void RemoveCachedPartition(string partition)
    {
        if (CachePartitions.TryGetValue(partition, out var keys))
        {
            foreach (var key in keys.Keys)
            {
                RemoveCachedEntry(new CacheKey(partition, key));
            }
        }
    }

    private void RemoveCachedEntry(CacheKey key)
    {
        _memoryCache.Remove(key.ToMemoryCacheKey());
        UntrackEntry(key);
    }

    private void UntrackEntry(CacheKey key, CacheEntryRegistration? registration = null)
    {
        if (!CachePartitions.TryGetValue(key.Partition, out var partition))
        {
            return;
        }

        if (registration is null)
        {
            partition.TryRemove(key.Key, out _);
        }
        else
        {
            partition.TryRemove(KeyValuePair.Create(key.Key, registration));
        }

        if (partition.IsEmpty)
        {
            CachePartitions.TryRemove(key.Partition, out _);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (!_disposed)
            {
                ClearCore();
                _disposed = true;
            }
        }
        GC.SuppressFinalize(this);
    }

    private readonly record struct CacheKey(string Partition, string Key)
    {
        public object ToMemoryCacheKey() =>
            Partition.Contains(':') || Key.Contains(':') ? this : $"{Partition}::{Key}";
    }

    private sealed class KeyLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
        public bool Invalidated { get; set; }
    }

    internal sealed class CacheEntryRegistration
    {
        public bool Evicted { get; set; }
    }
}
