using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CompanioNation.Shared;
using CompanioNationPWA.Layout;
using CompanioNationPWA.Pages;
using CompanioNationPWA.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CompanioNationPWA.Tests;

/// <summary>
/// Pins the per-tab stale-while-revalidate cache: a tab must render its cached payload
/// immediately (before the live hub call completes, and when the live call fails) and must
/// write fresh payloads back to the cache when the live call succeeds.
/// </summary>
public class TabCacheTests : UiTestBase
{
    private const int UserId = 42;
    private const string LoginGuid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

    private static string HashScope(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..32].ToLowerInvariant();

    private static string CacheKey(string key) => $"{Util.GetCurrentVersion()}:{HashScope(LoginGuid)}:{key}";

    private static string PublicCacheKey(string key) => $"{Util.GetCurrentVersion()}:public:{key}";

    private static string ToJson<T>(T value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private void SetupCached<T>(string key, T value) => SetupCachedWithFullKey(CacheKey(key), value);

    private void SetupPublicCached<T>(string key, T value) => SetupCachedWithFullKey(PublicCacheKey(key), value);

    private void SetupCachedWithFullKey<T>(string fullKey, T value)
    {
        Context.JSInterop
            .Setup<string>("cnTabCache.get", inv =>
                inv.Arguments.Count == 1 && (string?)inv.Arguments[0] == fullKey)
            .SetResult(ToJson(value));
    }

    private void SetLoggedInUser()
    {
        SignalRClient.CurrentUser = new UserDetails { UserId = UserId, LoginToken = Guid.Parse(LoginGuid) };
        // TabDataCache scopes keys by the persisted login token, so stub the localStorage
        // read the cache key builder issues.
        Context.JSInterop
            .Setup<string>("localStorage.getItem", inv =>
                inv.Arguments.Count == 1 && (string?)inv.Arguments[0] == "loginGuid")
            .SetResult(LoginGuid);
    }

    [Fact]
    public void WhenMessagesOpensWithCachedConversationsThenTheyShowBeforeTheLiveCallCompletes()
    {
        SetLoggedInUser();
        SetupCached("messages.conversations", new List<UserConversation>
        {
            new() { UserId = 7, Name = "Cached Friend", NewestMessage = 1, Photos = new(), Reviews = new() },
        });

        var gate = new TaskCompletionSource<List<UserConversation>?>();
        SignalRClient.GetUserConversationsAsyncHandler = () => gate.Task;

        var cut = Context.Render<Messages>(p => p.AddCascadingValue<MainLayout>(new MainLayout()));

        cut.WaitForAssertion(() => Assert.Contains("Cached Friend", cut.Markup));

        // The live refresh fails (offline) — the cached list must stay on screen.
        gate.SetResult(null);
        cut.WaitForAssertion(() => Assert.Contains("Cached Friend", cut.Markup));
    }

    [Fact]
    public void WhenHomeOpensOfflineThenCachedThreadsAreShown()
    {
        SetLoggedInUser();
        SetupCached("home.threads", new List<AdviceThread>
        {
            new() { ThreadId = 3, Title = "Cached Thread", ExchangeCount = 2, LastUpdated = DateTime.UtcNow },
        });
        SignalRClient.GetAdviceThreadsAsyncHandler = () => Task.FromResult<List<AdviceThread>?>(null);

        var cut = Context.Render<Home>();

        cut.WaitForAssertion(() => Assert.Contains("Cached Thread", cut.Markup));
    }

    [Fact]
    public void WhenFindCompanionOpensOfflineThenCachedResultsAreShown()
    {
        SetLoggedInUser();
        SetupCached("find.results", new
        {
            companions = new List<Companion>
            {
                new() { UserId = 9, Name = "Cached Companion", Images = new(), Reviews = new() },
            },
            expanded = new List<Companion>(),
        });
        SignalRClient.FindCompanionsAsyncHandler = _ => Task.FromResult<List<Companion>?>(null);

        var cut = Context.Render<FindCompanion>();

        cut.WaitForAssertion(() => Assert.Contains("Cached Companion", cut.Markup));
    }

    [Fact]
    public void WhenLinkOpensOfflineThenCachedLinkedUsersAreShown()
    {
        SetLoggedInUser();
        SetupCached("link.linkedUsers", new List<LinkedUser>
        {
            new() { UserId = 11, ConnectionId = 5, Name = "Cached Link", DateLinked = DateTime.UtcNow, Photos = new() },
        });
        SignalRClient.GetLinkedUsersAsyncHandler = () => Task.FromResult<List<LinkedUser>?>(null);

        var cut = Context.Render<Link>();

        cut.WaitForAssertion(() => Assert.Contains("Cached Link", cut.Markup));
    }

    [Fact]
    public void WhenCompanionitaCornerOpensOfflineThenCachedAdviceIsShown()
    {
        SetLoggedInUser();
        var advice = new CompanioNitaAdvice
        {
            AdviceId = 5,
            DateCreated = new DateTime(2026, 1, 2),
            Advice = "<p>Cached advice body</p>",
        };
        string culture = CultureService.GetCurrentCulture();
        SetupPublicCached($"corner.advice.{culture}.5", advice);
        SetupPublicCached($"corner.list.{culture}.0", new List<CompanioNitaAdvice> { advice });
        SignalRClient.GetCompanionitaAdviceByIdHandler = _ => Task.FromResult<CompanioNitaAdvice?>(null);
        SignalRClient.GetCompanionitaAdviceHandler = (_, _) => Task.FromResult<List<CompanioNitaAdvice>?>(null);

        var cut = Context.Render<CompanioNitasCorner>(p => p.Add(x => x.adviceId, 5));

        cut.WaitForAssertion(() => Assert.Contains("Cached advice body", cut.Markup));
    }

    [Fact]
    public void WhenLiveConversationsSucceedThenTheCacheIsUpdated()
    {
        SetLoggedInUser();
        SignalRClient.GetUserConversationsAsyncHandler = () => Task.FromResult<List<UserConversation>?>(
            new List<UserConversation>
            {
                new() { UserId = 7, Name = "Live Friend", NewestMessage = 1, Photos = new(), Reviews = new() },
            });

        var cut = Context.Render<Messages>(p => p.AddCascadingValue<MainLayout>(new MainLayout()));

        cut.WaitForAssertion(() => Assert.Contains("Live Friend", cut.Markup));

        string expectedKey = CacheKey("messages.conversations");
        bool wroteCache = Context.JSInterop.Invocations.Identifiers.Contains("cnTabCache.set")
            && Context.JSInterop.Invocations["cnTabCache.set"]
                .Any(i => i.Arguments.Count >= 1 && (string?)i.Arguments[0] == expectedKey);
        Assert.True(wroteCache, "expected the live conversation list to be written to the tab cache");
    }

    [Fact]
    public async Task WhenLoginTokenIsUnavailableThenPrivateCacheFailsClosed()
    {
        var cache = Context.Services.GetRequiredService<TabDataCache>();

        await cache.SetAsync("messages.conversations", new List<UserConversation>());
        var result = await cache.GetAsync<List<UserConversation>>("messages.conversations");

        Assert.Null(result);
        Assert.DoesNotContain(Context.JSInterop.Invocations,
            i => i.Identifier == "cnTabCache.get" || i.Identifier == "cnTabCache.set");
    }

    [Fact]
    public async Task PrivateCacheKeyDoesNotContainRawLoginToken()
    {
        SetLoggedInUser();
        var cache = Context.Services.GetRequiredService<TabDataCache>();

        await cache.SetAsync("messages.conversations", new List<UserConversation>());

        var setCall = Context.JSInterop.Invocations["cnTabCache.set"].Single();
        string key = (string)setCall.Arguments[0]!;
        Assert.Equal(CacheKey("messages.conversations"), key);
        Assert.DoesNotContain(LoginGuid, key);
    }

    [Fact]
    public async Task WhenOlderConversationFinishesAfterNewSelectionThenItDoesNotOverwriteTheThread()
    {
        SetLoggedInUser();
        var conversations = new List<UserConversation>
        {
            new() { UserId = 7, Name = "First Friend", NewestMessage = 2, Photos = new(), Reviews = new() },
            new() { UserId = 8, Name = "Second Friend", NewestMessage = 1, Photos = new(), Reviews = new() },
        };
        SetupCached("messages.conversations", conversations);

        var gate7 = new TaskCompletionSource<List<UserMessage>?>();
        SignalRClient.GetUserConversationsAsyncHandler = () => Task.FromResult<List<UserConversation>?>(conversations);
        SignalRClient.GetMessagesWithUserAsyncHandler = id => id == 7
            ? gate7.Task
            : Task.FromResult<List<UserMessage>?>(new List<UserMessage>
            {
                new() { FromUserId = 8, ToUserId = UserId, MessageText = "Second thread message" },
            });

        var cut = Context.Render<Messages>(p => p
            .AddCascadingValue<MainLayout>(new MainLayout())
            .Add(x => x.userId, 7));
        cut.WaitForAssertion(() => Assert.Contains("Second Friend", cut.Markup));

        cut.FindAll(".user-item").First(e => e.TextContent.Contains("Second Friend")).Click();
        cut.WaitForAssertion(() => Assert.Contains("Second thread message", cut.Markup));

        gate7.SetResult(new List<UserMessage>
        {
            new() { FromUserId = 7, ToUserId = UserId, MessageText = "First thread message" },
        });
        await Task.Delay(100);

        Assert.Contains("Second thread message", cut.Markup);
        Assert.DoesNotContain("First thread message", cut.Markup);
    }

    [Fact]
    public void WhenSwitchingOfflineToAConversationWithoutCacheThenPreviousThreadMessagesAreNotShown()
    {
        SetLoggedInUser();
        var conversations = new List<UserConversation>
        {
            new() { UserId = 7, Name = "First Friend", NewestMessage = 2, Photos = new(), Reviews = new() },
            new() { UserId = 8, Name = "Second Friend", NewestMessage = 1, Photos = new(), Reviews = new() },
        };
        SetupCached("messages.conversations", conversations);

        SignalRClient.GetUserConversationsAsyncHandler = () => Task.FromResult<List<UserConversation>?>(conversations);
        SignalRClient.GetMessagesWithUserAsyncHandler = id => id == 7
            ? Task.FromResult<List<UserMessage>?>(new List<UserMessage>
            {
                new() { FromUserId = 7, ToUserId = UserId, MessageText = "First thread message" },
            })
            : Task.FromResult<List<UserMessage>?>(null);

        var cut = Context.Render<Messages>(p => p
            .AddCascadingValue<MainLayout>(new MainLayout())
            .Add(x => x.userId, 7));
        cut.WaitForAssertion(() => Assert.Contains("First thread message", cut.Markup));

        cut.FindAll(".user-item").First(e => e.TextContent.Contains("Second Friend")).Click();
        cut.WaitForAssertion(() => Assert.Contains("Messages_MessagesLoadError", cut.Markup));

        Assert.DoesNotContain("First thread message", cut.Markup);
    }

    [Fact]
    public async Task WhenOlderThreadFinishesAfterNewSelectionThenItDoesNotOverwriteExchanges()
    {
        SetLoggedInUser();
        var threads = new List<AdviceThread>
        {
            new() { ThreadId = 1, Title = "First Thread", ExchangeCount = 1, LastUpdated = DateTime.UtcNow },
            new() { ThreadId = 2, Title = "Second Thread", ExchangeCount = 1, LastUpdated = DateTime.UtcNow },
        };
        SetupCached("home.threads", threads);

        var gate1 = new TaskCompletionSource<List<AdviceExchange>?>();
        SignalRClient.GetActiveThreadIdAsyncHandler = () => Task.FromResult(1);
        SignalRClient.GetAdviceThreadsAsyncHandler = () => Task.FromResult<List<AdviceThread>?>(threads);
        SignalRClient.GetAdviceExchangesAsyncHandler = id => id == 1
            ? gate1.Task
            : Task.FromResult<List<AdviceExchange>?>(new List<AdviceExchange>
            {
                new() { ExchangeId = 1, Prompt = "Second thread exchange" },
            });

        var cut = Context.Render<Home>();
        cut.WaitForAssertion(() => Assert.Contains("Second Thread", cut.Markup));

        cut.FindAll(".conversation-item").First(e => e.TextContent.Contains("Second Thread")).Click();
        cut.WaitForAssertion(() => Assert.Contains("Second thread exchange", cut.Markup));

        gate1.SetResult(new List<AdviceExchange>
        {
            new() { ExchangeId = 2, Prompt = "First thread exchange" },
        });
        await Task.Delay(100);

        Assert.Contains("Second thread exchange", cut.Markup);
        Assert.DoesNotContain("First thread exchange", cut.Markup);
    }
}
