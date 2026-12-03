using System.Net;
using System.Text.Json;
using CodexSwitcher.App.Features.CodexDesktopBalance;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Common.Storage;
using CodexSwitcher.Infra.Providers.Inspection;
using CodexSwitcher.Infra.Providers.Secrets;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Inspection;
using ProviderKit = Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Core.Tests;

public sealed class ApiUsageHistoryTests
{
    private const string Origin = "https://relay.example";
    private const string AccountToken = "synthetic-account-token";
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1796256000);
    private static readonly ProviderUsagePeriod Period = new(Start, Start.AddDays(1));

    [Fact]
    public async Task AnalyticsRefreshBoundsThreeHundredProfileRequestsAndSkipsTheDisabledConnection()
    {
        using var root = new TempDir();
        var profiles = new ApiProviderStore(new PhysicalFileSystem(), root.Combine("profiles.json"));
        var configured = Enumerable.Range(0, 300).Select(index => new ApiProviderProfile
        {
            Nickname = $"Fixture {index}",
            BaseUrl = Origin + "/v1",
            MultiplexerEnabled = index != 0,
        }).ToArray();
        profiles.SaveAll(configured);
        var disabled = configured[0].Id;
        var pending = new TaskCompletionSource<ApiProviderSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspection = new SchedulerInspection(pending.Task);
        var scheduler = new CodexDesktopBalanceBillingRefresh(inspection);

        var tasks = profiles.GetAll().Select(profile => scheduler.Schedule(profile, "synthetic-revision", CancellationToken.None)).ToArray();
        Assert.Equal(300, tasks.Length);
        Assert.Equal(4, inspection.Profiles.Count);
        Assert.DoesNotContain(disabled, inspection.Profiles);
        Assert.Equal(4, tasks.Count(task => !task.IsCompleted));
        pending.SetResult(new ApiProviderSnapshot());
        await Task.WhenAll(tasks);
        Assert.Equal(4, inspection.Profiles.Count);
    }

    [Fact]
    public async Task HistoryPersistsInAccountScopeAndDisabledProfilesKeepTheLastObservation()
    {
        using var root = new TempDir();
        var files = new PhysicalFileSystem();
        var secrets = new ApiKeySecretStore(new DpapiSecretProtector(), files, root.Combine("keys"));
        var profiles = new ApiProviderStore(files, root.Combine("providers.json"), secrets);
        var first = CreateProfile(profiles, secrets);
        var second = CreateProfile(profiles, secrets);
        var store = new ApiUsageAnalyticsStore(files, root.Combine("usage"));
        using var handler = new HistoryHandler((_, _) => Task.FromResult(Response(21)));
        using var client = new HttpClient(handler);
        using var inspector = CreateInspector(client);
        using var service = new ApiUsageHistoryService(profiles, secrets, store, inspector);

        await service.RefreshAsync(first.Id, Period);
        Assert.False(service.Read(first.Id).IsConfigured);
        Assert.False(service.ConfigureNewApiAccount(first.Id, "https://different.example", 42, AccountToken));
        Assert.Equal(0, handler.Calls);
        Assert.True(service.ConfigureNewApiAccount(first.Id, Origin, 42, AccountToken));
        await service.RefreshAsync(first.Id, Period);
        using var reopened = new ApiUsageHistoryService(profiles, secrets, new ApiUsageAnalyticsStore(files, root.Combine("usage")), inspector);
        var history = Assert.IsType<ProviderUsageHistory>(reopened.Read(first.Id).History);
        Assert.Equal(ProviderMetricScope.Account, history.Scope);
        Assert.Equal(21m, Assert.Single(history.Records).Amount);
        Assert.Null(reopened.Read(second.Id).History);
        Assert.DoesNotContain(AccountToken, File.ReadAllText(Assert.Single(Directory.GetFiles(root.Combine("usage")))), StringComparison.Ordinal);

        Assert.True(profiles.SetMultiplexerEnabled(first.Id, false));
        await reopened.RefreshAsync(first.Id, Period);
        Assert.Equal(1, handler.Calls);
        Assert.True(reopened.Read(first.Id).IsStale);
        Assert.False(reopened.Read(first.Id).CanRefresh);
        Assert.Equal(21m, Assert.Single(reopened.Read(first.Id).History!.Records).Amount);

        reopened.Clear(first.Id, disconnect: true);
        Assert.False(reopened.Read(first.Id).IsConfigured);
        Assert.Empty(Directory.GetFiles(root.Combine("usage")));
    }

    [Fact]
    public async Task ADelayedPageCannotRepopulateClearedHistoryOrAnotherProfile()
    {
        using var root = new TempDir();
        var files = new PhysicalFileSystem();
        var secrets = new ApiKeySecretStore(new DpapiSecretProtector(), files, root.Combine("keys"));
        var profiles = new ApiProviderStore(files, root.Combine("providers.json"), secrets);
        var first = CreateProfile(profiles, secrets);
        var second = CreateProfile(profiles, secrets);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new HistoryHandler(async (call, token) =>
        {
            if (call != 1) return Response(83);
            requestStarted.TrySetResult();
            await release.Task.WaitAsync(token);
            return Response(21);
        });
        using var client = new HttpClient(handler);
        using var inspector = CreateInspector(client);
        using var service = new ApiUsageHistoryService(profiles, secrets, new ApiUsageAnalyticsStore(files, root.Combine("usage")), inspector);
        Assert.True(service.ConfigureNewApiAccount(first.Id, Origin, 42, AccountToken));
        Assert.True(service.ConfigureNewApiAccount(second.Id, Origin, 42, AccountToken));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = service.RefreshAsync(first.Id, Period, timeout.Token);
        await requestStarted.Task.WaitAsync(timeout.Token);
        await service.RefreshAsync(second.Id, Period, timeout.Token);
        service.Clear(first.Id, disconnect: false);
        release.SetResult();
        await pending;

        Assert.Null(service.Read(first.Id).History);
        Assert.Equal(83m, Assert.Single(service.Read(second.Id).History!.Records).Amount);
        Assert.Equal(2, handler.Calls);
    }

    private static ApiProviderProfile CreateProfile(ApiProviderStore profiles, ApiKeySecretStore secrets)
    {
        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            BaseUrl = Origin + "/v1",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
        };
        secrets.SaveApiKey(id, "synthetic-inference-key");
        profiles.Save(profile);
        return profile;
    }

    private static ProviderKit.ProviderInspectionService CreateInspector(HttpClient client) =>
        new(new ProviderKit.ProviderProbePlanner(), new ProviderKit.SafeProviderHttpTransport(client),
            new ProviderKit.ProviderProbeResponseMapper());

    private static HttpResponseMessage Response(int quota) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            success = true,
            data = new
            {
                page = 1,
                page_size = 50,
                total = 1,
                items = new[]
                {
                    new { request_id = "synthetic-request", type = 2, quota, user_id = 42, created_at = Start.ToUnixTimeSeconds() },
                },
            },
        })),
    };

    private sealed class HistoryHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(AccountToken, request.Headers.Authorization?.Parameter);
            Assert.Equal("/api/log/self", request.RequestUri!.AbsolutePath);
            return respond(Interlocked.Increment(ref _calls), cancellationToken);
        }
    }

    private sealed class SchedulerInspection(Task<ApiProviderSnapshot> pending) : IProviderInspectionService
    {
        public List<Guid> Profiles { get; } = [];

        public Task<ApiProviderSnapshot> InspectForAnalyticsAsync(Guid providerProfileId, CancellationToken cancellationToken = default)
        {
            Profiles.Add(providerProfileId);
            return pending.WaitAsync(cancellationToken);
        }

        public Task<ApiProviderSnapshot> InspectAsync(Guid providerProfileId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Analytics should use the enabled-profile entry point.");

        public Task<ApiProviderSnapshot> DiscoverModelsAsync(Guid providerProfileId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Analytics should use the inspection boundary.");
    }
}
