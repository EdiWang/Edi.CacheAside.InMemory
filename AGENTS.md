# AGENTS.md

## Repository and tooling

- This .NET 10 library implements process-local cache-aside behavior over `IMemoryCache`. Use the .NET SDK for builds and tests. Java and tools that require a JDK or JRE are prohibited.
- The [solution](src/Edi.CacheAside.InMemory.slnx), [library](src/Edi.CacheAside.InMemory/), and [tests](src/Edi.CacheAside.InMemory.Tests/) live under `src/`. Keep dependencies local to the in-memory use case. Add distributed caching or background infrastructure only when explicitly requested.

## Build and test

For code changes, run the Release build and test commands from the repository root. The test project is an executable xUnit v3 project, so follow the `dotnet run` command used in [CI](.github/workflows/dotnet.yml).

```sh
cd src
dotnet build --configuration Release
dotnet run --project ./Edi.CacheAside.InMemory.Tests/Edi.CacheAside.InMemory.Tests.csproj --configuration Release --no-build
```

For packaging changes, run `dotnet pack --configuration Release -o nupkg` from `src/`. Change NuGet metadata in the library project only when the task requires it.

## Cache behavior to preserve

- `MemoryCacheAside` implements `ICacheAside`. Return cached values on hits. On misses, run the factory and cache its result. Keep sync and async calls coordinated by the same per-key lock so concurrent misses share a successful fill. Recheck the cache after acquiring the lock.
- Keep `partition::key` for segments without colons and use the structured key for segments containing colons. Preserve single-key, partition, and full invalidation. Affected factories already running may return their results to callers, but those results must stay out of the cache. Each eviction callback must remove only its own entry from partition tracking.
- A per-call expiration overrides `CacheAsideOptions.DefaultExpiration`. Preserve absolute expiration and the existing behavior when neither value is set.
- Keep `Dispose()` idempotent. Cache operations on a disposed instance throw `ObjectDisposedException` when called with valid arguments.

## Changes and regression tests

- Keep changes focused. Preserve public signatures and behavior unless the user requests a breaking change. Follow the existing C# style, including file-scoped namespaces, nullable annotations in the library, and guard helpers such as `ArgumentException.ThrowIfNullOrWhiteSpace` and `ArgumentNullException.ThrowIfNull`.
- Add or update xUnit tests for changes to cache behavior, options, or dependency injection. Name tests `Method_Condition_ExpectedResult`. Use Moq to verify `IMemoryCache` interactions and a real `MemoryCache` for concurrency, expiration, and eviction. Cover both sync and async entry points when changing shared behavior.
- Update [README.md](README.md) when public usage, options, DI registration, target frameworks, or documented cache behavior change. Check examples against `ICacheAside` and `AddInMemoryCacheAside`. The cache methods take parameterless factory delegates and an optional `TimeSpan?` expiration.
