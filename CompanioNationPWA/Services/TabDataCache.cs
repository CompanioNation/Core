using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CompanioNation.Shared;
using Microsoft.JSInterop;

namespace CompanioNationPWA.Services;

/// <summary>
/// Per-tab, per-user client-side cache backed by IndexedDB (wwwroot/js/tab-cache.js).
///
/// Invariant: a tab reads its cache first so it renders immediately (even when the
/// network is slow or absent), then refreshes from the hub and writes the fresh
/// payload back only when the live call succeeded. The cache is best-effort — every
/// failure is swallowed so a broken cache can never break a page.
///
/// Private keys are scoped by app version and a hash of the persisted login token
/// (read straight from localStorage, so the scope is correct even before the SignalR
/// handshake resolves <see cref="ICompanioNationSignalRClient.CurrentUser"/>). If the
/// token cannot be read, private cache operations fail closed (no read or write).
/// Public pages such as CompanioNitasCorner use the explicit public methods, which
/// share a "public" scope.
/// </summary>
public sealed class TabDataCache
{
    private readonly IJSRuntime _js;
    private readonly ICompanioNationSignalRClient _signalR;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public TabDataCache(IJSRuntime js, ICompanioNationSignalRClient signalR)
    {
        _js = js;
        _signalR = signalR;
    }

    private async Task<string?> BuildKeyAsync(string key, bool sharedPublic)
    {
        if (_signalR.IsPrerendering) return null;

        string scope;
        if (sharedPublic)
        {
            scope = "public";
        }
        else
        {
            // The login token is available from localStorage before the first handshake
            // completes, unlike CurrentUser (which is null on a cold/offline boot). Hash it
            // so the raw token never appears in cache keys.
            try
            {
                string? loginGuid = await _js.InvokeAsync<string?>("localStorage.getItem", "loginGuid");
                if (string.IsNullOrWhiteSpace(loginGuid)) return null;
                scope = HashScope(loginGuid);
            }
            catch
            {
                return null;
            }
        }

        return $"{Util.GetCurrentVersion()}:{scope}:{key}";
    }

    private static string HashScope(string token)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private async Task<T?> GetAsync<T>(string key, bool sharedPublic)
    {
        string? fullKey = await BuildKeyAsync(key, sharedPublic);
        if (fullKey is null) return default;

        try
        {
            string? json = await _js.InvokeAsync<string?>("cnTabCache.get", fullKey);
            if (string.IsNullOrWhiteSpace(json)) return default;
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch
        {
            return default;
        }
    }

    private async Task SetAsync<T>(string key, T value, bool sharedPublic)
    {
        string? fullKey = await BuildKeyAsync(key, sharedPublic);
        if (fullKey is null || value is null) return;

        try
        {
            string json = JsonSerializer.Serialize(value, JsonOptions);
            await _js.InvokeVoidAsync("cnTabCache.set", fullKey, json);
        }
        catch
        {
            // Best-effort cache write.
        }
    }

    public Task<T?> GetAsync<T>(string key) => GetAsync<T>(key, sharedPublic: false);

    public Task SetAsync<T>(string key, T value) => SetAsync(key, value, sharedPublic: false);

    public Task<T?> GetPublicAsync<T>(string key) => GetAsync<T>(key, sharedPublic: true);

    public Task SetPublicAsync<T>(string key, T value) => SetAsync(key, value, sharedPublic: true);

    public async Task RemoveAsync(string key)
    {
        string? fullKey = await BuildKeyAsync(key, sharedPublic: false);
        if (fullKey is null) return;

        try
        {
            await _js.InvokeVoidAsync("cnTabCache.remove", fullKey);
        }
        catch
        {
            // Best-effort cache removal.
        }
    }

    public async Task ClearAsync()
    {
        if (_signalR.IsPrerendering) return;

        try
        {
            await _js.InvokeVoidAsync("cnTabCache.clear");
        }
        catch
        {
            // Best-effort cache clear.
        }
    }
}
