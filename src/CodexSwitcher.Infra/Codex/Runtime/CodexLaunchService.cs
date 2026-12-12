using Credential.VaultKit;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Extensions;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Infra.Codex.Threads;
using CodexSwitcher.Infra.Common.Paths;
using CodexSwitcher.Infra.Providers.Storage;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>
/// Launches isolated Codex CLI and Desktop processes, including Desktop sessions backed by
/// the managed workspace. ChatGPT sessions keep the account operation lock for their lifetime.
/// The standalone launch recovers native credential refreshes before removing its private auth file.
/// </summary>
public sealed partial class CodexLaunchService : ICodexLaunchService, ICodexManagedDefaultSelection, ICodexManagedThreadReplacement, IDisposable
{
    private const string ApiKeyEnvironmentVariable = "CODEX_SWITCHBOARD_API_KEY";
    internal const string ManifestFileName = ".switchboard-launch.json";
    private const string SharedChatsManifestFileName = ".switchboard-shared-chats.json";
    internal static readonly CodexDesktopExitSupervisor DesktopExitSupervisor =
        new(ManifestFileName, "CodexSwitchboard.DesktopStop");

    private readonly AppPaths _paths;
    private readonly AppSettings _settings;
    private readonly AccountRegistry _accountRegistry;
    private readonly IApiProviderStore _providerStore;
    private readonly IVaultService _vault;
    private readonly IProfileOperationCoordinator _coordinator;
    private readonly IApiKeySecretStore _apiKeyStore;
    private readonly IKeyBrokerInstaller _keyBrokerInstaller;
    private readonly ICodexRuntimeResolver _runtimeResolver;
    private readonly ICodexRuntimeModelCatalogVerifier _runtimeModelCatalogVerifier;
    private readonly ICodexModelCatalogService _catalogService;
    private readonly AccountCredentialService _accountCredentials;
    private readonly IFileSystem _fs;
    private readonly CodexSharedConversationStorage _sharedStorage;
    private readonly ISwitchboardCodexProcessRegistry _processRegistry;
    private readonly ApiUsageObservationCollector? _usageCollector;
    private readonly ICodexActiveTargetResolver? _activeTargetResolver;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _mainDesktopActivation = new(1, 1);
    private bool _mainDesktopShutdownRequested;
    private readonly object _warningSync = new();
    private readonly Dictionary<Guid, SessionState> _sessions = [];
    private readonly HashSet<Guid> _launchingProfileIds = [];
    private readonly HashSet<Guid> _launchingChatGptProfileIds = [];
    private readonly HashSet<Guid> _mainDesktopSwitchAccounts = [];
    private readonly List<string> _pendingWarnings = [];
    private Action<string>? _warningRaised;

    public void Dispose() => _mainDesktopActivation.Dispose();

    public event EventHandler? SessionsChanged;
    public event Action<string>? WarningRaised
    {
        add
        {
            if (value is null)
            {
                return;
            }

            string[] pending;
            lock (_warningSync)
            {
                _warningRaised += value;
                pending = _pendingWarnings.ToArray();
                _pendingWarnings.Clear();
            }

            // Recovery runs in the service constructor, before the UI can subscribe.
            // Replay those warnings on the first subscription instead of silently
            // losing the only explanation for a preserved/recovery-blocked session.
            foreach (var warning in pending)
            {
                try { value.Invoke(warning); }
                catch { }
            }
        }
        remove
        {
            lock (_warningSync)
            {
                _warningRaised -= value;
            }
        }
    }

    public CodexLaunchService(
        AppPaths paths,
        AppSettings settings,
        AccountRegistry accountRegistry,
        IApiProviderStore providerStore,
        IVaultService vault,
        IProfileOperationCoordinator coordinator,
        IApiKeySecretStore apiKeyStore,
        IKeyBrokerInstaller keyBrokerInstaller,
        ICodexRuntimeResolver runtimeResolver,
        ICodexRuntimeModelCatalogVerifier runtimeModelCatalogVerifier,
        ICodexModelCatalogService catalogService,
        AccountCredentialService accountCredentials,
        IFileSystem fileSystem,
        ISwitchboardCodexProcessRegistry processRegistry,
        ApiUsageObservationCollector? usageCollector = null,
        ICodexActiveTargetResolver? activeTargetResolver = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _accountRegistry = accountRegistry ?? throw new ArgumentNullException(nameof(accountRegistry));
        _providerStore = providerStore ?? throw new ArgumentNullException(nameof(providerStore));
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _apiKeyStore = apiKeyStore ?? throw new ArgumentNullException(nameof(apiKeyStore));
        _keyBrokerInstaller = keyBrokerInstaller ?? throw new ArgumentNullException(nameof(keyBrokerInstaller));
        _runtimeResolver = runtimeResolver ?? throw new ArgumentNullException(nameof(runtimeResolver));
        _runtimeModelCatalogVerifier = runtimeModelCatalogVerifier ?? throw new ArgumentNullException(nameof(runtimeModelCatalogVerifier));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _accountCredentials = accountCredentials ?? throw new ArgumentNullException(nameof(accountCredentials));
        _fs = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _sharedStorage = new(_fs, SharedChatsManifestFileName);
        _processRegistry = processRegistry ?? throw new ArgumentNullException(nameof(processRegistry));
        _usageCollector = usageCollector;
        _activeTargetResolver = activeTargetResolver;

        RecoverPreviousSessions();
        _accountRegistry.SnapshotChanged += OnMultiplexerProfilesChanged;
        if (_providerStore is IApiProviderProfileChanges changes) changes.ProfilesChanged += OnMultiplexerProfilesChanged;
    }

    public IReadOnlyList<CodexLaunchSession> GetRunningSessions()
    {
        lock (_sync)
        {
            return _sessions.Values
                .Select(session =>
                {
                    var multiplexer = session.Backend?.Multiplexer;
                    var revisionStatus = multiplexer is null
                        ? session.Revisions?.Status
                        : multiplexer.ReadDefaultRevisionStatus();
                    if (revisionStatus is not { } status) return session.Presentation;
                    return session.Presentation with
                    {
                        ConfigurationRevision = status.Applied.RevisionId,
                        SourceConfigurationHash = status.Applied.SourceHash,
                        DesiredConfigurationRevision = status.Desired?.RevisionId,
                        ProfileRevisionState = status.State,
                    };
                })
                .OrderBy(session => session.StartedAt)
                .ToList();
        }
    }

    public bool IsChatGptProfileInUse(Guid profileId) => IsChatGptProfileInUse(profileId, excludeMainDesktop: false);

    public bool IsChatGptProfileInUseOutsideMainDesktop(Guid profileId) =>
        IsChatGptProfileInUse(profileId, excludeMainDesktop: true);

    private bool IsChatGptProfileInUse(Guid profileId, bool excludeMainDesktop)
    {
        lock (_sync)
        {
            return _launchingChatGptProfileIds.Contains(profileId) || _sessions.Values.Any(session =>
                (!excludeMainDesktop || session.Manifest.DesktopUserDataDirectory is null) &&
                ((!session.Manifest.UseMultipleProviders && session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                  session.Manifest.CredentialProfileId == profileId) ||
                 session.Backend?.Multiplexer?.ReadAdmission().Profiles.GetValueOrDefault(profileId,
                      CodexMultiplexerAvailability.Disabled) is CodexMultiplexerAvailability.Enabled or CodexMultiplexerAvailability.Draining));
        }
    }

    public IReadOnlyList<CodexConnectionRevision> ReadConnectionRevisions(Guid profileId)
    {
        SessionState[] sessions;
        lock (_sync) sessions = _sessions.Values.OrderBy(session => session.Presentation.StartedAt).ToArray();
        var result = new List<CodexConnectionRevision>();
        foreach (var session in sessions)
        {
            var presentation = session.Presentation;
            var backend = session.Backend;
            var multiplexer = backend?.Multiplexer;
            if (multiplexer is null && (presentation.UseMultipleProviders || presentation.CredentialProfileId != profileId))
                continue;

            var status = multiplexer is null ? session.Revisions?.Status : multiplexer.ReadRevisionStatus(profileId);
            if (status is null) continue;
            var running = backend?.ReadRunningRevisionId(profileId);
            // The worker can be between generations. Do not report a mismatched snapshot as applied.
            var confirmed = running == status.Applied.RevisionId ? running : null;
            result.Add(new(presentation.ProfileName, status.Desired?.RevisionId, confirmed, status.State,
                backend is null && status.State == CodexProfileRevisionState.Pending));
        }
        return result;
    }

