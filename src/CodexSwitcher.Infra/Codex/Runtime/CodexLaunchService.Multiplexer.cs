using System.Security.Cryptography;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Security.Secrets;

namespace CodexSwitcher.Infra.Codex.Runtime;

public sealed partial class CodexLaunchService
{
    /// <summary>Local access to an owned multi-provider session for a Control Center consumer.</summary>
    public CodexAppServerMultiplexer GetManagedMultiplexer(Guid sessionId)
    {
        lock (_sync)
        {
            return _sessions.GetValueOrDefault(sessionId)?.Backend?.Multiplexer
                ?? throw new InvalidOperationException("This session has no running multi-provider workspace.");
        }
    }

    public void SetManagedDefaultProfile(Guid sessionId, Guid profileId)
    {
        GetManagedMultiplexer(sessionId).SetDefaultProfile(profileId);
        PublishSessionsChanged();
    }

    private async Task<IReadOnlyList<CodexMultiplexerProfile>> PrepareMultiplexerProfilesAsync(CodexProfileFiles initialFiles,
        CodexProfileRevision initial, CodexIsolatedConfig initialConfiguration, CodexProfileRevisionStore store,
        string? initialModel, CancellationToken cancellationToken)
    {
        var profiles = new List<CodexMultiplexerProfile>
        {
            CreateMultiplexerProfile(initialFiles, initial, initialConfiguration, store, initialModel),
        };
        foreach (var provider in _providerStore.GetAll().Where(item => item.Id != initial.ProfileId &&
            item.Status == ApiProviderProfileStatus.Active))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var model = provider.GetEffectiveSelectedModel();
                var owner = provider.EndpointId ?? provider.Id;
                var keyRevision = _apiKeyStore.GetApiKeyRevision(owner);
                var policy = EffectiveToolPolicy.Resolve(provider);
                var catalog = _catalogService.FindPublishedProfileModelCatalog(provider, policy);
                if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(keyRevision) || catalog is null) continue;

                provider.TransportOverrides?.Validate();
                var command = new CodexCredentialCommand(_keyBrokerInstaller.EnsureInstalled(),
                    ["--key-id", owner.ToString("D"), "--revision", keyRevision]);
                var route = BuildProfileRoute(provider, policy, command);
                var modelEntry = provider.ModelInventory?.Models.FirstOrDefault(item => item.Slug == model);
                var configuration = new CodexIsolatedConfig(model, route, modelEntry?.UserOverrides ?? provider.ModelOverrides, catalog)
                {
                    SelectedReasoningEffort = modelEntry?.UserReasoning?.DefaultEffort,
                    DesktopVersion = initialConfiguration.DesktopVersion,
                };
                var files = _paths.GetCodexProfileFiles(provider.Id, api: true);
                files.EnsureConfiguration();
                var revision = store.Prepare(files, configuration, owner, ProfileCredentialRevision(keyRevision),
                    ProfileRouteRevision(route), initial.RuntimeIdentity);
                profiles.Add(CreateMultiplexerProfile(files, revision, configuration, store, null));
            }
            catch (Exception exception) when (IsUnavailableMultiplexerProfile(exception))
            {
                PublishWarning($"The saved API connection {provider.Id:D} is unavailable for managed launches.");
            }
        }

        foreach (var account in _accountRegistry.Snapshot().Where(item => item.Id != initial.ProfileId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (account.IsActive || string.Equals(account.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase) ||
                IsChatGptProfileInUse(account.Id) || !_vault.Exists(account.Id)) continue;
            try
            {
                using var accountLock = await _coordinator.LockAsync(account.Id, cancellationToken).ConfigureAwait(false);
                var auth = _vault.LoadBlob(account.Id);
                string fingerprint;
                try { fingerprint = VerifyManagedAccount(account, auth); }
                finally { CryptographicOperations.ZeroMemory(auth); }

                var files = _paths.GetCodexProfileFiles(account.Id, api: false);
                files.EnsureConfiguration();
                var configuration = new CodexIsolatedConfig(null) { DesktopVersion = initialConfiguration.DesktopVersion };
                var revision = store.Prepare(files, configuration, account.Id, ProfileCredentialRevision(fingerprint),
                    ProfileRouteRevision(null), initial.RuntimeIdentity);
                profiles.Add(CreateMultiplexerProfile(files, revision, configuration, store, null));
            }
            catch (Exception exception) when (IsUnavailableMultiplexerProfile(exception))
            {
                PublishWarning($"The saved ChatGPT account {account.Id:D} is unavailable for managed launches.");
            }
        }
        return profiles;
    }

    private CodexMultiplexerProfile CreateMultiplexerProfile(CodexProfileFiles files, CodexProfileRevision initial,
        CodexIsolatedConfig configuration, CodexProfileRevisionStore store, string? launchModel) =>
        new(initial, () => PrepareCurrentRevision(files, store, initial, configuration, launchModel, null))
        {
            Files = files,
            BindAuthorizationAsync = configuration.Provider is null ? BindManagedChatGptAsync : null,
        };

    private static bool IsUnavailableMultiplexerProfile(Exception exception) => exception is IOException or InvalidDataException
        or UnauthorizedAccessException or CryptographicException or InvalidOperationException;

    private static string VerifyManagedAccount(ProfileMetadata account, byte[] authorization)
    {
        var (auth, claims) = AuthJsonReader.Identify(authorization);
        var matches = !string.IsNullOrWhiteSpace(account.AccountSub)
            ? string.Equals(account.AccountSub, claims.Sub, StringComparison.Ordinal)
            : !string.IsNullOrWhiteSpace(account.AccountEmail) &&
                string.Equals(account.AccountEmail, claims.Email, StringComparison.OrdinalIgnoreCase);
        if (account.IsActive || !matches || auth is null || string.Equals(auth.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The saved ChatGPT authorization does not match the selected account.");
        return Fingerprint.Compute(authorization);
    }
}
