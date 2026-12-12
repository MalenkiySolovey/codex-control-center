using System.Security.Cryptography;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Extensions;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Core.Threads.Models;

namespace CodexSwitcher.Infra.Codex.Runtime;

public sealed partial class CodexLaunchService
{
    private readonly object _multiplexerDefaultSync = new();
    private int _membershipRefreshPending;
    private int _membershipRefreshRunning;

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
        MultiplexerContext context;
        lock (_sync)
            context = _sessions.GetValueOrDefault(sessionId)?.MultiplexerContext
                ?? throw new InvalidOperationException("The managed session has no default connection scope.");
        var multiplexer = GetManagedMultiplexer(sessionId);
        multiplexer.SetDefaultProfile(profileId, multiplexer.ReadAdmission().Revision, id => PersistMultiplexerDefault(context, id));
        PublishSessionsChanged();
    }

    public async Task<ManagedThreadReplacementChoices> ListReplacementChoicesAsync(Guid targetProfileId,
        CancellationToken cancellationToken)
    {
        var sessions = GetRunningSessions().Where(session => session.UseMultipleProviders).ToArray();
        if (sessions.Length != 1)
            throw new InvalidOperationException("Open a managed multi-provider Codex window to change an existing chat’s connection.");
        var session = sessions[0];
        var mux = GetManagedMultiplexer(session.Id);
        var admission = mux.ReadAdmission();
        if (admission.Profiles.GetValueOrDefault(targetProfileId, CodexMultiplexerAvailability.Disabled) != CodexMultiplexerAvailability.Enabled)
            throw new InvalidOperationException("Enable the destination connection in Control Center before continuing.");
        var recent = await mux.RequestAsync("thread/list", JsonSerializer.SerializeToElement(new { limit = 100 }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var matches = new List<CodexThreadSummary>();
        foreach (var thread in recent.GetProperty("data").EnumerateArray())
        {
            if (!thread.TryGetProperty("id", out var id) || !id.TryGetGuid(out var threadId) ||
                mux.FindThreadOwner(threadId) is not { } binding || binding.ProfileId == targetProfileId ||
                mux.GetExecution(threadId) is not null) continue;
            matches.Add(new(threadId.ToString("D"), Read("name") ?? Read("preview"),
                Read("modelProvider"), Read("model"), ReadTime("createdAt"), ReadTime("updatedAt"), Read("cwd")));

            string? Read(string key) => thread.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            DateTimeOffset ReadTime(string key) => thread.TryGetProperty(key, out var value) && value.TryGetInt64(out var seconds) &&
                seconds is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.UnixEpoch;
        }
        return new(session.Id, admission.Revision, matches);
    }

    public async Task ReplaceThreadConnectionAsync(Guid sessionId, long admissionRevision, Guid threadId, Guid targetProfileId,
        CancellationToken cancellationToken)
    {
        var mux = GetManagedMultiplexer(sessionId);
        await mux.ReplaceIdleThreadConnectionAsync(threadId, targetProfileId, admissionRevision, cancellationToken).ConfigureAwait(false);
        PublishSessionsChanged();
    }

    private async Task AttachManagedProfilesAsync(SessionState state, CodexDesktopInstallation installation,
        CodexAppServerMultiplexer multiplexer, CancellationToken cancellationToken)
    {
        try
        {
            var context = state.MultiplexerContext ?? throw new InvalidOperationException("The managed workspace is no longer available.");
            var result = await new CodexDesktopManagedProfileAttachment().RunAsync(installation,
                state.Presentation.DesktopUserDataDirectory ?? Path.Combine(state.Home, "user-data"),
                state.Presentation.ProcessId, state.Presentation.StartedAt,
                multiplexer, () => ReadManagedLabels(context), (profile, revision) =>
                {
                    if (GetManagedMultiplexer(state.Presentation.Id) != multiplexer)
                        throw new InvalidOperationException("The selected managed window has closed.");
                    multiplexer.SetDefaultProfile(profile, revision, id => PersistMultiplexerDefault(context, id));
                    PublishSessionsChanged();
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded) PublishWarning($"Managed Codex selectors are unavailable ({result.DiagnosticCode}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or
            System.Net.WebSockets.WebSocketException or HttpRequestException)
        {
            PublishWarning("Managed Codex selectors were detached because the renderer could not be verified.");
        }
    }

    private List<CodexManagedConnectionLabel> ReadManagedLabels(MultiplexerContext context)
    {
        var profiles = new List<CodexManagedConnectionLabel>();
        foreach (var provider in _providerStore.GetAll())
        {
            var available = provider.Status == ApiProviderProfileStatus.Active &&
                !string.IsNullOrWhiteSpace(provider.GetEffectiveSelectedModel());
            profiles.Add(new(provider.Id, provider.DisplayName, Api: true, available));
        }
        foreach (var account in _accountRegistry.Snapshot())
        {
            if (string.Equals(account.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase)) continue;
            var available = account.HealthStatus != HealthStatus.NeedsReLogin &&
                !IsUsedByIndependentAccountSession(account.Id) && HasManagedAccountCredential(account, context.MainCodexHome);
            profiles.Add(new(account.Id, account.DisplayName, Api: false, available));
        }
        return profiles;
    }

    private List<CodexMultiplexerRegistration> ReadMultiplexerRegistrations(MultiplexerContext context)
    {
        var profiles = new List<CodexMultiplexerRegistration>();
        foreach (var provider in _providerStore.GetAll())
        {
            var files = _paths.GetCodexProfileFiles(provider.Id, api: true);
            profiles.Add(new(provider.Id, provider.MultiplexerEnabled && provider.Status != ApiProviderProfileStatus.Archived,
                token => Task.FromResult(PrepareMultiplexerApi(files, context, token)))
            { Files = files });
        }

        foreach (var account in _accountRegistry.Snapshot())
        {
            if (string.Equals(account.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase)) continue;
            var files = _paths.GetCodexProfileFiles(account.Id, api: false);
            profiles.Add(new(account.Id, account.MultiplexerEnabled,
                token => PrepareMultiplexerAccountAsync(files, context, token))
            { Files = files });
        }
        return profiles;
    }

    private CodexMultiplexerProfile PrepareMultiplexerApi(CodexProfileFiles files, MultiplexerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_providerStore.GetById(files.ProfileId) is not { Status: ApiProviderProfileStatus.Active, MultiplexerEnabled: true } provider)
            throw new UnauthorizedAccessException("The selected API connection is unavailable.");
        var owner = provider.EndpointId ?? provider.Id;
        var keyRevision = _apiKeyStore.GetApiKeyRevision(owner);
        var policy = EffectiveToolPolicy.Resolve(provider);
        var launchModel = context.LaunchProfileId == files.ProfileId ? context.LaunchModel : null;
        var model = string.IsNullOrWhiteSpace(launchModel) ? provider.GetEffectiveSelectedModel() : launchModel;
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(keyRevision))
            throw new InvalidDataException("This API connection has no verified key or selected model.");

        provider.TransportOverrides?.Validate();
        // Catalogs are versioned by runtime and credential revision. Build the current catalog
        // from the saved model settings when the regular Store window starts after an update.
        var runtime = context.CatalogRuntime?.Value;
        var catalog = runtime is null
            ? _catalogService.FindPublishedProfileModelCatalog(provider, policy)
            : _catalogService.EnsureProfileModelCatalog(provider, toolPolicy: policy, runtime: runtime);
        if (catalog is null)
            throw new InvalidDataException("This API connection has no published model catalog.");
        var command = new CodexCredentialCommand(_keyBrokerInstaller.EnsureInstalled(),
            ["--key-id", owner.ToString("D"), "--revision", keyRevision]);
        ImportLegacyTransportTimings(files, provider);
        ImportLegacyModelDefaults(files, provider);
        var route = BuildProfileRoute(provider, policy, command);
        var configuration = new CodexIsolatedConfig(model, route, CatalogPath: catalog)
        {
            DesktopVersion = context.DesktopVersion,
        };
        files.EnsureConfiguration();
        var revision = context.Store.Prepare(files, configuration, owner, ProfileCredentialRevision(keyRevision),
            ProfileRouteRevision(route), context.RuntimeIdentity);
        return CreateMultiplexerProfile(files, revision, configuration, context.Store, launchModel,
            catalogRuntime: runtime);
    }

    private async Task<CodexMultiplexerProfile> PrepareMultiplexerAccountAsync(CodexProfileFiles files, MultiplexerContext context,
        CancellationToken cancellationToken)
    {
        using var accountLock = await _coordinator.LockAsync(files.ProfileId, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            if (context.MainCodexHome is null && _mainDesktopSwitchAccounts.Contains(files.ProfileId))
                throw new UnauthorizedAccessException("A global switch is in progress for this ChatGPT account.");
        }
        if (_accountRegistry.Find(files.ProfileId) is not { MultiplexerEnabled: true } account ||
            !HasManagedAccountCredential(account, context.MainCodexHome) || IsUsedByIndependentAccountSession(files.ProfileId))
            throw new UnauthorizedAccessException("The selected ChatGPT account is unavailable.");

        var auth = LoadManagedAuthorization(account, context.MainCodexHome);
        string fingerprint;
        try { fingerprint = VerifyManagedAccount(account, auth); }
        finally { CryptographicOperations.ZeroMemory(auth); }

        files.EnsureConfiguration();
        var launchModel = context.LaunchProfileId == files.ProfileId ? context.LaunchModel : null;
        var configuration = new CodexIsolatedConfig(launchModel) { DesktopVersion = context.DesktopVersion };
        var revision = context.Store.Prepare(files, configuration, account.Id, ProfileCredentialRevision(fingerprint),
            ProfileRouteRevision(null), context.RuntimeIdentity);
        return CreateMultiplexerProfile(files, revision, configuration, context.Store, launchModel, context.MainCodexHome);
    }

    private bool IsUsedByIndependentAccountSession(Guid profileId)
    {
        lock (_sync)
        {
            return _launchingChatGptProfileIds.Contains(profileId) || _sessions.Values.Any(session =>
                !session.Manifest.UseMultipleProviders && session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                session.Manifest.CredentialProfileId == profileId);
        }
    }

    private CodexMultiplexerProfile CreateMultiplexerProfile(CodexProfileFiles files, CodexProfileRevision initial,
        CodexIsolatedConfig configuration, CodexProfileRevisionStore store, string? launchModel, string? mainHome = null,
        CodexCatalogRuntime? catalogRuntime = null) =>
        new(initial, () => PrepareCurrentRevision(files, store, initial, configuration, launchModel, null, mainHome, catalogRuntime))
        {
            Files = files,
            BindAuthorizationAsync = configuration.Provider is null
                ? (revision, worker, token) => BindManagedChatGptAsync(revision, worker, mainHome, token) : null,
        };

    private static string MultiplexerDefaultPath(MultiplexerContext context) =>
        Path.Combine(context.WorkspaceDirectory, ".ccc-default-connection.json");

    private Guid? ReadMultiplexerDefault(MultiplexerContext context, IReadOnlyList<CodexMultiplexerRegistration> profiles)
    {
        lock (_multiplexerDefaultSync)
        {
            if (context.MainCodexHome is not null)
            {
                // Native and Managed start on the same global route. An older per-session
                // default must not silently replace the active main credential on startup.
                if (!profiles.Any(profile => profile.ProfileId == context.LaunchProfileId && profile.Enabled))
                    throw new InvalidOperationException("The active main connection is no longer enabled for Multiplexer.");
                return context.LaunchProfileId;
            }
            var path = MultiplexerDefaultPath(context);
            CodexProfileFiles.ValidateLocalPath(path);
            Guid? selected = context.LaunchProfileId;
            if (_fs.FileExists(path))
            {
                var stored = JsonSerializer.Deserialize<SavedMultiplexerDefault>(_fs.ReadAllText(path));
                if (stored is not { Version: 1 } || stored.ProfileId == Guid.Empty)
                    throw new InvalidDataException("The saved managed Codex default is invalid.");
                selected = stored.ProfileId;
            }
            return selected is { } id && profiles.Any(profile => profile.ProfileId == id && profile.Enabled)
                ? id : null;
        }
    }

    private void PersistMultiplexerDefault(MultiplexerContext context, Guid? profileId)
    {
        lock (_multiplexerDefaultSync)
        {
            var path = MultiplexerDefaultPath(context);
            CodexProfileFiles.ValidateLocalPath(path);
            _fs.WriteAllTextAtomic(path, JsonSerializer.Serialize(new SavedMultiplexerDefault(1, profileId)));
        }
    }

    private void OnMultiplexerProfilesChanged()
    {
        Interlocked.Exchange(ref _membershipRefreshPending, 1);
        StartMultiplexerMembershipRefresh();
    }

    private void StartMultiplexerMembershipRefresh()
    {
        if (Interlocked.CompareExchange(ref _membershipRefreshRunning, 1, 0) != 0) return;
        _ = Task.Run(RefreshMultiplexerMembershipAsync);
    }

    private async Task RefreshMultiplexerMembershipAsync()
    {
        try
        {
            while (Interlocked.Exchange(ref _membershipRefreshPending, 0) != 0)
            {
                SessionState[] sessions;
                lock (_sync) sessions = _sessions.Values.Where(session => session.MultiplexerContext is not null).ToArray();
                foreach (var session in sessions)
                {
                    if (session.Backend?.Multiplexer is not { } multiplexer || session.MultiplexerContext is not { } context)
                        continue;
                    var revision = multiplexer.ReadAdmission().Revision;
                    try
                    {
                        await multiplexer.UpdateAdmissionAsync(revision, ReadMultiplexerRegistrations(context),
                            id => PersistMultiplexerDefault(context, id)).ConfigureAwait(false);
                    }
                    catch (CodexMultiplexerException) when (multiplexer.ReadAdmission().Revision != revision)
                    {
                        Interlocked.Exchange(ref _membershipRefreshPending, 1);
                    }
                    catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException) { }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        PublishWarning("The saved connection list could not be applied to managed Codex.");
                    }
                }
                if (sessions.Length != 0) PublishSessionsChanged();
            }
        }
        finally
        {
            Volatile.Write(ref _membershipRefreshRunning, 0);
            if (Volatile.Read(ref _membershipRefreshPending) != 0) StartMultiplexerMembershipRefresh();
        }
    }

    private bool HasManagedAccountCredential(ProfileMetadata account, string? mainHome) =>
        account.IsActive ? mainHome is not null && _fs.FileExists(CodexRuntimeAuthFile.GetPath(mainHome)) : _vault.Exists(account.Id);

    private byte[] LoadManagedAuthorization(ProfileMetadata account, string? mainHome)
    {
        if (!account.IsActive) return _vault.LoadBlob(account.Id);
        if (mainHome is null)
            throw new UnauthorizedAccessException("The active account is available only in the managed main window.");
        var path = CodexRuntimeAuthFile.GetPath(mainHome);
        CodexProfileFiles.ValidateLocalPath(path);
        return _fs.ReadAllBytes(path);
    }

    private static string VerifyManagedAccount(ProfileMetadata account, byte[] authorization)
    {
        var (auth, claims) = AuthJsonReader.Identify(authorization);
        var matches = !string.IsNullOrWhiteSpace(account.AccountSub)
            ? string.Equals(account.AccountSub, claims.Sub, StringComparison.Ordinal)
            : !string.IsNullOrWhiteSpace(account.AccountEmail) &&
                string.Equals(account.AccountEmail, claims.Email, StringComparison.OrdinalIgnoreCase);
        if (!matches || auth is null || string.Equals(auth.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The saved ChatGPT authorization does not match the selected account.");
        return Fingerprint.Compute(authorization);
    }

    private sealed record MultiplexerContext(CodexProfileRevisionStore Store, Version DesktopVersion, string RuntimeIdentity,
        Guid LaunchProfileId, string? LaunchModel, string WorkspaceDirectory, string? MainCodexHome,
        Lazy<CodexCatalogRuntime>? CatalogRuntime);

    private sealed record SavedMultiplexerDefault(int Version, Guid? ProfileId);
}
