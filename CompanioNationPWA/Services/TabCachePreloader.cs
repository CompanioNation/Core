using CompanioNation.Shared;

namespace CompanioNationPWA.Services;

/// <summary>
/// Background cache preloader that populates all tab caches on app startup.
/// Runs once after the SignalR handshake completes, firing parallel hub calls
/// for each tab's data and writing results to the IndexedDB cache via TabDataCache.
/// Best-effort: all failures are swallowed so a broken preload can never break the app.
/// </summary>
public sealed class TabCachePreloader
{
    private readonly ICompanioNationSignalRClient _signalR;
    private readonly TabDataCache _cache;
    private readonly ILogger<TabCachePreloader> _logger;

    public TabCachePreloader(
        ICompanioNationSignalRClient signalR,
        TabDataCache cache,
        ILogger<TabCachePreloader> logger)
    {
        _signalR = signalR;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Preloads all tab caches in parallel. Call once on app startup after the
    /// SignalR handshake has resolved CurrentUser.
    /// </summary>
    public async Task PreloadAllAsync(CancellationToken cancellationToken = default)
    {
        // Wait for the handshake to complete so CurrentUser is available
        if (_signalR.CurrentUser is null)
        {
            try
            {
                await _signalR.Initialize();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TabCachePreloader: handshake failed, skipping preload");
                return;
            }
        }

        if (_signalR.CurrentUser is null)
        {
            _logger.LogInformation("TabCachePreloader: no authenticated user, skipping preload");
            return;
        }

        _logger.LogInformation("TabCachePreloader: starting background preload for all tabs");

        // Fire all preload tasks in parallel - each is independent and best-effort
        var tasks = new List<Task>
        {
            PreloadHomeTabAsync(cancellationToken),
            PreloadFindCompanionTabAsync(cancellationToken),
            PreloadMessagesTabAsync(cancellationToken),
            PreloadLinkedUsersAsync(cancellationToken),
            PreloadCompanioNitasCornerTabAsync(cancellationToken),
            PreloadSettingsTabAsync(cancellationToken),
        };

        // Wait for all to complete (or timeout), but don't throw on failure
        try
        {
            await Task.WhenAll(tasks);
            _logger.LogInformation("TabCachePreloader: all tab preloads completed");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TabCachePreloader: one or more preload tasks failed (swallowed)");
        }
    }

    private async Task PreloadHomeTabAsync(CancellationToken ct)
    {
        try
        {
            var threads = await _signalR.GetAdviceThreadsAsync();
            if (threads is { Count: > 0 })
            {
                await _cache.SetAsync("home.threads", threads);
                _logger.LogDebug("TabCachePreloader: cached {Count} advice threads", threads.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TabCachePreloader: Home tab preload failed (swallowed)");
        }
    }

    private async Task PreloadFindCompanionTabAsync(CancellationToken ct)
    {
        try
        {
            // Preload filter badges (public-ish data, but user-scoped)
            var badgesResult = await _signalR.GetSearchFilterBadgesAsync();
            if (badgesResult.IsSuccess && badgesResult.Data is { Count: > 0 })
            {
                await _cache.SetAsync("find.badges", badgesResult.Data);
                _logger.LogDebug("TabCachePreloader: cached {Count} filter badges", badgesResult.Data.Count);
            }

            // Note: FindCompanions requires search criteria, so we don't preload results.
            // The cache will be populated on first user search.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TabCachePreloader: FindCompanion tab preload failed (swallowed)");
        }
    }

    private async Task PreloadMessagesTabAsync(CancellationToken ct)
    {
        try
        {
            var conversations = await _signalR.GetUserConversationsAsync();
            if (conversations is { Count: > 0 })
            {
                await _cache.SetAsync("messages.conversations", conversations);
                _logger.LogDebug("TabCachePreloader: cached {Count} conversations", conversations.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TabCachePreloader: Messages tab preload failed (swallowed)");
        }
    }

    private async Task PreloadLinkedUsersAsync(CancellationToken ct)
    {
        try
        {
            // One fetch feeds both the Link tab and Settings' reviews-about-me cache,
            // so this runs only once instead of draining the network twice.
            var linkedUsers = await _signalR.GetLinkedUsersAsync();
            if (linkedUsers is { Count: > 0 })
            {
                await _cache.SetAsync("link.linkedUsers", linkedUsers);
                await _cache.SetAsync("settings.linkedUsers", linkedUsers);
                _logger.LogDebug("TabCachePreloader: cached {Count} linked users (Link + Settings)", linkedUsers.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TabCachePreloader: LinkedUsers preload failed (swallowed)");
        }
    }

    private async Task PreloadCompanioNitasCornerTabAsync(CancellationToken ct)
    {
        try
        {
            // Preload first page of advice list (public scope). The count must match
            // CompanioNitasCorner.pageSize so page 0's cached shape matches the live page.
            var advice = await _signalR.GetCompanionitaAdvice(0, 5);
            if (advice is { Count: > 0 })
            {
                string culture = CultureService.GetCurrentCulture();
                await _cache.SetPublicAsync($"corner.list.{culture}.0", advice);
                _logger.LogDebug("TabCachePreloader: cached {Count} advice items (page 0)", advice.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TabCachePreloader: CompanioNitasCorner tab preload failed (swallowed)");
        }
    }

    private async Task PreloadSettingsTabAsync(CancellationToken ct)
    {
        try
        {
            // Preload user images
            var images = await _signalR.GetUserImagesAsync();
            if (images is { Count: > 0 })
            {
                await _cache.SetAsync("settings.images", images.OrderByDescending(i => i.DateCreated).ToList());
                _logger.LogDebug("TabCachePreloader: cached {Count} user images", images.Count);
            }

            // Preload user badges
            if (_signalR.CurrentUser is UserDetails user)
            {
                var badgesResult = await _signalR.GetUserBadgesAsync(user.UserId);
                if (badgesResult.IsSuccess && badgesResult.Data is { Count: > 0 })
                {
                    await _cache.SetAsync("settings.badges", badgesResult.Data);
                    _logger.LogDebug("TabCachePreloader: cached {Count} user badges", badgesResult.Data.Count);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TabCachePreloader: Settings tab preload failed (swallowed)");
        }
    }
}