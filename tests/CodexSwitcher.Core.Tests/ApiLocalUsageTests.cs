using Codex.RuntimeKit.AppServer.Usage;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Common.Storage;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Core.Tests;

public sealed class ApiLocalUsageTests
{
    [Fact]
    public void LocalMeasurementsDeduplicateAcrossRestartAndKeepTheSourceOfAMigratedChat()
    {
        using var root = new TempDir();
        var files = new PhysicalFileSystem();
        var original = new ApiUsageAnalyticsStore(files, root.Combine("usage"));
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var logical = Guid.NewGuid();
        var keyA = Guid.NewGuid();
        var keyB = Guid.NewGuid();
        var worker = Guid.NewGuid();
        original.SetLocalCollection(profileA, enabled: true);
        original.SetLocalCollection(profileB, enabled: true);
        var time = DateTimeOffset.UtcNow;
        var period = new ProviderUsagePeriod(time.AddMinutes(-1), time.AddMinutes(1));

        var initial = new CodexApiTokenObservation(profileA, keyA, "key-revision-a", "profile-revision-a", logical,
            logical, "turn-a", Guid.NewGuid(), worker, time, Counts(100), Counts(10));
        original.RecordLocalUsage(initial);
        original.RecordLocalUsage(initial with { ObservedAt = time.AddSeconds(1) });
        var next = initial with { ObservedAt = time.AddSeconds(2), Total = Counts(130), Last = Counts(20) };
        original.RecordLocalUsage(next);
        original.RecordLocalUsage(next with { ObservedAt = time.AddSeconds(3), Total = Counts(119) });

        var reopened = new ApiUsageAnalyticsStore(files, root.Combine("usage"));
        Assert.True(reopened.ReadCollection(profileA)!.Enabled);
        reopened.RecordLocalUsage(next with { ObservedAt = time.AddSeconds(4), WorkerId = Guid.NewGuid() });
        var reset = next with
        {
            TurnId = "turn-a-reset",
            ExecutionId = Guid.NewGuid(),
            WorkerId = Guid.NewGuid(),
            ObservedAt = time.AddSeconds(5),
            Total = Counts(7),
            Last = Counts(7),
        };
        reopened.RecordLocalUsage(reset);
        reopened.RecordLocalUsage(next with { ObservedAt = time.AddSeconds(6) });

        var migrated = reset with
        {
            ProfileId = profileB,
            CredentialReference = keyB,
            CredentialRevision = "key-revision-b",
            ProfileRevision = "profile-revision-b",
            NativeThreadId = Guid.NewGuid(),
            ObservedAt = time.AddSeconds(7),
            Total = Counts(130),
            Last = Counts(27),
        };
        reopened.RecordLocalUsage(migrated);

        var a = reopened.ReadLocalHistory(profileA, period, logical);
        var b = Assert.Single(reopened.ReadLocalHistory(profileB, period, logical));
        Assert.Equal([10L, 30L, 7L], a.Select(record => record.Measured.Input));
        Assert.All(a, record => Assert.Equal(keyA, record.CredentialReference));
        Assert.Equal(27L, b.Measured.Input);
        Assert.Equal(keyB, b.CredentialReference);
        Assert.NotEqual(logical, b.NativeThreadId);
        Assert.Empty(reopened.ReadLocalHistory(profileB, period, Guid.NewGuid()));
    }

    [Fact]
    public void CollectionIsOptInAndClearingRejectsAnAlreadyQueuedObservation()
    {
        using var root = new TempDir();
        var store = new ApiUsageAnalyticsStore(new PhysicalFileSystem(), root.Combine("usage"));
        var profile = Guid.NewGuid();
        var thread = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow;
        var period = new ProviderUsagePeriod(time.AddMinutes(-1), time.AddMinutes(1));
        var sample = new CodexApiTokenObservation(profile, Guid.NewGuid(), "key", "profile", thread,
            thread, "turn", Guid.NewGuid(), Guid.NewGuid(), time, Counts(10), Counts(10));
        store.RecordLocalUsage(sample);
        Assert.Empty(store.ReadLocalHistory(profile, period));

        store.SetLocalCollection(profile, enabled: true);
        sample = sample with { ObservedAt = DateTimeOffset.UtcNow };
        store.RecordLocalUsage(sample);
        Assert.Single(store.ReadLocalHistory(profile, period));
        store.SetLocalCollection(profile, enabled: false);
        store.RecordLocalUsage(sample with { ObservedAt = time.AddSeconds(10), Total = Counts(20) });
        Assert.Single(store.ReadLocalHistory(profile, period));

        store.ClearLocalHistory(profile);
        store.SetLocalCollection(profile, enabled: true);
        store.RecordLocalUsage(sample with { ObservedAt = time.AddMinutes(-1) });
        Assert.Empty(store.ReadLocalHistory(profile, period));
    }

    private static CodexApiTokenCounts Counts(long input) => new(input, input, 0, null, 0, 0);
}
