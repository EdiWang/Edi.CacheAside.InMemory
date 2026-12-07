#nullable enable

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace Edi.CacheAside.InMemory.Tests;

public class MemoryCacheAsideRegressionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("key", false)]
    [InlineData("key", true)]
    [InlineData("partition", false)]
    [InlineData("partition", true)]
    [InlineData("all", false)]
    [InlineData("all", true)]
    public async Task GetOrCreate_InvalidatedDuringFactory_OnlyCachesFreshValue(string scope, bool asyncFactory)
    {
        using var storage = new MemoryCache(new MemoryCacheOptions());
        using var cache = new MemoryCacheAside(storage);
        using var finishSyncFactory = new ManualResetEventSlim();
        var cancellation = TestContext.Current.CancellationToken;
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishAsyncFactory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOtherFactory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherPartition = scope == "key" ? "posts" : "other";
        var other = cache.GetOrCreateAsync(otherPartition, "other-id", () => finishOtherFactory.Task);
        var original = asyncFactory
            ? cache.GetOrCreateAsync("posts", "id", () =>
            {
                factoryStarted.SetResult();
                return finishAsyncFactory.Task;
            })
            : Task.Run(() => cache.GetOrCreate("posts", "id", () =>
            {
                factoryStarted.SetResult();
                Assert.True(finishSyncFactory.Wait(Timeout, cancellation));
                return "old";
            }), cancellation);

        Task<string?> fresh;
        try
        {
            await factoryStarted.Task.WaitAsync(Timeout, cancellation);
            switch (scope)
            {
                case "key":
                    cache.Remove("posts", "id");
                    break;
                case "partition":
                    cache.Remove("posts");
                    break;
                case "all":
                    cache.Clear();
                    break;
            }

            fresh = cache.GetOrCreateAsync("posts", "id", () => Task.FromResult("fresh"));
            Assert.False(fresh.IsCompleted);
        }
        finally
        {
            finishSyncFactory.Set();
            finishAsyncFactory.SetResult("old");
            finishOtherFactory.SetResult("other");
        }

        Assert.Equal("old", await original.WaitAsync(Timeout, cancellation));
        Assert.Equal("fresh", await fresh.WaitAsync(Timeout, cancellation));
        Assert.Equal("fresh", cache.GetOrCreate("posts", "id", () => "uncached"));
        Assert.Equal("other", await other.WaitAsync(Timeout, cancellation));
        Assert.Equal(scope == "all" ? "reloaded" : "other",
            cache.GetOrCreate(otherPartition, "other-id", () => "reloaded"));
        Assert.Equal(0, cache.ActiveKeyLockCount);
    }

    [Fact]
    public async Task Remove_DelayedEvictionOfOldValue_KeepsReplacementTracked()
    {
        using var storage = new MemoryCache(new MemoryCacheOptions());
        ICacheEntry? firstEntry = null;
        using var cache = new MemoryCacheAside(new ObservedMemoryCache(storage, entry => firstEntry ??= entry));
        var cancellation = TestContext.Current.CancellationToken;
        var delayedEviction = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);

        cache.GetOrCreate("posts", "id", () => "first");
        var registration = Assert.Single(firstEntry!.PostEvictionCallbacks);
        var callback = registration.EvictionCallback!;
        registration.EvictionCallback = (key, value, reason, state) =>
            delayedEviction.SetResult(() => callback(key, value, reason, state));

        cache.Remove("posts", "id");
        var finishEviction = await delayedEviction.Task.WaitAsync(Timeout, cancellation);
        cache.GetOrCreate("posts", "id", () => "replacement");
        finishEviction();

        cache.Remove("posts");
        Assert.False(storage.TryGetValue("posts::id", out _));
    }

    [Theory]
    [InlineData("news::local", "top", "news", "local::top")]
    [InlineData("posts:", "id", "posts", ":id")]
    public async Task GetOrCreate_AmbiguousStringKeys_StayIsolated(
        string firstPartition, string firstKey, string secondPartition, string secondKey)
    {
        using var storage = new MemoryCache(new MemoryCacheOptions());
        using var cache = new MemoryCacheAside(storage);

        Assert.Equal("first", cache.GetOrCreate(firstPartition, firstKey, () => "first"));
        Assert.Equal("second", await cache.GetOrCreateAsync(secondPartition, secondKey, () => Task.FromResult("second")));

        cache.Remove(firstPartition);
        Assert.Equal("second", cache.GetOrCreate(secondPartition, secondKey, () => "unexpected"));
        Assert.Equal("new first", cache.GetOrCreate(firstPartition, firstKey, () => "new first"));
        cache.Remove(secondPartition, secondKey);
        Assert.Equal("new first", cache.GetOrCreate(firstPartition, firstKey, () => "unexpected"));
        Assert.Equal("new second", cache.GetOrCreate(secondPartition, secondKey, () => "new second"));

        cache.Clear();
        Assert.Equal(0, storage.Count);
    }

    [Fact]
    public void GetOrCreate_EntriesEvicted_ReleasesAllIdleKeyLocks()
    {
        using var storage = new MemoryCache(new MemoryCacheOptions());
        using var cache = new MemoryCacheAside(storage);
        for (var index = 0; index < 100; index++)
        {
            cache.GetOrCreate("posts", index.ToString(), () => index);
        }

        Assert.Equal(0, cache.ActiveKeyLockCount);
        storage.Compact(1);
        Assert.Equal(0, storage.Count);
        Assert.Equal(0, cache.ActiveKeyLockCount);
    }

    [Fact]
    public async Task GetOrCreate_FactoriesThrow_ReleasesLocksAndAllowsRetry()
    {
        using var storage = new MemoryCache(new MemoryCacheOptions());
        using var cache = new MemoryCacheAside(storage);

        Assert.Throws<InvalidOperationException>(() =>
            cache.GetOrCreate<string>("posts", "sync", () => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrCreateAsync("posts", "async", () => Task.FromException<string>(new InvalidOperationException())));

        Assert.Equal(0, cache.ActiveKeyLockCount);
        Assert.Equal("retried", cache.GetOrCreate("posts", "sync", () => "retried"));
        Assert.Equal("retried", await cache.GetOrCreateAsync("posts", "async", () => Task.FromResult("retried")));
    }

    [Fact]
    public async Task Dispose_WithPendingFactory_DoesNotWriteToSharedCache()
    {
        using var storage = new MemoryCache(new MemoryCacheOptions());
        using var cache = new MemoryCacheAside(storage);
        storage.Set("unrelated", "keep");
        var finishFactory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = cache.GetOrCreateAsync("posts", "id", () => finishFactory.Task);
        Assert.False(pending.IsCompleted);

        cache.Dispose();
        finishFactory.SetResult("loaded");

        Assert.Equal("loaded", await pending.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.False(storage.TryGetValue("posts::id", out _));
        Assert.Equal("keep", storage.Get<string>("unrelated"));
        Assert.Empty(cache.CachePartitions);
        Assert.Equal(0, cache.ActiveKeyLockCount);
    }

    [Fact]
    public async Task GetOrCreate_WithSizeLimit_CachesSyncAndAsyncEntries()
    {
        using var storage = new MemoryCache(new MemoryCacheOptions { SizeLimit = 2 });
        using var cache = new MemoryCacheAside(storage);

        Assert.Equal("sync", cache.GetOrCreate("posts", "sync", () => "sync"));
        Assert.Equal("async", await cache.GetOrCreateAsync("posts", "async", () => Task.FromResult("async")));

        Assert.Equal(2, storage.Count);
        Assert.Equal("sync", cache.GetOrCreate("posts", "sync", () => "unexpected"));
        Assert.Equal("async", await cache.GetOrCreateAsync("posts", "async", () => Task.FromResult("unexpected")));
    }

    [Fact]
    public async Task GetOrCreate_WithCustomEntrySize_UsesConfiguredUnits()
    {
        using var storage = new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 });
        using var cache = new MemoryCacheAside(storage, Options.Create(new CacheAsideOptions
        {
            GetEntrySize = value => Assert.IsType<string>(value).Length
        }));

        Assert.Equal("ok", cache.GetOrCreate("posts", "small", () => "ok"));
        Assert.Equal("ok", storage.Get<string>("posts::small"));

        const string largeValue = "eleven-char";
        Assert.Equal(largeValue, await cache.GetOrCreateAsync("posts", "large", () => Task.FromResult(largeValue)));
        Assert.False(storage.TryGetValue("posts::large", out _));
    }

    private sealed class ObservedMemoryCache(MemoryCache storage, Action<ICacheEntry> observe) : IMemoryCache
    {
        public bool TryGetValue(object key, out object? value) => storage.TryGetValue(key, out value);

        public ICacheEntry CreateEntry(object key)
        {
            var entry = storage.CreateEntry(key);
            observe(entry);
            return entry;
        }

        public void Remove(object key) => storage.Remove(key);

        public void Dispose() { }
    }
}
