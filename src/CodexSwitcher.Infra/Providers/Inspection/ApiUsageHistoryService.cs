using System.Collections.Concurrent;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Catalog;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Infra.Providers.Inspection;

public sealed record ApiUsageHistoryView(bool IsConfigured, bool CanRefresh, ProviderUsageHistory? History,
    bool IsStale, ProviderUsageHistoryIssue LastIssue);

/// <summary>Composes explicitly authorized account history with the existing encrypted credential store.</summary>
public sealed class ApiUsageHistoryService(IApiProviderStore profiles, IApiKeySecretStore secrets,
    ApiUsageAnalyticsStore store, ProviderInspectionService inspector) : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _slots = new(4, 4);
    private readonly ConcurrentDictionary<Guid, byte> _refreshing = new();

    public ApiUsageHistoryView Read(Guid profileId)
    {
        var state = store.ReadHistory(profileId);
        if (state is null) return new(false, false, null, false, ProviderUsageHistoryIssue.Unsupported);
        var profile = profiles.GetById(profileId);
        if (!Matches(profile, state.Access)) return new(true, false, null, false, ProviderUsageHistoryIssue.Unauthorized);
        var enabled = IsEnabled(profile!);
        var history = state.History;
        var stale = history is not null && (!enabled || DateTimeOffset.UtcNow - history.ObservedAt > Freshness ||
            state.LastAttemptAt > history.ObservedAt);
        return new(true, enabled, history, stale, state.LastIssue);
    }

    /// <summary>The caller explicitly authorizes this account credential for the confirmed provider origin.</summary>
    public bool ConfigureNewApiAccount(Guid profileId, string confirmedOrigin, long userId, string accessToken)
    {
        var profile = profiles.GetById(profileId);
        if (profile is null || userId <= 0 || string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096 ||
            accessToken.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            !TryGetHttpsOrigin(profile.BaseUrl, out var origin) || !string.Equals(confirmedOrigin, origin, StringComparison.Ordinal))
        {
            return false;
        }

        var profileRevision = secrets.GetApiKeyRevision(profile.EndpointId ?? profile.Id);
        if (profileRevision is null) return false;
        var credentialId = Guid.NewGuid();
        Guid? previous;
        try
        {
            secrets.SaveApiKey(credentialId, accessToken);
            var revision = secrets.GetApiKeyRevision(credentialId) ?? throw new InvalidOperationException("Account history credential could not be verified.");
            var access = new ApiUsageHistoryAccess(credentialId, revision, profile.GetModelObservationScope(profileRevision), origin, userId);
            if (!Matches(profiles.GetById(profileId), access))
            {
                secrets.DeleteApiKey(credentialId);
                return false;
            }

            previous = store.SetHistoryAccess(profileId, access);
        }
        catch
        {
            secrets.DeleteApiKey(credentialId);
            throw;
        }

        if (previous is { } retired) secrets.DeleteApiKey(retired);
        return true;
    }

    public void Clear(Guid profileId, bool disconnect)
    {
        if (store.ClearHistory(profileId, disconnect) is { } retired) secrets.DeleteApiKey(retired);
    }

    public void ForgetProfile(Guid profileId)
    {
        store.ForgetLocalProfile(profileId);
        Clear(profileId, disconnect: true);
    }

    public async Task RefreshAsync(Guid profileId, ProviderUsagePeriod period, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(period);
        if (!await _slots.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            if (!_refreshing.TryAdd(profileId, 0)) return;
            try
            {
                var profile = profiles.GetById(profileId);
                if (profile is null || !IsEnabled(profile) || store.ReadHistory(profileId) is not { } state ||
                    !Matches(profile, state.Access) || DateTimeOffset.UtcNow - state.LastAttemptAt < RefreshInterval) return;

                var credential = secrets.GetApiKey(state.Access.CredentialId);
                if (string.IsNullOrWhiteSpace(credential) || profiles.GetById(profileId) is not { } authorized ||
                    !IsEnabled(authorized) || !Matches(authorized, state.Access) ||
                    store.ReadHistory(profileId)?.Generation != state.Generation) return;
                var origin = new Uri(state.Access.Origin);
                var descriptor = new ProviderDescriptor { Id = "new-api-user-logs", TrustedHosts = [origin.IdnHost] };
                var endpoint = state.Access.CredentialId.ToString("N");
                var accountCredentials = new InMemoryProviderCredentialSource([(descriptor.Id, endpoint, credential)]);
                var result = await inspector.ReadNewApiAccountHistoryAsync(descriptor, endpoint, state.Access.Origin,
                    state.Access.UserId, period, accountCredentials, cancellationToken).ConfigureAwait(false);
                if (profiles.GetById(profileId) is { } current && IsEnabled(current) && Matches(current, state.Access))
                    store.UpdateHistory(profileId, state.Generation, result);
            }
            finally { _refreshing.TryRemove(profileId, out _); }
        }
        finally { _slots.Release(); }
    }

    public static bool TryGetHttpsOrigin(string baseUrl, out string origin)
    {
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
        {
            origin = uri.GetLeftPart(UriPartial.Authority);
            return true;
        }

        origin = string.Empty;
        return false;
    }

    private static bool IsEnabled(ApiProviderProfile profile) =>
        profile.MultiplexerEnabled && profile.Status == ApiProviderProfileStatus.Active;

    private bool Matches(ApiProviderProfile? profile, ApiUsageHistoryAccess access) => profile is not null &&
        secrets.GetApiKeyRevision(profile.EndpointId ?? profile.Id) is { } revision &&
        profile.GetModelObservationScope(revision) == access.ProfileScope &&
        secrets.GetApiKeyRevision(access.CredentialId) == access.CredentialRevision &&
        TryGetHttpsOrigin(profile.BaseUrl, out var origin) && origin == access.Origin;

    public void Dispose() => _slots.Dispose();
}
