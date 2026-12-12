using Codex.RuntimeKit.AppServer.Usage;
using CodexSwitcher.App.Features.CodexDesktopBalance;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Infra.Providers.Inspection;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Core.Tests;

public sealed class ApiUsagePresentationTests
{
    [Theory]
    [InlineData(false, "API key unavailable")]
    [InlineData(true, "No billing observations")]
    public void NoBillingObservationDoesNotImplyZeroOrUnlimited(bool hasCredential, string status)
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(100);
        var snapshot = new ApiUsageAnalyticsSnapshot(new ApiProviderProfile(), hasCredential ? "key" : null,
            true, null, null, new(false, false, null, false, ProviderUsageHistoryIssue.None), null, []);

        var report = ApiUsageAnalyticsPresentation.Create(snapshot, now, russian: false);

        Assert.Equal(status, report.Status);
        Assert.All(report.Summary, section => Assert.Equal("Unknown", Assert.Single(section.Rows).Value));
        var local = Assert.Single(report.Periods[0].Sections, section => section.Title == "Locally observed Codex tokens");
        Assert.Equal("Local collection is off", local.Note);
        Assert.Equal("No observations for this period", Assert.Single(local.Rows).Value);
    }

    [Fact]
    public void FailedRefreshShowsStaleQuotaWithSeparateObservationAndAttemptTimes()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var billing = new ProviderBillingSnapshot
        {
            Availability = ProviderMetricAvailability.InvalidResponse,
            BalanceAvailability = ProviderMetricAvailability.Unsupported,
            ObservedAt = now.AddDays(-1),
            LastAttemptAt = now,
            Metrics = [new ProviderMetric
            {
                Kind = ProviderMetricKind.QuotaRemaining,
                Scope = ProviderMetricScope.ApiKey,
                Unit = ProviderMetricUnit.Provider("quota-units"),
                Value = 42,
                Availability = ProviderMetricAvailability.Stale,
            }],
        };
        var snapshot = new ApiUsageAnalyticsSnapshot(new ApiProviderProfile(), "key", true, null, billing,
            new(true, true, null, false, ProviderUsageHistoryIssue.Unauthorized), null, []);

        var report = ApiUsageAnalyticsPresentation.Create(snapshot, now, russian: false);

        Assert.Contains("Invalid provider response", report.Status);
        Assert.Contains("Saved values are stale", report.Status);
        Assert.Contains("Observed 2026-12-02 10:00 UTC", report.Status);
        Assert.Contains("Last refresh attempt 2026-12-03 10:00 UTC", report.Status);
        Assert.Equal("42 quota-units · Saved", Assert.Single(report.Summary[0].Rows).Value);
        Assert.Equal("Unsupported", Assert.Single(report.Summary[1].Rows).Value);
        Assert.Equal("Authorization unavailable",
            Assert.Single(report.Periods[0].Sections, section => section.Title == "Provider account history").Note);
    }

    [Fact]
    public void PeriodsShowWalletCurrenciesProviderRefundsAndLocalTokenCountsIndependently()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var profile = new ApiProviderProfile { Nickname = "Fixture A" };
        var thread = Guid.NewGuid();
        var accountHistory = new ProviderUsageHistory(new(now.AddDays(-7), now), now, ProviderMetricScope.Account,
            "new-api:/api/log/self", ProviderMetricAvailability.Live, ProviderUsageHistoryIssue.None, 1,
            [
                new("charge", now.AddDays(-2), "model-a", 8, 95m, ProviderMetricUnit.Provider("quota-units"), 18, 5, false),
                new("refund", now.AddDays(-2), "model-a", 8, -15m, ProviderMetricUnit.Provider("quota-units"), null, null, true),
            ]);
        var quota = new ProviderMetric
        {
            Kind = ProviderMetricKind.QuotaLimit,
            Scope = ProviderMetricScope.ApiKey,
            Unit = ProviderMetricUnit.Provider("quota-units"),
            IsUnlimited = true,
        };
        var wallet = new ProviderMetric
        {
            Kind = ProviderMetricKind.AvailableBalance,
            Scope = ProviderMetricScope.Account,
            Unit = ProviderMetricUnit.Currency("USD"),
            Value = 9.125m,
        };
        var billing = new ProviderBillingSnapshot { ObservedAt = now, Metrics = [quota, wallet, wallet with { Unit = ProviderMetricUnit.Currency("CNY"), Value = 64m }] };
        var local = new ApiLocalUsageRecord(Guid.NewGuid(), "key", "profile", thread, thread, "turn", Guid.NewGuid(),
            Guid.NewGuid(), now.AddHours(-2), new CodexApiTokenCounts(23, 19, 3, null, 4, 2), default);
        var snapshot = new ApiUsageAnalyticsSnapshot(profile, "key", true, thread, billing,
            new(true, true, accountHistory, false, ProviderUsageHistoryIssue.None), new(true, now.AddDays(-1), now.AddDays(-1)), [local]);

        var report = ApiUsageAnalyticsPresentation.Create(snapshot, now, russian: false);

        Assert.Equal("Chat connection · Fixture A", report.Scope);
        Assert.Equal("Unlimited", Assert.Single(report.Summary[0].Rows).Value);
        Assert.Equal(["9.125 USD", "64 CNY"], report.Summary[1].Rows.Select(row => row.Value));
        var daily = Assert.Single(report.Periods[0].Sections, section => section.Title == "Provider account history");
        Assert.Equal("0", Assert.Single(daily.Rows, row => row.Label == "Usage records").Value);
        var weekly = Assert.Single(report.Periods[1].Sections, section => section.Title == "Provider account history");
        Assert.Equal("80 quota-units", Assert.Single(weekly.Rows, row => row.Label == "Net reported spend").Value);
        Assert.Contains(weekly.Rows, row => row.Label == "Model · model-a");
        var observed = Assert.Single(report.Periods[1].Sections, section => section.Title == "Locally observed Codex tokens");
        Assert.Equal("19", Assert.Single(observed.Rows, row => row.Label == "Input tokens").Value);
        Assert.Equal("Unknown", Assert.Single(observed.Rows, row => row.Label == "Cache-write tokens").Value);
        Assert.Equal("Unreported by Codex", Assert.Single(observed.Rows, row => row.Label == "Model").Value);
        Assert.Equal("23", Assert.Single(observed.Activity!).Value);

        var russian = ApiUsageAnalyticsPresentation.Create(snapshot, now, russian: true);
        Assert.Equal("Подключение чата · Fixture A", russian.Scope);
        Assert.Equal("Подробности использования", russian.OpenLabel);
        Assert.Equal("Период", russian.PeriodLabel);
        Assert.Equal("7 дней", russian.Periods[1].Label);
        Assert.Equal("9,125 USD", russian.Summary[1].Rows[0].Value);
    }
}
