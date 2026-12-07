namespace Edi.CacheAside.InMemory;

public class CacheAsideOptions
{
    public TimeSpan? DefaultExpiration { get; set; }

    /// <summary>
    /// Calculates a non-negative entry size in the same units as the cache's size limit.
    /// Each entry counts as one unit when no calculator is provided.
    /// </summary>
    public Func<object?, long>? GetEntrySize { get; set; }
}
