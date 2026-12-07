# MemoryCacheAside

A thread-safe implementation of the Cache-Aside pattern using `IMemoryCache` with support for partitioned cache management.

## Overview

`MemoryCacheAside` provides a wrapper around `IMemoryCache` that implements the Cache-Aside pattern with the added benefit of cache partitioning. This allows for organized cache management where related cache entries can be grouped together and cleared as a unit.

## Features

- **Partitioned Caching**: Organize cache entries into logical partitions for better management
- **Thread-Safe Operations**: Built with concurrent data structures for safe multi-threaded access
- **Bulk Operations**: Clear entire partitions or the entire cache at once
- **Async Support**: Provides both synchronous and asynchronous cache operations
- **IDisposable**: Properly cleans up resources when disposed

## Cache Partitioning

The class maintains a mapping of cache partitions to handle scenarios where you need to clear related cache entries together. This addresses limitations in `IMemoryCache` where you can't easily enumerate or group cache keys.

**Example Partition Structure:**

```
* Key               | Value
* ------------------+--------------------------------------
* PostCountCategory | { "<guid>", "<guid>", ... }
* Post              | { "<guid>", "<guid>", "<guid"> ... }
* General           | { "avatar", ... }
```

## Usage Examples

### Register the cache

```csharp
using Edi.CacheAside.InMemory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddInMemoryCacheAside(options =>
{
    options.DefaultExpiration = TimeSpan.FromMinutes(10);
});
```

Inject `ICacheAside` into the services that use it. `AddInMemoryCacheAside` registers a singleton so requests share the same partition tracking and per-key locks.

### Read and invalidate entries

```csharp
public sealed class BlogService(ICacheAside cache)
{
    public string? GetSiteName() =>
        cache.GetOrCreate("Site", "Name", () => "My Blog");

    public Task<string?> GetPostTitleAsync(Guid postId) =>
        cache.GetOrCreateAsync(
            "Post",
            postId.ToString(),
            () => Task.FromResult($"Post {postId}"),
            expiration: TimeSpan.FromMinutes(30));

    public void InvalidatePost(Guid postId) =>
        cache.Remove("Post", postId.ToString());

    public void InvalidateAllPosts() => cache.Remove("Post");

    public void ClearCache() => cache.Clear();
}
```

Pass an optional `TimeSpan` to set an absolute expiration for an entry. When it is omitted, the cache uses `DefaultExpiration`, if configured.

### Limit cache size

Each entry counts as one unit by default. Set `SizeLimit` when configuring dependency injection to cap the number of entries.

```csharp
builder.Services.AddMemoryCache(options => options.SizeLimit = 1_000);
builder.Services.AddInMemoryCacheAside();
```

For custom units, set `CacheAsideOptions.GetEntrySize` to a function that returns a non-negative size for each value. Every writer to a shared size-limited `IMemoryCache` must supply an entry size in the same units as the limit. [ASP.NET Core memory cache size limits](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory?view=aspnetcore-10.0#limit-cache-size-with-setsize-size-and-sizelimit)

## Thread Safety

Concurrent misses for the same partition and key share a successful cache fill. Removing a key, removing a partition, or clearing the cache prevents affected factories that are already running from caching their results. A caller whose factory was already running can still receive its result.

## Performance Considerations

- Partition tracking is updated when entries are removed or evicted.
- Per-key locks are released after the last caller using them finishes.
