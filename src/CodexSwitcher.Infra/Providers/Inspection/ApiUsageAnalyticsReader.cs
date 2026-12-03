using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Infra.Providers.Inspection;

public sealed record ApiUsageAnalyticsSnapshot(ApiProviderProfile Profile, string? CredentialRevision, bool Enabled,
    Guid? LogicalThreadId, ProviderBillingSnapshot? Billing, ApiUsageHistoryView AccountHistory,
    ApiUsageCollectionState? Collection, IReadOnlyList<ApiLocalUsageRecord> LocalUsage);

/// <summary>Reads one connection without starting workers or issuing provider requests.</summary>
public sealed class ApiUsageAnalyticsReader(IApiProviderStore profiles, IApiKeySecretStore secrets,
    ApiUsageHistoryService history, ApiUsageAnalyticsStore observations)
{
    public ApiUsageAnalyticsSnapshot? Read(Guid profileId, Guid? logicalThreadId = null, string? expectedCredentialRevision = null)
    {
        var profile = profiles.GetById(profileId);
        if (profile is null) return null;
        var revision = secrets.GetApiKeyRevision(profile.EndpointId ?? profile.Id);
        if (expectedCredentialRevision is not null && revision != expectedCredentialRevision) return null;
        var billing = revision is not null && profile.LastBillingSnapshot?.AppliesTo(profile, revision) == true
            ? profile.LastBillingSnapshot
            : null;
        var now = DateTimeOffset.UtcNow;
        var enabled = profile.MultiplexerEnabled && profile.Status == ApiProviderProfileStatus.Active;
        var local = observations.ReadLocalHistory(profileId, new ProviderUsagePeriod(now.AddDays(-31), now), logicalThreadId);
        return new(profile, revision, enabled, logicalThreadId, billing, history.Read(profileId),
            observations.ReadCollection(profileId), local);
    }
}
