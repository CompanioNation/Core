namespace CompanioNationPWA.Services;

/// <summary>
/// Guarantees a cache write completes even when the calling component is disposed
/// before the hub call finishes. The fetch + write run as a standalone async
/// operation that is not tied to the component's lifecycle, so navigating away
/// mid-fetch still populates the cache.
///
/// Usage (in any tab component):
///   var result = await InFlightCacheWriter.WriteAsync("cache.key", async ct =>
///       await SignalRClient.SomeHubCallAsync());
///
/// The write is best-effort: every failure is swallowed so a broken cache write can
/// never break the page.
/// </summary>
public sealed class InFlightCacheWriter
{
    private readonly TabDataCache _cache;
    private readonly ILogger<InFlightCacheWriter> _logger;

    public InFlightCacheWriter(TabDataCache cache, ILogger<InFlightCacheWriter> logger)
    {
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Fetches data and writes it to the cache, guaranteeing the write completes even
    /// if the calling component is disposed before the hub call finishes.
    /// </summary>
    /// <typeparam name="T">The data type to cache</typeparam>
    /// <param name="cacheKey">The cache key (without version/scope prefix)</param>
    /// <param name="fetchAsync">Async function that performs the hub call and returns data to cache</param>
    /// <param name="sharedPublic">True for public (anonymous) cache keys such as CompanioNitasCorner; false for per-user keys</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    public Task<T?> WriteAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T?>> fetchAsync,
        bool sharedPublic = false,
        CancellationToken cancellationToken = default) where T : class
    {
        return ExecuteWriteAsync(cacheKey, fetchAsync, sharedPublic, cancellationToken);
    }

    private async Task<T?> ExecuteWriteAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T?>> fetchAsync,
        bool sharedPublic,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            T? data = await fetchAsync(cancellationToken);
            if (data is not null)
            {
                if (sharedPublic)
                {
                    await _cache.SetPublicAsync(cacheKey, data);
                }
                else
                {
                    await _cache.SetAsync(cacheKey, data);
                }
                _logger.LogDebug("InFlightCacheWriter: cached {Key}", cacheKey);
            }
            return data;
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("InFlightCacheWriter: {Key} cancelled", cacheKey);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "InFlightCacheWriter: {Key} failed (swallowed)", cacheKey);
            return null;
        }
    }
}