    public Task<CodexLaunchSession> LaunchAsync(CodexLaunchProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UseMainDesktop)
            throw new InvalidOperationException("Open the main Codex from its own mode controls, not from Launch Profiles.");
        return LaunchProfileAsync(profile, mainDesktopLease: null, expectedInstallation: null, cancellationToken);
    }

    private async Task<CodexLaunchSession> LaunchProfileAsync(
        CodexLaunchProfile profile,
        MainCodexDesktopLease? mainDesktopLease,
        CodexDesktopInstallation? expectedInstallation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateProfile(profile);

        lock (_sync)
        {
            if (_launchingProfileIds.Contains(profile.Id) ||
                _sessions.Values.Any(session => session.Manifest.LaunchProfileId == profile.Id))
            {
                throw new InvalidOperationException($"'{profile.Name}' is already running or launching.");
            }

            if (!profile.UseMultipleProviders && profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                IsChatGptProfileInUse(profile.CredentialProfileId))
            {
                throw new InvalidOperationException("This ChatGPT account already has a managed Codex session running or launching.");
            }

            if (!profile.UseMainDesktop && _mainDesktopSwitchAccounts.Count != 0 &&
                (profile.UseMultipleProviders || (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                    _mainDesktopSwitchAccounts.Contains(profile.CredentialProfileId))))
                throw new InvalidOperationException("A global account switch is in progress. Try launching this profile again afterwards.");

            _launchingProfileIds.Add(profile.Id);
            if (!profile.UseMultipleProviders && profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
            {
                _launchingChatGptProfileIds.Add(profile.CredentialProfileId);
            }
        }

        try
        {
            var launch = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop
                ? Task.Run(() => LaunchCoreAsync(profile, mainDesktopLease, expectedInstallation, cancellationToken), cancellationToken)
                : LaunchCoreAsync(profile, mainDesktopLease, expectedInstallation, cancellationToken);
            return await launch.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _launchingProfileIds.Remove(profile.Id);
                if (!profile.UseMultipleProviders && profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
                {
                    _launchingChatGptProfileIds.Remove(profile.CredentialProfileId);
                }
            }
        }
    }

    public async Task<CodexLaunchSession> OpenMainDesktopAsync(CancellationToken cancellationToken = default)
    {
        await _mainDesktopActivation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfMainDesktopShuttingDown();
            var existing = FindMainDesktopSession();

            if (existing is not null)
            {
                if (!IsCurrentManagedMain(existing))
                {
                    throw new InvalidOperationException(
                        "A previous main Codex session is still recorded. Resolve it before opening the managed main window.");
                }
                ActivateDesktopWindow(existing.Process);
                return existing.Presentation;
            }

            using var ownership = AcquireMainDesktopLease();
            return await LaunchManagedMainUnderGateAsync(ownership, ResolveDesktopInstallation(), null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mainDesktopActivation.Release();
        }
    }

    private async Task<CodexLaunchSession> LaunchManagedMainUnderGateAsync(MainCodexDesktopLease ownership,
        CodexDesktopInstallation installation, ActiveTarget? expectedTarget, CancellationToken cancellationToken)
    {
        ThrowIfMainDesktopShuttingDown();
        if (FindMainDesktopSession() is not null || ResolveDesktopInstallation() != installation)
            throw new InvalidOperationException("The main Codex session or installation changed during the transition.");
        var (data, _) = ResolveMainDesktopData(installation);
        EnsureNoUnknownMainDesktop(installation, data);
        EnsureNoUnresolvedMainLaunch();
        var profile = ResolveMainDesktopLaunch();
        if (expectedTarget is not null && !MatchesSwitchTarget(profile, expectedTarget))
            throw new InvalidOperationException("The active main connection is not the confirmed Switch target.");
        var session = await LaunchProfileAsync(profile, ownership, installation, cancellationToken).ConfigureAwait(false);
        SessionState? existing;
        lock (_sync) existing = _sessions.Values.FirstOrDefault(item => item.Manifest.SessionId == session.Id);
        if (existing is null || !IsCurrentManagedMain(existing))
            throw new InvalidOperationException("The new Managed Codex session could not be verified.");
        ActivateDesktopWindow(existing.Process);
        return session;
    }

    internal static bool MatchesSwitchTarget(CodexLaunchProfile launch, ActiveTarget target) => target switch
    {
        ActiveTarget.Api api => launch.TargetKind == CodexLaunchTargetKind.ApiProvider && launch.CredentialProfileId == api.Profile.Id,
        ActiveTarget.ChatGpt account => launch.TargetKind == CodexLaunchTargetKind.ChatGptAccount && launch.CredentialProfileId == account.ProfileId,
        _ => false,
    };

    public async Task OpenNativeMainDesktopAsync(CancellationToken cancellationToken = default)
    {
        await _mainDesktopActivation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfMainDesktopShuttingDown();
            var installation = ResolveDesktopInstallation();
            var existing = FindMainDesktopSession();
            // Launch commands never close user windows. The separately confirmed Switch transition still owns its quit flow.
            if (existing is not null)
                throw new InvalidOperationException("Quit the current main Codex normally before opening regular Codex.");
            using var ownership = AcquireMainDesktopLease();
            await Task.Run(() =>
            {
                if (ResolveDesktopInstallation() != installation)
                    throw new InvalidOperationException("The registered Codex installation changed during the mode transition.");
                var (data, _) = ResolveMainDesktopData(installation);
                EnsureNoUnresolvedMainLaunch();
                EnsureNoUnknownMainDesktop(installation, data);
                cancellationToken.ThrowIfCancellationRequested();
                // Keep both CCC gates until Windows returns a verifiable process. No
                // automatic fallback after a failed or ambiguous external activation.
                CodexNativeDesktopActivation.Activate(installation);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _mainDesktopActivation.Release(); }
    }

    private SessionState? FindMainDesktopSession()
    {
        lock (_sync)
        {
            var states = _sessions.Values.Where(state => state.Manifest.DesktopUserDataDirectory is not null).Take(2).ToArray();
            if (states.Length > 1) throw new InvalidOperationException("More than one main Codex session is recorded.");
            return states.SingleOrDefault();
        }
    }

    private async Task<MainCodexDesktopLease> StopManagedMainForTransitionAsync(SessionState state,
        CodexDesktopInstallation installation, CancellationToken cancellationToken)
    {
        MainCodexDesktopLease ownership;
        await state.CompletionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsCurrentManagedMain(state) || state.Backend?.Multiplexer is not { } multiplexer ||
                multiplexer.GetDesktopStatus() is not { Initialized: true, ConnectionId: { } connection } ||
                state.MainDesktopLease is not { } handle || state.Manifest.DesktopExitSupervisor is not { } supervisor ||
                !CodexDesktopParentLifetime.IsSupported(installation))
                throw new InvalidOperationException("Only a verified managed main Codex window can be closed by Control Center.");

            if (state.Manifest.MainDesktopQuitMayHaveBeenIssued)
                throw new InvalidOperationException("A previous managed main Codex Quit is still unresolved.");
            try
            {
                await state.MainDesktopQuit.ConfirmAsync(token => multiplexer.ReserveDesktopShutdownAsync(connection, token),
                    HoldVerifiedInventoryAsync, () => DesktopExitSupervisor.TryRequestStop(state.Manifest.SessionId, supervisor),
                    async token =>
                    {
                        await state.Process.WaitForExitAsync(token).ConfigureAwait(false);
                        return state.Process.ExitCode;
                    }, TimeSpan.FromSeconds(18), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (!state.MainDesktopQuit.SignalMayHaveBeenIssued && state.Manifest.MainDesktopQuitMayHaveBeenIssued)
                {
                    // Only when no event could have been signaled. On failure to record
                    // that distinction, leave a conservative unresolved restart marker.
                    state.Manifest.MainDesktopQuitMayHaveBeenIssued = false;
                    try { await PersistLaunchManifestAsync(state.Home, state.Manifest, CancellationToken.None).ConfigureAwait(false); }
                    catch
                    {
                        state.Manifest.MainDesktopQuitMayHaveBeenIssued = true;
                        throw;
                    }
                }
                if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    throw new InvalidOperationException("Could not confirm that the managed main Codex is idle.", error);
                throw;
            }

            // Hand off the SAME cross-root locking handle before letting the Exited
            // observer perform teardown. The observer cannot release it between modes.
            ownership = MainCodexDesktopLease.ReclaimStoppedSession(handle);
            state.MainDesktopLease = null;

            async ValueTask<IDisposable> HoldVerifiedInventoryAsync(CancellationToken token)
            {
                var inventory = await _processRegistry.AcquireProcessLifecycleLeaseAsync(token).ConfigureAwait(false);
                try
                {
                    var (data, _) = ResolveMainDesktopData(installation, verifyAvailable: false);
                    var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                    if (!IsCurrentManagedMain(state) || state.Process.HasExited || state.Process.Id != state.Manifest.ProcessId ||
                        state.MultiplexerContext?.DesktopVersion != installation.Version ||
                        !string.Equals(state.MultiplexerContext.MainCodexHome, home, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(state.Manifest.DesktopUserDataDirectory, data, StringComparison.OrdinalIgnoreCase) ||
                        !CodexDesktopManagedLauncher.IsRegisteredStoreProcess(state.Process, installation) ||
                        multiplexer.GetDesktopStatus() is not { Initialized: true, ConnectionId: { } current } || current != connection)
                        throw new InvalidOperationException("The managed main Codex process, profile, or connection changed before Quit.");

                    EnsureNoUnresolvedMainLaunch(state);
                    var desktopTree = _processRegistry.GetOwnedDesktopProcessTreeIds(state.Process.Id);
                    if (!desktopTree.Contains(state.Process.Id))
                        throw new InvalidOperationException("The managed main Codex process tree could not be verified.");
                    EnsureNoUnknownMainDesktop(installation, physicalUserDataDirectory: null,
                        _processRegistry.GetOwnedProcessTreeIds(), desktopTree, state.Manifest.ProcessStartedAt);
                    // A crash between signaling and cleanup must not let recovery
                    // infer normal Quit solely because the old PID is missing.
                    state.Manifest.MainDesktopQuitMayHaveBeenIssued = true;
                    await PersistLaunchManifestAsync(state.Home, state.Manifest, token).ConfigureAwait(false);
                    if (state.Process.HasExited || !IsCurrentManagedMain(state) ||
                        multiplexer.GetDesktopStatus().ConnectionId != connection)
                        throw new InvalidOperationException("The managed main Codex changed immediately before Quit.");
                    return inventory;
                }
                catch { inventory.Dispose(); throw; }
            }
        }
        finally { state.CompletionGate.Release(); }

        try
        {
            // Always finish stopping owned workers and disposing transport, even when
            // the caller cancelled after signaling. Do not activate Native on failure.
            await CompleteSessionAsync(state).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await state.CompletionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (!state.IsCompleted)
                    state.MainDesktopLease = ownership.TransferToSession();
            }
            finally
            {
                state.CompletionGate.Release();
                ownership.Dispose();
            }
            throw new ManagedMainDesktopQuitUnconfirmedException(
                "The old Managed session could not confirm cleanup. No other mode was opened.", error);
        }
        // Report the completed stop even if the caller cancelled after signaling.
        // Callers hold the lease and check cancellation before any mutation or activation.
        return ownership;
    }

    public async ValueTask<IMainDesktopSwitchTransition> AcquireMainDesktopSwitchGuardAsync(
        ActiveTarget target, bool managedRestartConfirmed, CancellationToken cancellationToken = default)
    {
        await _mainDesktopActivation.WaitAsync(cancellationToken).ConfigureAwait(false);
        MainCodexDesktopLease? ownership = null;
        try
        {
            ThrowIfMainDesktopShuttingDown();
            var state = FindMainDesktopSession();
            if (state is not null && !managedRestartConfirmed)
                throw new MainDesktopSwitchRefusedException("Confirm restarting the Managed main Codex window, or quit it normally before changing the connection.");

            // Do not allow a new independent account launch to take a mutation lock between
            // Quit and Switch. Other CCC instances still coordinate through the profile locks.
            if (target is ActiveTarget.ChatGpt { ProfileId: { } accountId })
                ReserveMainDesktopSwitchAccounts(accountId);

            if (state is not null)
            {
                var installation = ResolveDesktopInstallation();
                ValidateManagedSwitchTarget(target);
                ownership = await StopManagedMainForTransitionAsync(state, installation, cancellationToken).ConfigureAwait(false);
                return new MainDesktopSwitchTransition(this, ownership,
                    token => LaunchManagedMainUnderGateAsync(ownership, installation, target, token));
            }

            // An external Native owner cannot yet be identified or stopped safely.
            // Keep the same cross-instance lease even for a Switch while Codex is closed.
            ownership = AcquireMainDesktopLease();
            EnsureNoUnresolvedMainLaunch();
            var discovery = new CodexDesktopDiscovery().Discover();
            if (discovery.Installation is { } closedInstallation)
            {
                var (data, _) = ResolveMainDesktopData(closedInstallation, requireExisting: false);
                EnsureNoUnknownMainDesktop(closedInstallation, Directory.Exists(data) ? data : null);
            }
            else if (discovery.State == CodexDesktopDiscoveryState.NotInstalled)
            {
                EnsureNoUnknownMainDesktop(null, null);
            }
            else
            {
                throw new InvalidOperationException("The installed Codex Desktop could not be verified before switching.");
            }
            return new MainDesktopSwitchTransition(this, ownership, reopen: null);
        }
        catch (ManagedMainDesktopQuitUnconfirmedException error)
        {
            ReleaseMainDesktopSwitch(ownership);
            throw new MainDesktopSwitchRefusedException(error.Message);
        }
        catch
        {
            ReleaseMainDesktopSwitch(ownership);
            throw;
        }
    }

    private void ReserveMainDesktopSwitchAccounts(Guid requested)
    {
        var accounts = _accountRegistry.Snapshot().Where(account => account.IsActive).Select(account => account.Id)
            .Append(requested).Distinct().ToArray();
        lock (_sync)
        {
            // An unpublished launch may be starting a separate multiplexer; there is no
            // admission snapshot to compare yet. Do not race its startup with mutations.
            if (_launchingProfileIds.Count != 0 || accounts.Any(IsChatGptProfileInUseOutsideMainDesktop))
                throw new MainDesktopSwitchRefusedException("A ChatGPT account involved in this switch is in use by a separate Codex profile, or another profile is starting. Finish that work before switching.");
            _mainDesktopSwitchAccounts.UnionWith(accounts);
        }
    }

    private void ReleaseMainDesktopSwitch(MainCodexDesktopLease? ownership)
    {
        try { ownership?.Dispose(); }
        finally
        {
            lock (_sync) _mainDesktopSwitchAccounts.Clear();
            _mainDesktopActivation.Release();
        }
    }

    private void ValidateManagedSwitchTarget(ActiveTarget target)
    {
        switch (target)
        {
            case ActiveTarget.Api api when _providerStore.GetById(api.Profile.Id) is
                { Status: ApiProviderProfileStatus.Active, MultiplexerEnabled: true } provider &&
                provider.GetEffectiveSelectedModel() is { Length: > 0 } model &&
                (provider.ModelInventory is null || provider.ModelInventory.Models.Any(item => item.Slug == model && item.Enabled)) &&
                !string.IsNullOrWhiteSpace(_apiKeyStore.GetApiKeyRevision(provider.EndpointId ?? provider.Id)):
                return;
            case ActiveTarget.ChatGpt { ProfileId: { } id } when _accountRegistry.Find(id) is { } account &&
                account.MultiplexerEnabled && account.HealthStatus != HealthStatus.NeedsReLogin &&
                !string.Equals(account.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase):
                var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                if (!HasManagedAccountCredential(account, home)) break;
                try
                {
                    var blob = LoadManagedAuthorization(account, home);
                    try { _ = VerifyManagedAccount(account, blob); }
                    finally { CryptographicOperations.ZeroMemory(blob); }
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretDecryptionException)
                {
                    break;
                }
        }
        throw new MainDesktopSwitchRefusedException("The requested connection is not ready for Managed Codex. Verify its credential and enable it for Multiplexer before switching.");
    }

    private sealed class MainDesktopSwitchTransition(CodexLaunchService owner, MainCodexDesktopLease ownership,
        Func<CancellationToken, Task<CodexLaunchSession>>? reopen) : IMainDesktopSwitchTransition
    {
        private MainCodexDesktopLease? _ownership = ownership;
        private Func<CancellationToken, Task<CodexLaunchSession>>? _reopen = reopen;

        public bool StoppedManagedDesktop { get; } = reopen is not null;

        public async Task ReopenManagedAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _ownership) is null || Interlocked.Exchange(ref _reopen, null) is not { } activate)
                throw new InvalidOperationException("This transition does not permit another Managed restart.");
            await activate(cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ownership, null) is { } handle) owner.ReleaseMainDesktopSwitch(handle);
        }
    }

    public bool TryBeginMainDesktopShutdown()
    {
        if (!_mainDesktopActivation.Wait(0)) return false;
        try
        {
            if (HasRecordedMainSession()) return false;
            _mainDesktopShutdownRequested = true;
            return true;
        }
        finally { _mainDesktopActivation.Release(); }
    }

    private bool HasRecordedMainSession()
    {
        lock (_sync) return _sessions.Values.Any(state => state.Manifest.DesktopUserDataDirectory is not null);
    }

    private void ThrowIfMainDesktopShuttingDown()
    {
        if (_mainDesktopShutdownRequested)
            throw new InvalidOperationException("Control Center is shutting down.");
    }

    private static MainCodexDesktopLease AcquireMainDesktopLease() => MainCodexDesktopLease.Acquire(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    private void EnsureNoUnresolvedMainLaunch(SessionState? owner = null)
    {
        if (!Directory.Exists(_paths.LaunchHomesDir) && owner is null) return;
        var ownerObserved = owner is null;
        foreach (var home in Directory.EnumerateDirectories(_paths.LaunchHomesDir))
        {
            var path = GetManifestPath(home);
            CodexProfileFiles.ValidateLocalPath(path);
            if (!_fs.FileExists(path)) continue;
            LaunchManifest? manifest;
            try { manifest = CodexManagedLaunchRecord.Deserialize<LaunchManifest>(_fs.ReadAllText(path)); }
            catch (JsonException) { manifest = null; }
            if (owner is not null && string.Equals(owner.Home, home, StringComparison.OrdinalIgnoreCase) &&
                manifest is { RuntimeKind: CodexLaunchRuntimeKind.Desktop, UseManagedWorkspace: true, UseMultipleProviders: true,
                    ProcessStartMayHaveBeenIssued: true } && manifest.SessionId == owner.Manifest.SessionId &&
                manifest.ProcessId == owner.Manifest.ProcessId && manifest.ProcessStartedAt == owner.Manifest.ProcessStartedAt &&
                manifest.DesktopExitSupervisor == owner.Manifest.DesktopExitSupervisor &&
                string.Equals(manifest.ProcessExecutablePath, owner.Manifest.ProcessExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(manifest.DesktopUserDataDirectory, owner.Manifest.DesktopUserDataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                ownerObserved = true;
                continue;
            }
            if (manifest is null || manifest.DesktopUserDataDirectory is not null)
                throw new InvalidOperationException("A previous launch record could not be excluded as a main Codex session. Recovery data was preserved.");
        }
        if (!ownerObserved) throw new InvalidOperationException("The current managed main Codex launch record could not be verified.");
    }

    public MainCodexDesktopState ReadMainDesktopState()
    {
        if (_mainDesktopActivation.CurrentCount == 0) return MainCodexDesktopState.Transition;
        lock (_sync)
        {
            var managed = _sessions.Values.Where(state => state.Manifest.DesktopUserDataDirectory is not null).Take(2).ToArray();
            if (managed.Length > 0)
                return managed is [var state] && IsCurrentManagedMain(state)
                    ? MainCodexDesktopState.Managed : MainCodexDesktopState.Unverified;
        }

        try
        {
            var installation = ResolveDesktopInstallation();
            var (data, _) = ResolveMainDesktopData(installation);
            EnsureNoUnknownMainDesktop(installation, data);
            EnsureNoUnresolvedMainLaunch();
            return MainCodexDesktopState.NotDetected;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return MainCodexDesktopState.Unverified;
        }
    }

    private static bool IsCurrentManagedMain(SessionState state) =>
        state.MainDesktopReady && !state.Recovered && !state.IsCompleted && !state.MainDesktopCleanupFailed &&
        !state.MainDesktopQuit.SignalMayHaveBeenIssued && state.MainDesktopLease is not null &&
        state.Backend?.Multiplexer?.GetDesktopStatus() is { Initialized: true, ConnectionId: not null } &&
        state.Manifest.ProcessExecutablePath is not null &&
        CodexProcessLifecycle.TryGetStartTime(state.Process) == state.Manifest.ProcessStartedAt &&
        string.Equals(CodexProcessLifecycle.TryGetExecutablePath(state.Process), state.Manifest.ProcessExecutablePath,
            StringComparison.OrdinalIgnoreCase);

    private CodexLaunchProfile ResolveMainDesktopLaunch()
    {
        var mainHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var config = Path.Combine(mainHome, "config.toml");
        CodexProfileFiles.ValidateLocalPath(config);
        if (_activeTargetResolver is null)
            throw new InvalidOperationException("The active connection for the main Codex could not be verified.");
        var activeAccounts = _accountRegistry.Snapshot().Where(account => account.IsActive).Take(2).ToArray();
        var account = activeAccounts is [var active] ? active : null;
        var target = _activeTargetResolver.ResolveActiveTarget(config, account?.Id);
        var profile = CreateMainDesktopLaunch(target, account);
        if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
        {
            var authorization = LoadManagedAuthorization(account!, mainHome);
            try { _ = VerifyManagedAccount(account!, authorization); }
            finally { CryptographicOperations.ZeroMemory(authorization); }
        }
        return profile;
    }

    internal static CodexLaunchProfile CreateMainDesktopLaunch(ActiveTarget target, ProfileMetadata? activeAccount)
    {
        var (kind, credential) = target switch
        {
            ActiveTarget.Api { Profile: { Status: ApiProviderProfileStatus.Active, MultiplexerEnabled: true } api } =>
                (CodexLaunchTargetKind.ApiProvider, api.Id),
            ActiveTarget.ChatGpt { ProfileId: { } id } when activeAccount?.Id == id &&
                activeAccount.IsActive && activeAccount.MultiplexerEnabled && activeAccount.HealthStatus != HealthStatus.NeedsReLogin &&
                !string.Equals(activeAccount.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase) =>
                (CodexLaunchTargetKind.ChatGptAccount, id),
            _ => throw new InvalidOperationException("The active main Codex connection is not verified and enabled for Multiplexer. No alternate connection was selected."),
        };
        // Stable internal launch identity. It is not saved or listed as a Launch Profile.
        return new()
        {
            Id = new Guid("128be865-5da1-4815-a129-59672c82c756"),
            Name = "Main Codex",
            TargetKind = kind,
            CredentialProfileId = credential,
            RuntimeKind = CodexLaunchRuntimeKind.Desktop,
            UseManagedWorkspace = true,
            UseMultipleProviders = true,
            UseMainDesktop = true,
        };
    }

    private static void ActivateDesktopWindow(Process process)
    {
        if (!OperatingSystem.IsWindows() || process.HasExited)
        {
            return;
        }

        process.Refresh();
        var handle = process.MainWindowHandle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        if (IsIconic(handle))
        {
            ShowWindow(handle, SW_RESTORE);
        }
        SetForegroundWindow(handle);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const int SW_RESTORE = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private async Task<CodexLaunchSession> LaunchCoreAsync(
        CodexLaunchProfile profile,
        MainCodexDesktopLease? mainDesktopLease,
        CodexDesktopInstallation? expectedInstallation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateProfile(profile);

        lock (_sync)
        {
            if (_sessions.Values.Any(session => session.Manifest.LaunchProfileId == profile.Id))
            {
                throw new InvalidOperationException($"'{profile.Name}' is already running.");
            }

            if (!profile.UseMultipleProviders && profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                _sessions.Values.Any(session =>
                    !session.Manifest.UseMultipleProviders && session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                    session.Manifest.CredentialProfileId == profile.CredentialProfileId))
            {
                throw new InvalidOperationException("This ChatGPT account already has a managed Codex session running.");
            }
        }

        var desktopInstallation = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop
            ? ResolveDesktopInstallation()
            : null;
        if (expectedInstallation is not null && desktopInstallation != expectedInstallation)
            throw new InvalidOperationException("The main Codex installation changed during startup.");
        if (profile.UseManagedWorkspace && !CodexManagedDesktopBackend.Supports(desktopInstallation))
        {
            throw new InvalidOperationException("The managed workspace requires a supported Codex Desktop build.");
        }

        var executable = desktopInstallation?.ExecutablePath ?? ResolveExecutable();
        var arguments = CodexProcessLauncher.ParseProfileArguments(profile.Arguments);
        CodexProfileConfiguration.ValidateLaunchArguments(arguments);
        var workingDirectory = CodexProcessLauncher.ResolveWorkingDirectory(profile.WorkingDirectory);
        using var homeLease = profile.UseMainDesktop ? null : CodexLaunchHomeLease.Acquire(_paths.Root, profile.Id);
        var home = GetHomePath(_paths.LaunchHomesDir, profile);
        var mainHome = profile.UseMainDesktop
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : null;
        string? mainDesktopData = null;
        string? mainDesktopStartupPath = null;
        if (profile.UseMainDesktop)
        {
            if (mainDesktopLease is null) throw new InvalidOperationException("Main Codex transition has no ownership lease.");
            (mainDesktopData, mainDesktopStartupPath) = ResolveMainDesktopData(desktopInstallation!);
        }
        CodexProfileFiles.ValidateLocalPath(GetManifestPath(home));
        CodexProfileFiles.ValidateLocalPath(CodexRuntimeAuthFile.GetPath(home));
        if (_fs.FileExists(GetManifestPath(home)) || _fs.FileExists(CodexRuntimeAuthFile.GetPath(home)))
        {
            throw new InvalidOperationException(
                "This launch profile has a prior session that still needs credential recovery. Its isolated home was preserved; restart Switchboard or resolve the saved session before launching again.");
        }

        // Invalidate before any change to the launch home, including a subsequently failed launch.
        homeLease?.InvalidateStopReceipt();
        _fs.CreateDirectory(home);
        try
        {
            WindowsSecretDirectory.RestrictToCurrentUser(home);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IdentityNotMappedException or IOException)
        {
            throw new InvalidOperationException(
                "Switchboard could not secure this isolated launch profile for the current Windows user. The Codex session was not started.",
                ex);
        }

        if (profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop)
        {
            _fs.CreateDirectory(Path.Combine(home, "user-data"));
        }

        IDisposable? profileLock = null;
        Process? startedProcess = null;
        SessionState? createdState = null;
        CodexManagedDesktopBackend? backend = null;
        var retainBackendAfterFailure = false;
        byte[]? authJson = null;
        CodexCredentialCommand? credentialCommand = null;
        string? initialFingerprint = null;
        string credentialName;
        string? model = null;
        ApiProviderProfile? provider = null;
        EffectiveToolPolicy? toolPolicy = null;
        string? catalogPath = null;
        Guid? credentialOwnerId = null;
        string? credentialRevision = null;
        LaunchManifest? manifest = null;
        MultiplexerContext? multiplexerContext = null;
        try
        {
            if (profile.UseMultipleProviders)
            {
                credentialName = profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount
                    ? _accountRegistry.Find(profile.CredentialProfileId)?.DisplayName ?? profile.Name
                    : _providerStore.GetById(profile.CredentialProfileId)?.DisplayName ?? profile.Name;
            }
            else if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
            {
                profileLock = await _coordinator.LockAsync(profile.CredentialProfileId, cancellationToken).ConfigureAwait(false);
                var account = _accountRegistry.Find(profile.CredentialProfileId)
                    ?? throw new InvalidOperationException("The selected ChatGPT account no longer exists.");
                if (account.IsActive)
                {
                    throw new InvalidOperationException(
                        "This account is currently active in the shared Codex home. Switch Switchboard to another account before launching an isolated CLI copy.");
                }

                if (string.Equals(account.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("This saved account is not a ChatGPT OAuth profile.");
                }

                if (!_vault.Exists(account.Id))
                {
                    throw new InvalidOperationException("The selected ChatGPT account has no saved credential in the vault.");
                }

                authJson = _vault.LoadBlob(account.Id);
                var (authFile, accountClaims) = AuthJsonReader.Identify(authJson);
                if (authFile is null ||
                    string.Equals(authFile.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "The saved credential is not a valid ChatGPT OAuth profile. Re-authenticate this account in Switchboard before launching it.");
                }

                var identityMatches = !string.IsNullOrWhiteSpace(account.AccountSub)
                    ? string.Equals(account.AccountSub, accountClaims.Sub, StringComparison.Ordinal)
                    : !string.IsNullOrWhiteSpace(account.AccountEmail) &&
                      string.Equals(account.AccountEmail, accountClaims.Email, StringComparison.OrdinalIgnoreCase);
                if (!identityMatches)
                {
                    throw new InvalidOperationException(
                        "The saved OAuth credential no longer matches the selected ChatGPT account. Re-authenticate the account in Switchboard before launching it.");
                }

                initialFingerprint = Fingerprint.Compute(authJson);
                credentialName = account.DisplayName;
                if (!string.IsNullOrWhiteSpace(profile.Model))
                {
                    model = profile.Model;
                }
            }
            else
            {
                provider = _providerStore.GetById(profile.CredentialProfileId)
                    ?? throw new InvalidOperationException("The selected API provider no longer exists.");
                if (provider.Status != ApiProviderProfileStatus.Active)
                {
                    throw new InvalidOperationException("The selected API provider is not active.");
                }

                provider.TransportOverrides?.Validate();
                toolPolicy = EffectiveToolPolicy.Resolve(provider);

                credentialOwnerId = provider.EndpointId ?? provider.Id;
                credentialRevision = _apiKeyStore.GetApiKeyRevision(credentialOwnerId.Value);
                if (string.IsNullOrWhiteSpace(credentialRevision))
                {
                    throw new InvalidOperationException("The selected API provider has no saved API key.");
                }
                credentialCommand = new CodexCredentialCommand(
                    _keyBrokerInstaller.EnsureInstalled(),
                    ["--key-id", credentialOwnerId.Value.ToString("D"), "--revision", credentialRevision]);

                model = string.IsNullOrWhiteSpace(profile.Model)
                    ? provider.GetEffectiveSelectedModel()
                    : profile.Model;
                if (string.IsNullOrWhiteSpace(model))
                {
                    throw new InvalidOperationException("Choose an exact model for this API launch profile.");
                }

                if (provider.ModelInventory is not null)
                {
                    var inventoryItem = provider.ModelInventory.Models.FirstOrDefault(item =>
                        string.Equals(item.Slug, model, StringComparison.Ordinal));
                    if (inventoryItem is null || !inventoryItem.Enabled)
                    {
                        throw new InvalidOperationException("The exact model is not enabled in the selected API provider's inventory.");
                    }
                }
                else
                {
                    if (!string.Equals(provider.GetEffectiveSelectedModel(), model, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("The exact API model cannot be validated because this provider has no inventory. Select its current model or refresh its inventory first.");
                    }
                }

                catalogPath = _catalogService.EnsureProfileModelCatalog(provider, toolPolicy: toolPolicy);
                if (string.IsNullOrWhiteSpace(catalogPath))
                {
                    throw new InvalidOperationException(
                        "Codex could not build a profile-specific model catalog for this API launch. Refresh the provider inventory or choose an enabled model before launching.");
                }

                credentialName = provider.DisplayName;
            }

            _sharedStorage.Remove(home);

            var connection = _paths.GetCodexProfileFiles(profile.CredentialProfileId,
                api: profile.TargetKind == CodexLaunchTargetKind.ApiProvider);
            var revision = profile.UseMultipleProviders ? default :
                WriteHomeConfiguration(connection, provider, model, catalogPath, toolPolicy, home,
                    credentialCommand, credentialOwnerId ?? profile.CredentialProfileId,
                    credentialRevision ?? initialFingerprint!, executable, desktopInstallation?.Version);
            model = revision.Settings?.Model;
            if (profile.UseManagedWorkspace)
            {
                var workspaceRoot = mainHome is null ? _paths.ManagedWorkspaceDir : Path.Combine(_paths.Root, "main-workspace");
                CodexProfileFiles.ValidateLocalPath(workspaceRoot);
                _fs.CreateDirectory(workspaceRoot);
                WindowsSecretDirectory.RestrictToCurrentUser(workspaceRoot);
                var workspace = mainHome is null ? new CodexManagedWorkspace(workspaceRoot) :
                    new CodexManagedWorkspace(workspaceRoot, mainHome, ResolveMainSqliteHome(mainHome));
                if (mainHome is not null)
                {
                    // The private native workers must be able to read and preserve stored Goals from the main history.
                    var workspaceConfig = Path.Combine(workspaceRoot, "config.toml");
                    CodexProfileFiles.ValidateLocalPath(workspaceConfig);
                    if (!_fs.FileExists(workspaceConfig))
                        _fs.WriteAllTextAtomic(workspaceConfig, "[features]\ngoals = true\n");
                }
                // Native workers append per-connection and generation directories. Keep their Windows
                // SQLite temporary files out of the longer composite Desktop launch-home path.
                var workerDirectory = Path.Combine(_paths.TempRoot, "workers", profile.Id.ToString("N"));
                CodexProfileFiles.ValidateLocalPath(workerDirectory);
                _fs.CreateDirectory(workerDirectory);
                WindowsSecretDirectory.RestrictToCurrentUser(workerDirectory);
                var observer = new CodexAppServerProcessLifecycleObserverAdapter(_processRegistry);
                if (profile.UseMultipleProviders)
                {
                    var store = new CodexProfileRevisionStore(_paths.ManagedProfileRevisionsDir, _paths.CatalogsDir, _fs);
                    var desktopVersion = desktopInstallation!.Version;
                    var runtimeIdentity = ReadRuntimeIdentity(executable, desktopVersion);
                    Lazy<CodexCatalogRuntime>? catalogRuntime = null;
                    if (mainHome is not null)
                    {
                        // The managed App Server uses the Store CLI. Its startup config requests reuse this identity.
                        var cli = Path.Combine(Path.GetDirectoryName(executable)!, "resources", "codex.exe");
                        // Preparation runs after the App Server verifies the embedded CLI hash.
                        catalogRuntime = new(() => new(cli, CodexRuntimeResolver.ProbeVersion(cli), runtimeIdentity));
                    }
                    multiplexerContext = new(store, desktopVersion, runtimeIdentity,
                        connection.ProfileId, profile.Model, workspace.RootDirectory, mainHome, catalogRuntime);
                    var connections = ReadMultiplexerRegistrations(multiplexerContext);
                    var selected = ReadMultiplexerDefault(multiplexerContext, connections);
                    _fs.WriteAllTextAtomic(Path.Combine(home, "config.toml"),
                        CodexIsolatedConfig.Render(new CodexIsolatedConfig(null)));
                    backend = await CodexManagedDesktopBackend.StartMultiplexerAsync(desktopInstallation, workspace, store,
                        connections, selected, workingDirectory, workerDirectory, observer, cancellationToken).ConfigureAwait(false);
                    if (_usageCollector is not null && backend.Multiplexer is { } usageMux)
                        usageMux.ApiTokenUsageObserved += _usageCollector.Observe;
                    if (selected is null) PersistMultiplexerDefault(multiplexerContext, null);
                }
                else backend = provider is null
                    ? await CodexManagedDesktopBackend.StartOfficialAsync(desktopInstallation!, workspace, revision.Store,
                        revision.Revision, workingDirectory, workerDirectory, BindManagedChatGptAsync, observer,
                        cancellationToken).ConfigureAwait(false)
                    : await CodexManagedDesktopBackend.StartAsync(desktopInstallation!, workspace, revision.Store,
                        revision.Revision, workingDirectory, workerDirectory, observer, cancellationToken).ConfigureAwait(false);
            }
            else if (provider is not null && model is not null)
            {
                var expectedModels = provider.ModelInventory?.Models
                    .Where(item => item.Enabled && (item.Availability != ModelAvailability.NotReported ||
                        item.DiscoverySource is ModelDiscoverySource.Manual or ModelDiscoverySource.Mixed))
                    .Select(item => item.Slug)
                    .ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);
                expectedModels.Add(model);

                var verification = await _runtimeModelCatalogVerifier.VerifyAtHomeAsync(
                    home,
                    provider.StableCodexProviderId,
                    model,
                    expectedModels,
                    cancellationToken).ConfigureAwait(false);
                if (!verification.Succeeded)
                {
                    throw new InvalidOperationException(
                        $"The isolated API launch profile did not pass Codex runtime verification: {verification.FailureReason ?? "the exact provider/model catalog was not available"}");
                }
            }

            var sessionId = Guid.NewGuid();
            manifest = new LaunchManifest
            {
                SessionId = sessionId,
                LaunchProfileId = profile.Id,
                TargetKind = profile.TargetKind,
                RuntimeKind = profile.RuntimeKind,
                RuntimeKindRecorded = true,
                CredentialProfileId = profile.CredentialProfileId,
                CredentialOwnerId = credentialOwnerId,
                CredentialRevision = credentialRevision,
                ConfigurationRevision = revision.Revision?.RevisionId,
                SourceConfigurationHash = revision.Revision?.SourceHash,
                UseManagedWorkspace = profile.UseManagedWorkspace,
                UseMultipleProviders = profile.UseMultipleProviders,
                DesktopUserDataDirectory = mainDesktopData,
                ProfileName = profile.Name.Trim(),
                CredentialName = credentialName,
                Model = model,
                WorkingDirectory = workingDirectory,
                ProcessId = 0,
                ProcessStartedAt = DateTimeOffset.MinValue,
                ProcessStartMayHaveBeenIssued = false,
                InitialAuthFingerprint = backend is null ? initialFingerprint : null,
            };

            // Persist recovery metadata before placing a plaintext OAuth copy in an
            // isolated CODEX_HOME. The false marker proves startup can safely recover
            // this home if the app exits before it records start intent.
            await PersistLaunchManifestAsync(home, manifest, cancellationToken).ConfigureAwait(false);
            if (authJson is not null && backend is null)
            {
                CodexRuntimeAuthFile.Apply(home, authJson, _fs);
            }

            // A zero-PID manifest is recoverable only while this remains false.
            // From this durable marker onward, a crash may leave an untracked child.
            if (desktopInstallation is not null && CodexDesktopParentLifetime.IsSupported(desktopInstallation))
            {
                manifest.DesktopExitSupervisor = TryStartDesktopExitSupervisor(GetManifestPath(home), sessionId, cancellationToken);
            }

            manifest.ProcessStartMayHaveBeenIssued = true;
            await PersistLaunchManifestAsync(home, manifest, cancellationToken).ConfigureAwait(false);
            using (await _processRegistry.AcquireProcessLifecycleLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                if (mainDesktopData is not null)
                {
                    // A regular Store launch does not participate in the CCC lease and may
                    // have opened the Electron profile while the managed backend was preparing.
                    EnsureNoUnknownMainDesktop(desktopInstallation!, mainDesktopData, _processRegistry.GetOwnedProcessTreeIds());
                    var current = ResolveMainDesktopLaunch();
                    if (ResolveDesktopInstallation() != desktopInstallation || current.TargetKind != profile.TargetKind ||
                        current.CredentialProfileId != profile.CredentialProfileId)
                        throw new InvalidOperationException("The main Codex installation or active connection changed during startup.");
                }
                startedProcess = CodexProcessLauncher.Start(new CodexProcessLaunchOptions(
                    executable, arguments, workingDirectory, mainHome ?? home, null,
                    ApiKeyEnvironmentVariable: ApiKeyEnvironmentVariable,
                    DesktopInstallation: desktopInstallation,
                    EnableLoopbackDebugging: desktopInstallation is not null,
                    DesktopSupervisorProcessId: manifest.DesktopExitSupervisor?.ProcessId)
                {
                    ManagedBackend = backend,
                    DesktopUserDataDirectory = mainDesktopStartupPath,
                    UseRegisteredDesktopActivation = profile.UseMainDesktop,
                });
                RegisterLaunchProcess(startedProcess, profile.RuntimeKind);
            }
            manifest.ProcessId = startedProcess.Id;
            manifest.ProcessExecutablePath = CodexProcessLifecycle.TryGetExecutablePath(startedProcess);
            manifest.ProcessStartedAt = CodexProcessLifecycle.TryGetStartTime(startedProcess)
                ?? throw new InvalidOperationException("Switchboard could not verify the started Codex process timestamp; the isolated session was rolled back.");
            // Publish the verified identity together. Recovery cannot use a PID without its start time.
            await PersistLaunchManifestAsync(home, manifest, CancellationToken.None).ConfigureAwait(false);
            var presentation = ToSession(manifest, home);
            var state = new SessionState(startedProcess, home, manifest, presentation, profileLock)
            {
                CanRecordWorkspaceStop = desktopInstallation is not null && CodexStoppedWorkspaceReceipt.IsQualified(desktopInstallation) &&
                    IsIsolatedDesktop(profile) && homeLease is not null && backend is null && manifest.DesktopExitSupervisor is not null &&
                    string.Equals(manifest.ProcessExecutablePath, desktopInstallation.ExecutablePath, StringComparison.OrdinalIgnoreCase),
            };
            createdState = state;
            state.Backend = backend;
            state.MultiplexerContext = multiplexerContext;
            backend?.BindDesktop(startedProcess);
            if (mainDesktopData is not null)
            {
                // Starting into an already open regular user-data profile can hand off to
                // the original process. Own the App Server handshake before reporting success.
                using var ready = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ready.CancelAfter(TimeSpan.FromMinutes(2));
                try { await backend!.WaitForDesktopAsync(ready.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("The main Codex window did not connect. Close that window before starting the managed main profile.");
                }
                state.MainDesktopReady = true;
            }

            lock (_sync)
            {
                state.MainDesktopLease = mainDesktopLease?.TransferToSession();
                state.HomeLease = homeLease?.TransferToSession();
                _sessions.Add(sessionId, state);
            }

            profileLock = null;
            if (revision.Revision is { } launchRevision)
            {
                var launchModel = profile.Model;
                state.Revisions = new CodexProfileRevisionCoordinator(launchRevision,
                    () => PrepareCurrentRevision(connection, revision.Store, launchRevision, revision.Configuration, launchModel, backend),
                    backend is null ? null : backend.ApplyAsync);
                state.Revisions.StatusChanged += OnProfileRevisionChanged;
                state.RevisionWatcher = new CodexProfileRevisionWatcher(connection, state.Revisions.ObserveAsync);
                if (backend is not null)
                {
                    backend.Revisions = state.Revisions;
                    backend.NativeIdleBoundary += (_, _) => state.RevisionWatcher?.RequestRead();
                }
                state.RevisionWatcher.RequestRead();
            }
            else OnMultiplexerProfilesChanged();
            if (backend is not null && desktopInstallation is not null)
            {
                state.ProfileFolderCancellation = new CancellationTokenSource();
                state.ProfileFolderTask = backend.Multiplexer is { } multiplexer
                    ? AttachManagedProfilesAsync(state, desktopInstallation, multiplexer, state.ProfileFolderCancellation.Token)
                    : AttachProfileFolderAsync(state, desktopInstallation, connection, state.ProfileFolderCancellation.Token);
            }

            WatchProcess(state);
            startedProcess = null;
            if (authJson is not null)
            {
                CryptographicOperations.ZeroMemory(authJson);
                authJson = null;
            }

            PublishSessionsChanged();
            return presentation;
        }
        catch
        {
            using var exitSupervisor = manifest?.DesktopExitSupervisor is { } supervisor
                ? DesktopExitSupervisor.TryRequestStop(manifest.SessionId, supervisor)
                : null;
            if (startedProcess is not null && manifest is not null)
            {
                var processStopped = await CodexProcessLifecycle.StopFailedLaunchAsync(startedProcess, profile.RuntimeKind,
                    manifest.DesktopExitSupervisor is not null).ConfigureAwait(false);

                if (!processStopped)
                {
                    manifest.ProcessId = startedProcess.Id;
                    manifest.ProcessStartedAt = CodexProcessLifecycle.TryGetStartTime(startedProcess) ?? manifest.ProcessStartedAt;
                    if (manifest.ProcessStartedAt != default)
                    {
                        try
                        {
                            await PersistLaunchManifestAsync(home, manifest, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // The launch-attempt marker and isolated credential are still preserved.
                        }
                    }

                    try
                    {
                        using (await _processRegistry.AcquireProcessLifecycleLeaseAsync(CancellationToken.None).ConfigureAwait(false))
                        {
                            RegisterLaunchProcess(startedProcess, profile.RuntimeKind);
                        }
                    }
                    catch { }

                    var retainedState = createdState ?? new SessionState(
                        startedProcess,
                        home,
                        manifest,
                        ToSession(manifest, home, DateTimeOffset.UtcNow),
                        profileLock);
                    retainedState.Backend = backend;
                    retainedState.MainDesktopReady = false;
                    retainedState.CanRecordWorkspaceStop = false;
                    lock (_sync)
                    {
                        retainedState.MainDesktopLease ??= mainDesktopLease?.TransferToSession();
                        retainedState.HomeLease ??= homeLease?.TransferToSession();
                        _sessions[manifest.SessionId] = retainedState;
                    }

                    createdState = retainedState;
                    retainBackendAfterFailure = true;
                    profileLock = null;
                    try { WatchProcess(retainedState); }
                    catch { }

                    PublishSessionsChanged();
                    PublishWarning(
                        $"Codex did not stop after a failed launch of '{profile.Name}'. Its isolated session and credential recovery files were preserved; stop it from Launch Profiles before relaunching.");
                }
                else
                {
                    if (createdState is not null && profileLock is null)
                    {
                        try
                        {
                            await CompleteSessionAsync(createdState).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    else
                    {
                        startedProcess.Dispose();
                        _fs.Delete(CodexRuntimeAuthFile.GetPath(home));
                        _fs.Delete(GetManifestPath(home));
                    }
                }
            }
            else if (startedProcess is null && createdState is null)
            {
                // No CLI process owns this freshly seeded home, so discard only the
                // plaintext auth copy created by this failed launch attempt.
                _fs.Delete(CodexRuntimeAuthFile.GetPath(home));
                _fs.Delete(GetManifestPath(home));
            }

            if (authJson is not null)
            {
                CryptographicOperations.ZeroMemory(authJson);
            }

            if (backend is not null && !retainBackendAfterFailure)
            {
                try { await backend.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException)
                {
                    PublishWarning("Could not confirm that the managed Codex App Server exited.");
                }
            }

            profileLock?.Dispose();
            throw;
        }
    }

    public Task StopSessionAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        StopSessionCoreAsync(sessionId, explicitStop: true, cancellationToken);

    private async Task StopSessionCoreAsync(Guid sessionId, bool explicitStop, CancellationToken cancellationToken)
    {
        SessionState? state;
        lock (_sync)
        {
            _sessions.TryGetValue(sessionId, out state);
        }

        if (state is null)
        {
            return;
        }
        if (state.Manifest.DesktopUserDataDirectory is not null)
            throw new InvalidOperationException("Finish active work and use the main Codex window's Quit command. Control Center cannot verify an orderly stop remotely.");

        // The Exited observer also completes the session and disposes this Process.
        await state.CompletionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.IsCompleted) return;
            if (!explicitStop || !await TryStopForWorkspaceCopyAsync(state, cancellationToken).ConfigureAwait(false))
            {
                await CodexProcessLifecycle.StopAsync(state.Process, state.Presentation.RuntimeKind, sessionId,
                    DesktopExitSupervisor, state.Manifest.DesktopExitSupervisor, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            state.CompletionGate.Release();
        }
        await CompleteSessionAsync(state).ConfigureAwait(false);
    }

    private static async Task<bool> TryStopForWorkspaceCopyAsync(SessionState state, CancellationToken cancellationToken)
    {
        if (!state.CanRecordWorkspaceStop || state.Recovered || state.Process.HasExited ||
            CodexProcessLifecycle.TryGetStartTime(state.Process) != state.Manifest.ProcessStartedAt)
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        using var supervisor = DesktopExitSupervisor.TryRequestStop(state.Manifest.SessionId, state.Manifest.DesktopExitSupervisor);
        if (supervisor is null) return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        try { await state.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The managed Codex Desktop process is still running. Use that instance's Quit command to finish closing the profile.");
        }
        state.ObservedWorkspaceStop = state.Process.ExitCode == 0;
        return true;
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        Guid[] sessionIds;
        lock (_sync)
        {
            sessionIds = _sessions.Values.Where(state => !state.Recovered && state.Manifest.DesktopUserDataDirectory is null)
                .Select(state => state.Manifest.SessionId).ToArray();
        }

        await Task.WhenAll(sessionIds.Select(sessionId => StopSessionCoreAsync(sessionId, explicitStop: false, cancellationToken)))
            .ConfigureAwait(false);
    }

    private void RecoverPreviousSessions()
    {
        if (!Directory.Exists(_paths.LaunchHomesDir))
        {
            return;
        }

        foreach (var home in Directory.EnumerateDirectories(_paths.LaunchHomesDir))
        {
            var manifestPath = GetManifestPath(home);
            if (!_fs.FileExists(manifestPath))
            {
                continue;
            }

            LaunchManifest? manifest;
            string observedRecord;
            try
            {
                CodexProfileFiles.ValidateLocalPath(manifestPath);
                CodexProfileFiles.ValidateLocalPath(CodexRuntimeAuthFile.GetPath(home));
                observedRecord = _fs.ReadAllText(manifestPath);
                manifest = CodexManagedLaunchRecord.Deserialize<LaunchManifest>(observedRecord);
            }
            catch
            {
                PublishWarning($"A saved Codex launch session record could not be read: {manifestPath}");
                continue;
            }

            if (manifest is null)
            {
                continue;
            }
            if (manifest.DesktopUserDataDirectory is not null && manifest.MainDesktopQuitMayHaveBeenIssued)
            {
                PublishWarning("An interrupted main Codex Quit could not be verified. Its launch record was preserved; use the existing Codex window if present.");
                continue;
            }

            using var recoveryLease = TryAcquireRecoveryHomeLease(manifest, manifestPath, observedRecord, out var deferRecovery);
            if (deferRecovery) continue;

            var runtimeKind = ResolveRuntimeKind(manifest, home);
            manifest.RuntimeKind = runtimeKind;
            var credentialHomeSecured =
                manifest.TargetKind != CodexLaunchTargetKind.ChatGptAccount ||
                TrySecureCredentialHome(home, manifest.ProfileName);

            if (manifest.ProcessId <= 0)
            {
                if (manifest.ProcessStartMayHaveBeenIssued == false)
                {
                    // The durable launch-attempt marker proves Process.Start was
                    // not reached, so normal credential recovery is safe.
                    if (credentialHomeSecured)
                    {
                        RecoverExitedSession(home, manifest);
                    }
                    continue;
                }

                // The child may have started just before Switchboard stopped but
                // before its PID was atomically written to the manifest. Do not
                // treat a true/missing legacy marker as proof it is safe to remove auth.json.
                PublishWarning(
                    $"Could not verify whether managed Codex session '{manifest.ProfileName}' started before Switchboard stopped. Its isolated home and credential recovery files were preserved; resolve this session before launching it again.");
                continue;
            }

            if (manifest.ProcessStartedAt == default)
            {
                PublishWarning(
                    $"Could not verify the start time of managed Codex session '{manifest.ProfileName}'. Its isolated home and credential recovery files were preserved; resolve this session before launching it again.");
                continue;
            }

            var recovered = CodexProcessLifecycle.Recover(manifest, out var process);
            if (recovered == CodexProcessRecoveryState.Running && process is not null)
            {
                try
                {
                    IDisposable? profileLock = manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount
                        ? _coordinator.Lock(manifest.CredentialProfileId)
                        : null;
                    var state = new SessionState(process, home, manifest, ToSession(manifest, home), profileLock)
                    {
                        Recovered = true,
                    };
                    try
                    {
                        using (_processRegistry.AcquireProcessLifecycleLease())
                        {
                            // Keep the process identifiable for recovery, but do not inherit permission to stop it at exit.
                            _processRegistry.RegisterOwnedProcess(process, allowForceTerminationOnShutdown: false);
                        }
                    }
                    catch
                    {
                        profileLock?.Dispose();
                        throw;
                    }
                    lock (_sync)
                    {
                        state.HomeLease = recoveryLease?.TransferToSession();
                        _sessions[manifest.SessionId] = state;
                    }
                    try { WatchProcess(state); }
                    catch
                    {
                        lock (_sync)
                        {
                            _sessions.Remove(manifest.SessionId);
                            state.HomeLease?.Dispose();
                        }
                        state.ProfileLock?.Dispose();
                        _processRegistry.UnregisterOwnedProcess(manifest.ProcessId);
                        throw;
                    }
                    continue;
                }
                catch (Exception ex)
                {
                    process.Dispose();
                    Debug.WriteLine($"[LaunchRecovery] Process verification failed for session {manifest.SessionId}: {ex.GetType().Name}");
                    recovered = CodexProcessRecoveryState.Unverified;
                }
            }

            if (recovered == CodexProcessRecoveryState.Unverified)
            {
                PublishWarning(
                    $"Could not verify whether managed Codex session '{manifest.ProfileName}' is still running. Its isolated home and credential recovery files were preserved; resolve this session before launching it again.");
                continue;
            }

            if (recovered == CodexProcessRecoveryState.Exited && credentialHomeSecured)
            {
                RecoverExitedSession(home, manifest);
            }
        }
    }

    private CodexLaunchHomeLease? TryAcquireRecoveryHomeLease(LaunchManifest manifest, string manifestPath,
        string observedRecord, out bool deferRecovery)
    {
        deferRecovery = false;
        if (manifest.DesktopUserDataDirectory is not null || manifest.LaunchProfileId == Guid.Empty) return null;

        CodexLaunchHomeLease? lease = null;
        try
        {
            lease = CodexLaunchHomeLease.TryAcquire(_paths.Root, manifest.LaunchProfileId);
            // Do not recover from the optimistic read if another owner changed the launch receipt.
            if (lease is not null && _fs.FileExists(manifestPath) &&
                string.Equals(_fs.ReadAllText(manifestPath), observedRecord, StringComparison.Ordinal))
            {
                // An unresolved native session cannot coexist with a previous proof of Stop.
                lease.InvalidateStopReceipt();
                return lease;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or IdentityNotMappedException or InvalidDataException)
        {
            PublishWarning("Could not verify exclusive ownership of a saved Codex profile. Its recovery data was preserved.");
        }
        lease?.Dispose();
        deferRecovery = true;
        return null;
    }

    private bool TrySecureCredentialHome(string home, string profileName)
    {
        try
        {
            WindowsSecretDirectory.RestrictToCurrentUser(home);
            return true;
        }
        catch (Exception ex)
        {
            PublishWarning(
                $"Could not secure the isolated credential home for '{profileName}'. Its auth file and recovery record were preserved; fix the folder permissions before resolving this session. {ex.Message}");
            return false;
        }
    }

    private void RecoverExitedSession(string home, LaunchManifest manifest)
    {
        if (manifest.TargetKind != CodexLaunchTargetKind.ChatGptAccount || manifest.UseManagedWorkspace)
        {
            _fs.Delete(GetManifestPath(home));
            return;
        }

        IDisposable? profileLock = null;
        try
        {
            profileLock = _coordinator.Lock(manifest.CredentialProfileId);
            var authPath = CodexRuntimeAuthFile.GetPath(home);
            if (_fs.FileExists(authPath))
            {
                var bytes = _fs.ReadAllBytes(authPath);
                try
                {
                    var changed = !string.Equals(
                        Fingerprint.Compute(bytes),
                        manifest.InitialAuthFingerprint,
                        StringComparison.OrdinalIgnoreCase);
                    if (changed && !string.IsNullOrWhiteSpace(manifest.InitialAuthFingerprint))
                    {
                        if (!_accountCredentials.PersistIsolatedLaunchRefreshUnderLock(
                                manifest.CredentialProfileId,
                                manifest.InitialAuthFingerprint,
                                bytes))
                        {
                            PublishWarning(
                                $"A stopped Codex session refreshed '{manifest.CredentialName}', but its credential had changed in Switchboard. The isolated auth file was preserved at {authPath}.");
                            return;
                        }
                    }

                    _fs.Delete(authPath);
                    _fs.Delete(GetManifestPath(home));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }
            else
            {
                _fs.Delete(GetManifestPath(home));
            }
        }
        catch (Exception ex)
        {
            PublishWarning($"Could not recover a stopped Codex session credential: {ex.Message}");
        }
        finally
        {
            profileLock?.Dispose();
        }
    }

    private void RegisterLaunchProcess(Process process, CodexLaunchRuntimeKind runtimeKind) =>
        _processRegistry.RegisterOwnedProcess(process, allowForceTerminationOnShutdown: runtimeKind != CodexLaunchRuntimeKind.Desktop);

    private void WatchProcess(SessionState state)
    {
        if (state.WatcherAttached)
        {
            return;
        }

        state.Process.EnableRaisingEvents = true;
        state.Process.Exited += (_, _) => _ = CompleteSessionAsync(state);
        state.WatcherAttached = true;
        if (state.Process.HasExited)
        {
            _ = CompleteSessionAsync(state);
        }
    }

    private async Task CompleteSessionAsync(SessionState state)
    {
        await state.CompletionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (state.IsCompleted)
            {
                return;
            }

            if (state.MainDesktopCleanupFailed)
                throw new InvalidOperationException("The prior main Codex transport cleanup did not finish.");

            if (state.ProfileFolderCancellation is { } folderCancellation)
            {
                await folderCancellation.CancelAsync().ConfigureAwait(false);
                if (state.ProfileFolderTask is { } task) await task.ConfigureAwait(false);
                folderCancellation.Dispose();
                state.ProfileFolderCancellation = null;
            }

            if (state.Revisions is { } revisions) revisions.StatusChanged -= OnProfileRevisionChanged;
            if (state.Backend is { } backend)
            {
                await backend.DisposeAsync().ConfigureAwait(false);
                state.Backend = null;
            }
            if (state.RevisionWatcher is { } watcher)
            {
                await watcher.DisposeAsync().ConfigureAwait(false);
                state.RevisionWatcher = null;
            }

            var authPath = CodexRuntimeAuthFile.GetPath(state.Home);
            var manifestPath = GetManifestPath(state.Home);
            var keepRecoveryData = state.Manifest.MainDesktopQuitMayHaveBeenIssued &&
                (!state.Process.HasExited || state.Process.ExitCode != 0);
            if (keepRecoveryData) PublishWarning("Managed Codex did not confirm an orderly exit. Its launch record was preserved.");
            state.MainDesktopQuit.Dispose(); // Release admission only after all owned workers and transport are gone.

            if (!state.Manifest.UseManagedWorkspace && state.ProfileLock is not null && _fs.FileExists(authPath))
            {
                keepRecoveryData = !TrySecureCredentialHome(state.Home, state.Manifest.ProfileName);
                byte[]? bytes = null;
                try
                {
                    if (!keepRecoveryData)
                    {
                        bytes = _fs.ReadAllBytes(authPath);
                        var currentFingerprint = Fingerprint.Compute(bytes);
                        if (!string.Equals(
                                currentFingerprint,
                                state.Manifest.InitialAuthFingerprint,
                                StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(state.Manifest.InitialAuthFingerprint))
                        {
                            if (!_accountCredentials.PersistIsolatedLaunchRefreshUnderLock(
                                    state.Manifest.CredentialProfileId,
                                    state.Manifest.InitialAuthFingerprint,
                                    bytes))
                            {
                                keepRecoveryData = true;
                                PublishWarning(
                                    $"Codex refreshed '{state.Manifest.CredentialName}', but Switchboard could not safely write the new credential back. The auth file was preserved at {authPath}.");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    keepRecoveryData = true;
                    PublishWarning($"Codex stopped, but its refreshed credential could not be saved: {ex.Message}");
                }
                finally
                {
                    if (bytes is not null)
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                    }
                }
            }

            if (!keepRecoveryData)
            {
                if (!state.Manifest.UseManagedWorkspace) _fs.Delete(authPath);
                _fs.Delete(manifestPath);
                if (state.ObservedWorkspaceStop && state.HomeLease is { } homeLease)
                {
                    try { CodexStoppedWorkspaceReceipt.Record(homeLease, state.Manifest.SessionId, state.Home); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        PublishWarning("Codex stopped, but its workspace stop receipt could not be saved.");
                    }
                }
            }

            state.ProfileLock?.Dispose();
            state.ProfileLock = null;
            _processRegistry.UnregisterOwnedProcess(state.Manifest.ProcessId);
            lock (_sync)
            {
                _sessions.Remove(state.Manifest.SessionId);
                state.HomeLease?.Dispose();
                state.HomeLease = null;
            }
            state.MainDesktopLease?.Dispose();
            state.MainDesktopLease = null;

            state.IsCompleted = true;
            state.Process.Dispose();
            PublishSessionsChanged();
        }
        catch
        {
            if (state.Manifest.DesktopUserDataDirectory is not null && !state.IsCompleted && !state.MainDesktopCleanupFailed)
            {
                state.MainDesktopCleanupFailed = true;
                PublishWarning("Main Codex transport cleanup could not be verified. The session remains reserved.");
            }
            throw;
        }
        finally
        {
            state.CompletionGate.Release();
        }
    }

    private static async Task AttachProfileFolderAsync(SessionState state, CodexDesktopInstallation installation,
        CodexProfileFiles connection, CancellationToken cancellationToken)
    {
        var userData = Path.Combine(state.Home, "user-data");
        var owner = new WindowsCodexDesktopListenerOwnerResolver();
        var attachment = new CodexDesktopProfileFolderAttachment();
        try
        {
            while (!state.Process.HasExited)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                try
                {
                    if (CodexDesktopDebugEndpoint.TryReadManagedProfile(userData, installation.ExecutablePath,
                            state.Process.Id, state.Manifest.ProcessStartedAt, owner, out var endpoint) && endpoint is not null)
                    {
                        var status = await attachment.RunAsync(endpoint, installation.Version, connection,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        if (status.Succeeded || status.DiagnosticCode == "desktop.profile-folder.version-unverified") return;
                    }
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                    exception is OperationCanceledException or IOException or HttpRequestException or System.Net.WebSockets.WebSocketException)
                {
                    // The owned renderer can appear late or replace its target during startup.
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The renderer is auxiliary to the launch. Its lifetime cannot block stopping Codex.
        }
    }

    private string ResolveExecutable()
    {
        var runtime = _runtimeResolver.ResolveCurrentRuntime(_settings.CodexExecutablePathOverride);
        if (string.IsNullOrWhiteSpace(runtime.ExecutablePath) || !File.Exists(runtime.ExecutablePath))
        {
            throw new InvalidOperationException("Codex CLI was not found. Install it or select a valid executable in Settings.");
        }

        return runtime.ExecutablePath;
    }

    private static CodexDesktopInstallation ResolveDesktopInstallation()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Codex Desktop launch profiles are available only on Windows.");
        }

        var result = new CodexDesktopDiscovery().Discover();
        return result.Installation ??
            throw new InvalidOperationException($"Could not verify the installed Codex Desktop package ({result.DiagnosticCode}).");
    }

    private static DesktopExitSupervisorIdentity? TryStartDesktopExitSupervisor(
        string manifestPath, Guid sessionId, CancellationToken cancellationToken)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) ||
            !string.Equals(Path.GetFileName(executable), "CodexSwitchboard.exe", StringComparison.OrdinalIgnoreCase) ||
            Assembly.GetEntryAssembly()?.GetName().Name != "CodexSwitchboard")
        {
            return null;
        }

        return DesktopExitSupervisor.TryStart(executable, manifestPath, sessionId, cancellationToken);
    }

    private (CodexProfileRevision Revision, CodexProfileModelSettings Settings, CodexIsolatedConfig Configuration,
        CodexProfileRevisionStore Store) WriteHomeConfiguration(
        CodexProfileFiles connection, ApiProviderProfile? provider, string? model,
        string? catalogPath, EffectiveToolPolicy? toolPolicy, string home,
        CodexCredentialCommand? credentialCommand, Guid owner, string authorization, string executable, Version? desktopVersion)
    {
        if (provider is not null)
        {
            ImportLegacyTransportTimings(connection, provider);
            ImportLegacyModelDefaults(connection, provider);
        }
        var route = provider is null ? null : BuildProfileRoute(provider, toolPolicy, credentialCommand);
        var trusted = new CodexIsolatedConfig(model, route, CatalogPath: catalogPath)
        {
            DesktopVersion = desktopVersion,
        };
        var runtimeIdentity = ReadRuntimeIdentity(executable, desktopVersion);
        var routeRevision = ProfileRouteRevision(route);
        var store = new CodexProfileRevisionStore(_paths.ManagedProfileRevisionsDir, _paths.CatalogsDir, _fs);
        connection.EnsureConfiguration();
        var revision = store.Prepare(connection, trusted, owner,
            ProfileCredentialRevision(authorization), routeRevision, runtimeIdentity);
        var config = store.ReadEffectiveConfiguration(revision);
        _fs.WriteAllTextAtomic(Path.Combine(home, "config.toml"), config);
        return (revision, CodexProfileConfiguration.ReadModelSettings(config), trusted, store);
    }

    private static string ReadRuntimeIdentity(string executable, Version? desktopVersion)
    {
        var runtime = desktopVersion is not null
            ? Path.Combine(Path.GetDirectoryName(executable)!, "resources", "codex.exe")
            : executable;
        using var stream = File.OpenRead(runtime);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private Task BindManagedChatGptAsync(CodexProfileRevision revision, ICodexAppServerRequests worker,
        CancellationToken cancellationToken) => BindManagedChatGptAsync(revision, worker, null, cancellationToken);

    private async Task BindManagedChatGptAsync(CodexProfileRevision revision, ICodexAppServerRequests worker,
        string? mainHome, CancellationToken cancellationToken)
    {
        var account = _accountRegistry.Find(revision.CredentialReference)
            ?? throw new UnauthorizedAccessException("The bound ChatGPT credential is unavailable.");
        var blob = LoadManagedAuthorization(account, mainHome);
        try
        {
            var accountId = AuthJsonReader.TryRead(blob)?.AccountId;
            if (ProfileCredentialRevision(Fingerprint.Compute(blob)) != revision.CredentialRevision ||
                string.IsNullOrWhiteSpace(accountId))
            {
                throw new UnauthorizedAccessException("The bound ChatGPT credential is unavailable or has changed.");
            }

            await CodexNativeChatGptAccount.BindAsync(worker, blob, accountId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    private CodexProfileRevision PrepareCurrentRevision(CodexProfileFiles files, CodexProfileRevisionStore store,
        CodexProfileRevision initial, CodexIsolatedConfig startup, string? launchModel, CodexManagedDesktopBackend? backend,
        string? mainHome = null, CodexCatalogRuntime? catalogRuntime = null)
    {
        if (backend?.IsBoundAuthorizationRejected == true)
            throw new UnauthorizedAccessException("The bound ChatGPT authorization needs renewal.");

        var trusted = startup;
        string authorization;
        if (startup.Provider is null)
        {
            if (_accountRegistry.Find(files.ProfileId) is not { } account || !HasManagedAccountCredential(account, mainHome))
            {
                throw new UnauthorizedAccessException("The bound ChatGPT credential is unavailable.");
            }

            var blob = LoadManagedAuthorization(account, mainHome);
            try { authorization = VerifyManagedAccount(account, blob); }
            finally { CryptographicOperations.ZeroMemory(blob); }
        }
        else
        {
            var provider = _providerStore.GetById(files.ProfileId);
            if (provider is null || provider.Status != ApiProviderProfileStatus.Active ||
                (provider.EndpointId ?? provider.Id) != initial.CredentialReference ||
                _apiKeyStore.GetApiKeyRevision(initial.CredentialReference) is not { Length: > 0 } keyRevision)
            {
                throw new UnauthorizedAccessException("The bound API credential is unavailable.");
            }

            authorization = keyRevision;
            var policy = EffectiveToolPolicy.Resolve(provider);
            var route = BuildProfileRoute(provider, policy, startup.Provider.CredentialCommand);
            if (ProfileRouteRevision(route) != initial.RouteRevision)
            {
                throw new UnauthorizedAccessException("The account or API route changed.");
            }

            var selected = string.IsNullOrWhiteSpace(launchModel) ? provider.GetEffectiveSelectedModel() : launchModel;
            var catalog = _catalogService.FindPublishedProfileModelCatalog(provider, policy, catalogRuntime)
                ?? throw new InvalidDataException("The model catalog has no published revision for this connection.");
            trusted = startup with
            {
                Model = selected,
                Provider = route,
                CatalogPath = catalog,
            };
        }

        var credential = ProfileCredentialRevision(authorization);
        if (credential != initial.CredentialRevision)
        {
            throw new UnauthorizedAccessException("The bound Codex credential changed.");
        }

        return store.Prepare(files, trusted, initial.CredentialReference, credential, initial.RouteRevision, initial.RuntimeIdentity);
    }

    private void ImportLegacyModelDefaults(CodexProfileFiles files, ApiProviderProfile profile)
    {
        var result = CodexLegacyModelDefaults.Import(files, profile.ModelOverrides);
        if (result.ExternalEditKept)
            PublishWarning("An external config.toml edit won over the legacy model settings import. The current file and migration receipt were kept.");
        else if (result.RetainedKeys.Count > 0)
            PublishWarning($"Existing config.toml settings took priority over legacy model defaults ({string.Join(", ", result.RetainedKeys)}). The legacy values were kept in the profile's migration receipt.");
    }

    private void ImportLegacyTransportTimings(CodexProfileFiles files, ApiProviderProfile profile)
    {
        files.EnsureConfiguration(profile.StableCodexProviderId);
        if (profile.TransportOverrides is not { } transport) return;
        var result = CodexLegacyModelDefaults.ImportTransport(files, profile.StableCodexProviderId,
            transport.RequestMaxRetries, transport.StreamMaxRetries, transport.StreamIdleTimeoutMs, transport.WebSocketConnectTimeoutMs);
        if (result.ExternalEditKept)
            PublishWarning("An external config.toml edit won over the legacy transport settings import. The profile and migration receipt were kept.");
        else if (result.RetainedKeys.Count > 0)
            PublishWarning($"Existing config.toml settings took priority over legacy transport timings ({string.Join(", ", result.RetainedKeys)}).");
    }

    private static string ProfileCredentialRevision(string authorization) =>
        CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(authorization));

    private static CodexIsolatedProviderRoute BuildProfileRoute(ApiProviderProfile provider, EffectiveToolPolicy? toolPolicy,
        CodexCredentialCommand? command)
    {
        var transport = provider.TransportOverrides;
        return new(provider.StableCodexProviderId, provider.DisplayName, provider.BaseUrl, provider.WireApi, string.Empty,
            toolPolicy?.AllowHostedWebSearch, toolPolicy?.AllowStandaloneWebSearch == true,
            SupportsWebSockets: transport?.SupportsWebSockets, SupportsStandaloneWebSearch: transport?.SupportsStandaloneWebSearch,
            QueryParams: transport?.QueryParams, HttpHeaders: transport?.HttpHeaders, EnvHttpHeaders: transport?.EnvHttpHeaders)
        {
            CredentialCommand = command,
        };
    }

    private static string ProfileRouteRevision(CodexIsolatedProviderRoute? route) =>
        CodexProfileRevisionStore.Hash(JsonSerializer.SerializeToUtf8Bytes(route is null ? null : route with { Name = string.Empty }));

    private void OnProfileRevisionChanged(object? sender, EventArgs args) => PublishSessionsChanged();

    private static (string DataPath, string StartupPath) ResolveMainDesktopData(CodexDesktopInstallation installation,
        bool requireExisting = true, bool verifyAvailable = true)
    {
        // This is the regular Electron profile of the currently qualified Store build.
        if (installation.PackageFamilyName != "OpenAI.Codex_2p2nqsd0c76g0" ||
            (installation.Version != new Version(26, 1201, 5006, 0) && installation.Version != new Version(26, 1209, 2433, 0) &&
             installation.Version != new Version(26, 1209, 2770, 0)))
            throw new NotSupportedException("The main Desktop profile path is unverified for this Codex build.");

        var packaged = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", installation.PackageFamilyName, "LocalCache", "Roaming", "Codex", "web", "Codex");
        var regular = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Codex", "web", "Codex");
        var path = File.Exists(Path.Combine(packaged, "Local State")) ? packaged : regular;
        CodexProfileFiles.ValidateLocalPath(path);
        if (requireExisting && !File.Exists(Path.Combine(path, "Local State")))
            throw new DirectoryNotFoundException("The main Codex Desktop profile was not found.");
        // Windows redirects the regular Chromium startup path into the package's LocalCache.
        if (requireExisting && verifyAvailable) EnsureMainDesktopProfileAvailable(path);
        return (path, regular);
    }

    internal static void EnsureMainDesktopProfileAvailable(string physicalUserDataDirectory)
    {
        var lockPath = Path.Combine(physicalUserDataDirectory, "lockfile");
        CodexProfileFiles.ValidateLocalPath(lockPath);
        try { using var desktopLock = File.Open(lockPath, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (FileNotFoundException) { }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            throw new InvalidOperationException("Close the regular Codex window before launching this profile.", exception);
        }
    }

    private static void EnsureNoUnknownMainDesktop(CodexDesktopInstallation? installation, string? physicalUserDataDirectory,
        IReadOnlyCollection<int>? verifiedOwnedProcesses = null, IReadOnlyCollection<int>? verifiedDesktopTree = null,
        DateTimeOffset desktopStartedAt = default)
    {
        if (physicalUserDataDirectory is not null) EnsureMainDesktopProfileAvailable(physicalUserDataDirectory);
        // A missing Chromium lock file is not evidence that the exact Store package is idle.
        // Until ownership of an external process is proven, never close it or start a second writer.
        var packageRoot = installation is null ? null :
            Path.TrimEndingDirectorySeparator(installation.InstallLocation) + Path.DirectorySeparatorChar;
        var embeddedCli = installation is null ? null : Path.Combine(installation.InstallLocation, "app", "resources", "codex.exe");
        using var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        var names = new[] { "ChatGPT", "codex", Path.GetFileNameWithoutExtension(installation?.ExecutablePath) ?? "ChatGPT" };
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    if (process.HasExited || process.SessionId != sessionId) continue;
                    var executable = CodexProcessLifecycle.TryGetExecutablePath(process);
                    if (embeddedCli is not null && verifiedOwnedProcesses?.Contains(process.Id) == true &&
                        string.Equals(executable, embeddedCli, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (installation is not null && verifiedDesktopTree?.Contains(process.Id) == true &&
                        string.Equals(executable, installation.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                        CodexProcessLifecycle.TryGetStartTime(process) is { } started && started >= desktopStartedAt)
                        continue;
                    if (IsStoreDesktopProcessPath(executable, packageRoot) ||
                        (executable is null && !process.HasExited))
                        throw new InvalidOperationException("A running Codex process could not be excluded as an owner of the main profile. Finish active work and quit the main Codex normally before retrying.");
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    internal static bool IsStoreDesktopProcessPath(string? executable, string? installedPackageDirectoryPrefix) =>
        executable is not null &&
        ((installedPackageDirectoryPrefix is not null && executable.StartsWith(installedPackageDirectoryPrefix, StringComparison.OrdinalIgnoreCase)) ||
         executable.Contains(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase));

    private string ResolveMainSqliteHome(string? primaryHome = null)
    {
        try
        {
            var codexHome = primaryHome ?? _paths.Codex.CodexHome;
            var configPath = Path.Combine(codexHome, "config.toml");
            var config = _fs.FileExists(configPath) ? _fs.ReadAllText(configPath) : null;
            return CodexSqliteHome.Resolve(codexHome, config,
                primaryHome is null ? Environment.GetEnvironmentVariable(CodexSqliteHome.EnvironmentVariable) : null);
        }
        catch (Exception ex) when (ex is not CodexLaunchProfileSharingException)
        {
            throw new CodexLaunchProfileSharingException(
                CodexLaunchProfileSharingFailureReason.MainStoragePathUnresolved,
                "Switchboard could not safely resolve the main Codex SQLite storage path.", ex);
        }
    }

    private void PublishSessionsChanged()
    {
        try { SessionsChanged?.Invoke(this, EventArgs.Empty); }
        catch { }
    }

    private void PublishWarning(string message)
    {
        Action<string>? handlers;
        lock (_warningSync)
        {
            handlers = _warningRaised;
            if (handlers is null)
            {
                _pendingWarnings.Add(message);
                return;
            }
        }

        try { handlers.Invoke(message); }
        catch { }
    }

    internal static string GetHomePath(string root, CodexLaunchProfile profile)
    {
        var runtimeSuffix = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop ? "-desktop" : string.Empty;
        var id = profile.Id.ToString("N");
        if (profile.UseMainDesktop)
        {
            // The retained companion path has separate ownership and is not a persistent additional profile.
            return Path.Combine(root, $"{id}-{(int)profile.TargetKind}-{profile.CredentialProfileId:N}{runtimeSuffix}");
        }

        CodexProfileFiles.ValidateLocalPath(root);
        var canonical = Path.Combine(root, id);
        if (!Directory.Exists(root)) return canonical;

        var matches = Directory.EnumerateDirectories(root)
            .Where(path => IsHomeForProfile(Path.GetFileName(path), id))
            .Take(2)
            .ToArray();
        // Reuse a unique legacy home in place. Multiple paths may contain distinct histories;
        // do not select by current credential, recency, or apparent emptiness.
        return matches.Length switch
        {
            0 => canonical,
            1 => matches[0],
            _ => throw new InvalidOperationException(
                $"More than one saved home exists for this launch profile under '{root}' (profile ID {id}). No home was selected or changed. Resolve the saved homes before launching again."),
        };
    }

    private static bool IsHomeForProfile(string directoryName, string id)
    {
        if (directoryName.Equals(id, StringComparison.OrdinalIgnoreCase)) return true;
        var parts = directoryName.Split('-');
        return parts.Length is 3 or 4 && parts[0].Equals(id, StringComparison.OrdinalIgnoreCase) &&
            parts[1] is "1" or "2" && Guid.TryParseExact(parts[2], "N", out _) &&
            (parts.Length == 3 || parts[3].Equals("desktop", StringComparison.OrdinalIgnoreCase));
    }

    private static string GetManifestPath(string home) => Path.Combine(home, ManifestFileName);

    private Task PersistLaunchManifestAsync(string home, LaunchManifest manifest, CancellationToken cancellationToken)
    {
        var path = GetManifestPath(home);
        var content = manifest.Serialize();
        return WriteLaunchManifestWithContentionRetryAsync(() => _fs.WriteAllTextAtomic(path, content), cancellationToken);
    }

    internal static async Task WriteLaunchManifestWithContentionRetryAsync(Action write, CancellationToken cancellationToken)
    {
        const int accessDenied = unchecked((int)0x80070005);
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation = unchecked((int)0x80070021);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                write();
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 4 &&
                error is (UnauthorizedAccessException or IOException) &&
                error.HResult is accessDenied or sharingViolation or lockViolation)
            {
                // Windows can refuse move-replace while the exit supervisor reads the old file, even with delete sharing.
                await Task.Delay(20 << attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void ValidateProfile(CodexLaunchProfile profile)
    {
        if (profile.Id == Guid.Empty)
        {
            throw new InvalidOperationException("The launch profile needs a stable identifier.");
        }

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            throw new InvalidOperationException("Enter a name for the launch profile.");
        }

        if (profile.CredentialProfileId == Guid.Empty ||
            profile.TargetKind is not (CodexLaunchTargetKind.ChatGptAccount or CodexLaunchTargetKind.ApiProvider) ||
            profile.RuntimeKind is not (CodexLaunchRuntimeKind.Cli or CodexLaunchRuntimeKind.Desktop))
        {
            throw new InvalidOperationException("Choose a valid runtime and ChatGPT account or API provider for the launch profile.");
        }

        if (profile.ShareChatsWithMainCodex)
        {
            throw new InvalidOperationException(
                "Live sharing with the primary Codex home is disabled because its SQLite and history writers are not coordinated. No primary workspace data was transferred.");
        }
        if (profile.UseManagedWorkspace && profile.RuntimeKind != CodexLaunchRuntimeKind.Desktop)
        {
            throw new InvalidOperationException("The managed workspace requires a Desktop launch with its own native storage.");
        }
        if (profile.UseMainDesktop && (profile.RuntimeKind != CodexLaunchRuntimeKind.Desktop || !profile.UseMultipleProviders ||
            profile.ShareChatsWithMainCodex || !string.IsNullOrWhiteSpace(profile.Arguments)))
        {
            throw new InvalidOperationException("The main Codex window requires a multi-provider Desktop profile without custom launch arguments.");
        }

        if (profile.UseMultipleProviders && (!profile.UseManagedWorkspace ||
            (!profile.UseMainDesktop && string.IsNullOrWhiteSpace(profile.WorkingDirectory))))
            throw new InvalidOperationException("A multi-provider launch requires the managed workspace and an explicit project directory.");
    }

    private static CodexLaunchSession ToSession(LaunchManifest manifest, string home, DateTimeOffset? observedStartFallback = null) => new(
        manifest.SessionId,
        manifest.LaunchProfileId,
        manifest.TargetKind,
        manifest.RuntimeKind ?? CodexLaunchRuntimeKind.Cli,
        manifest.ProfileName,
        manifest.CredentialName,
        manifest.Model,
        manifest.WorkingDirectory,
        manifest.ProcessId,
        manifest.ProcessStartedAt != default
            ? manifest.ProcessStartedAt
            : observedStartFallback ?? manifest.ProcessStartedAt)
    {
        CodexHomePath = home,
        CredentialProfileId = manifest.CredentialProfileId,
        CredentialOwnerId = manifest.CredentialOwnerId,
        CredentialRevision = manifest.CredentialRevision,
        ConfigurationRevision = manifest.ConfigurationRevision,
        SourceConfigurationHash = manifest.SourceConfigurationHash,
        ProfileRevisionState = manifest.UseManagedWorkspace ? CodexProfileRevisionState.RuntimeUnverified : null,
        UseMultipleProviders = manifest.UseMultipleProviders,
        DesktopUserDataDirectory = manifest.DesktopUserDataDirectory,
    };

    private CodexLaunchRuntimeKind ResolveRuntimeKind(LaunchManifest manifest, string home)
    {
        if (manifest.RuntimeKindRecorded && manifest.RuntimeKind is { } recorded && Enum.IsDefined(recorded))
            return recorded;

        // The directory suffix is the original runtime identity marker. It must
        // take precedence because older manifests serialized the enum's default
        // value (CLI) even for Desktop profiles.
        if (Path.GetFileName(home).EndsWith("-desktop", StringComparison.OrdinalIgnoreCase))
        {
            return CodexLaunchRuntimeKind.Desktop;
        }

        if (manifest.RuntimeKind is { } savedRuntimeKind &&
            Enum.IsDefined(savedRuntimeKind))
        {
            return savedRuntimeKind;
        }

        // For legacy CLI homes without a suffix, use the saved profile preference
        // when available, then preserve the historical CLI default.
        var configuredRuntimeKind = _settings.CodexLaunchProfiles?
            .FirstOrDefault(profile => profile.Id == manifest.LaunchProfileId)
            ?.RuntimeKind;
        return configuredRuntimeKind is { } fallbackRuntimeKind &&
               Enum.IsDefined(fallbackRuntimeKind)
            ? fallbackRuntimeKind
            : CodexLaunchRuntimeKind.Cli;
    }

    private sealed class SessionState(
        Process process,
        string home,
        LaunchManifest manifest,
        CodexLaunchSession presentation,
        IDisposable? profileLock)
    {
        public Process Process { get; } = process;
        public string Home { get; } = home;
        public LaunchManifest Manifest { get; } = manifest;
        public CodexLaunchSession Presentation { get; } = presentation;
        public bool Recovered { get; init; }
        public bool CanRecordWorkspaceStop { get; set; }
        public bool ObservedWorkspaceStop { get; set; }
        public bool MainDesktopReady { get; set; }
        public bool MainDesktopCleanupFailed { get; set; }
        public IDisposable? ProfileLock { get; set; } = profileLock;
        public FileStream? MainDesktopLease { get; set; }
        public FileStream? HomeLease { get; set; }
        public SemaphoreSlim CompletionGate { get; } = new(1, 1);
        public ManagedMainDesktopQuit MainDesktopQuit { get; } = new();
        public bool IsCompleted { get; set; }
        public bool WatcherAttached { get; set; }
        public CodexProfileRevisionCoordinator? Revisions { get; set; }
        public CodexManagedDesktopBackend? Backend { get; set; }
        public MultiplexerContext? MultiplexerContext { get; set; }
        public CodexProfileRevisionWatcher? RevisionWatcher { get; set; }
        public CancellationTokenSource? ProfileFolderCancellation { get; set; }
        public Task? ProfileFolderTask { get; set; }
    }

    private sealed class LaunchManifest : CodexManagedLaunchRecord
    {
        public Guid LaunchProfileId { get; set; }
        public bool RuntimeKindRecorded { get; set; }
        public bool UseManagedWorkspace { get; set; }
        public bool UseMultipleProviders { get; set; }
        public string? DesktopUserDataDirectory { get; set; }
        public bool MainDesktopQuitMayHaveBeenIssued { get; set; }
        public CodexLaunchTargetKind TargetKind { get; set; }
        public Guid CredentialProfileId { get; set; }
        public Guid? CredentialOwnerId { get; set; }
        public string? CredentialRevision { get; set; }
        public string? ConfigurationRevision { get; set; }
        public string? SourceConfigurationHash { get; set; }
        public string ProfileName { get; set; } = string.Empty;
        public string CredentialName { get; set; } = string.Empty;
        public string? Model { get; set; }
        public string WorkingDirectory { get; set; } = string.Empty;
        public string? InitialAuthFingerprint { get; set; }
    }
}
