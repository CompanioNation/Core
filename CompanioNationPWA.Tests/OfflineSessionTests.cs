using System.Text.Json;
using CompanioNation.Shared;
using CompanioNationPWA;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CompanioNationPWA.Tests;

/// <summary>
/// Pins the offline session fallback: when the browser is offline, <see cref="CompanioNationSignalRClient.Initialize"/>
/// must restore the cached profile for the persisted login token so the logged-in shell (and its
/// cached tab data) renders instead of the entry page — and must never accept a cache written
/// for a different token.
/// </summary>
public class OfflineSessionTests
{
    private const string Token = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task WhenOfflineAndCachedSessionMatchesLoginTokenThenInitializeRestoresCurrentUser()
    {
        using var ctx = new BunitContext();
        var user = new UserDetails { UserId = 42, Name = "Cached User" };
        var js = new StubJsRuntime
        {
            LoginGuid = Token,
            Offline = true,
            CachedSession = JsonSerializer.Serialize(new { Token, User = user }),
        };
        var client = new CompanioNationSignalRClient(
            js, ctx.Services.GetRequiredService<NavigationManager>(), NewConfig());

        await client.Initialize();

        Assert.NotNull(client.CurrentUser);
        Assert.Equal(42, client.CurrentUser!.UserId);
        Assert.Equal("Cached User", client.CurrentUser.Name);
    }

    [Fact]
    public async Task WhenOfflineAndCachedSessionIsForADifferentTokenThenCurrentUserStaysNull()
    {
        using var ctx = new BunitContext();
        var user = new UserDetails { UserId = 42, Name = "Cached User" };
        var js = new StubJsRuntime
        {
            LoginGuid = Token,
            Offline = true,
            CachedSession = JsonSerializer.Serialize(new { Token = "22222222-2222-2222-2222-222222222222", User = user }),
        };
        var client = new CompanioNationSignalRClient(
            js, ctx.Services.GetRequiredService<NavigationManager>(), NewConfig());

        await client.Initialize();

        Assert.Null(client.CurrentUser);
    }

    [Fact]
    public async Task WhenOfflineAndNoCachedSessionThenCurrentUserStaysNull()
    {
        using var ctx = new BunitContext();
        var js = new StubJsRuntime { LoginGuid = Token, Offline = true };
        var client = new CompanioNationSignalRClient(
            js, ctx.Services.GetRequiredService<NavigationManager>(), NewConfig());

        await client.Initialize();

        Assert.Null(client.CurrentUser);
    }

    private static IConfiguration NewConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SignalR:HubUrl"] = "" })
            .Build();

    private sealed class StubJsRuntime : IJSRuntime
    {
        public string? LoginGuid { get; init; }
        public bool Offline { get; init; }
        public string? CachedSession { get; init; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            object? result = null;

            if (identifier == "localStorage.getItem")
            {
                string key = args is { Length: > 0 } ? args[0]?.ToString() ?? string.Empty : string.Empty;
                if (key == "loginGuid") result = LoginGuid;
                else if (key == "cachedSession") result = CachedSession;
            }
            else if (identifier == "cnIsOffline")
            {
                result = Offline;
            }

            return result is null
                ? ValueTask.FromResult(default(TValue)!)
                : ValueTask.FromResult((TValue)result);
        }
    }
}
