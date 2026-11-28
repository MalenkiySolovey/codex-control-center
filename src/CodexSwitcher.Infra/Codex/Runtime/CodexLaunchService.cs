using Credential.VaultKit;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;
using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Infra.Common.Paths;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>
/// Launches user-owned interactive Codex CLI or Desktop processes with a per-recipe CODEX_HOME.
/// ChatGPT auth is copied from the encrypted vault only while a process is running, the
/// account operation lock is held for that lifetime, and rotated credentials are written
/// back before the plaintext auth file is removed.
/// </summary>
public sealed class CodexLaunchService : ICodexLaunchService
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
    private readonly object _sync = new();
    private readonly object _warningSync = new();
    private readonly Dictionary<Guid, SessionState> _sessions = [];
    private readonly HashSet<Guid> _launchingProfileIds = [];
    private readonly HashSet<Guid> _launchingChatGptProfileIds = [];
    private readonly List<string> _pendingWarnings = [];
    private Action<string>? _warningRaised;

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
        ISwitchboardCodexProcessRegistry processRegistry)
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

        RecoverPreviousSessions();
    }

    public IReadOnlyList<CodexLaunchSession> GetRunningSessions()
    {
        lock (_sync)
        {
            return _sessions.Values
                .Select(session => session.Presentation)
                .OrderBy(session => session.StartedAt)
                .ToList();
        }
    }

    public bool IsChatGptProfileInUse(Guid profileId)
    {
        lock (_sync)
        {
            return _launchingChatGptProfileIds.Contains(profileId) ||
                _sessions.Values.Any(session =>
                    session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                    session.Manifest.CredentialProfileId == profileId);
        }
    }

    public async Task<CodexLaunchSession> LaunchAsync(
        CodexLaunchProfile profile,
        CancellationToken cancellationToken = default)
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

            if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                (_launchingChatGptProfileIds.Contains(profile.CredentialProfileId) ||
                 _sessions.Values.Any(session =>
                     session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                     session.Manifest.CredentialProfileId == profile.CredentialProfileId)))
            {
                throw new InvalidOperationException("This ChatGPT account already has a managed Codex session running or launching.");
            }

            _launchingProfileIds.Add(profile.Id);
            if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
            {
                _launchingChatGptProfileIds.Add(profile.CredentialProfileId);
            }
        }

        try
        {
            var launch = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop
                ? Task.Run(() => LaunchCoreAsync(profile, cancellationToken), cancellationToken)
                : LaunchCoreAsync(profile, cancellationToken);
            return await launch.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _launchingProfileIds.Remove(profile.Id);
                if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
                {
                    _launchingChatGptProfileIds.Remove(profile.CredentialProfileId);
                }
            }
        }
    }

    private async Task<CodexLaunchSession> LaunchCoreAsync(
        CodexLaunchProfile profile,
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

            if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                _sessions.Values.Any(session =>
                    session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                    session.Manifest.CredentialProfileId == profile.CredentialProfileId))
            {
                throw new InvalidOperationException("This ChatGPT account already has a managed Codex session running.");
            }
        }

        var desktopInstallation = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop
            ? ResolveDesktopInstallation()
            : null;
        var executable = desktopInstallation?.ExecutablePath ?? ResolveExecutable();
        var arguments = CodexProcessLauncher.ParseProfileArguments(profile.Arguments);
        var workingDirectory = CodexProcessLauncher.ResolveWorkingDirectory(profile.WorkingDirectory);
        var home = GetHomePath(profile);
        if (_fs.FileExists(GetManifestPath(home)) || _fs.FileExists(CodexRuntimeAuthFile.GetPath(home)))
        {
            throw new InvalidOperationException(
                "This launch profile has a prior session that still needs credential recovery. Its isolated home was preserved; restart Switchboard or resolve the saved session before launching again.");
        }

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
        byte[]? authJson = null;
        CodexCredentialCommand? credentialCommand = null;
        string? sharedSqliteHome = null;
        string? initialFingerprint = null;
        string credentialName;
        string? model = null;
        ApiProviderProfile? provider = null;
        CodexModelOverrides? modelOverrides = null;
        EffectiveToolPolicy? toolPolicy = null;
        string? catalogPath = null;
        Guid? credentialOwnerId = null;
        string? credentialRevision = null;
        LaunchManifest? manifest = null;
        try
        {
            if (profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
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

                    modelOverrides = inventoryItem.UserOverrides ?? provider.ModelOverrides;
                    catalogPath = _catalogService.EnsureProfileModelCatalog(
                        provider,
                        model,
                        inventoryItem.UserOverrides?.ContextWindowTokens ?? inventoryItem.ContextWindow,
                        modelOverrides,
                        toolPolicy);
                }
                else
                {
                    if (!string.Equals(provider.GetEffectiveSelectedModel(), model, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("The exact API model cannot be validated because this provider has no inventory. Select its current model or refresh its inventory first.");
                    }

                    modelOverrides = provider.ModelOverrides;
                    // Legacy API profiles may not have a persisted inventory yet.
                    // Still build an isolated catalog for the explicitly selected
                    // model; launching without one exposes Codex's unrelated
                    // built-in OpenAI model list in this isolated API session.
                    catalogPath = _catalogService.EnsureProfileModelCatalog(
                        provider,
                        model,
                        modelOverrides?.ContextWindowTokens,
                        modelOverrides,
                        toolPolicy);
                }

                if (string.IsNullOrWhiteSpace(catalogPath))
                {
                    throw new InvalidOperationException(
                        "Codex could not build a profile-specific model catalog for this API launch. Refresh the provider inventory or choose an enabled model before launching.");
                }

                credentialName = provider.DisplayName;
            }

            if (profile.ShareChatsWithMainCodex)
            {
                sharedSqliteHome = ResolveMainSqliteHome();
                _sharedStorage.Prepare(home, _paths.Codex.CodexHome, sharedSqliteHome);
            }
            else
            {
                _sharedStorage.Remove(home);
            }

            WriteHomeConfiguration(provider, model, modelOverrides, catalogPath, toolPolicy, home, sharedSqliteHome, credentialCommand);
            if (provider is not null && model is not null)
            {
                var expectedModels = provider.ModelInventory?.Models
                    .Where(item => item.Enabled)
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
                CredentialProfileId = profile.CredentialProfileId,
                CredentialOwnerId = credentialOwnerId,
                CredentialRevision = credentialRevision,
                ProfileName = profile.Name.Trim(),
                CredentialName = credentialName,
                Model = model,
                WorkingDirectory = workingDirectory,
                ProcessId = 0,
                ProcessStartedAt = DateTimeOffset.MinValue,
                ProcessStartMayHaveBeenIssued = false,
                InitialAuthFingerprint = initialFingerprint,
            };

            // Persist recovery metadata before placing a plaintext OAuth copy in an
            // isolated CODEX_HOME. The false marker proves startup can safely recover
            // this home if the app exits before it records start intent.
            _fs.WriteAllTextAtomic(GetManifestPath(home), manifest.Serialize());
            if (authJson is not null)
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
            _fs.WriteAllTextAtomic(GetManifestPath(home), manifest.Serialize());
            using (await _processRegistry.AcquireProcessLifecycleLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                startedProcess = CodexProcessLauncher.Start(new CodexProcessLaunchOptions(
                    executable, arguments, workingDirectory, home, sharedSqliteHome,
                    ApiKeyEnvironmentVariable: ApiKeyEnvironmentVariable,
                    DesktopInstallation: desktopInstallation,
                    EnableLoopbackDebugging: CodexDesktopBalanceLaunchPolicy.ShouldEnableLoopbackDebugging(
                        _settings.CodexDesktopApiBalanceIntegrationEnabled, profile),
                    DesktopSupervisorProcessId: manifest.DesktopExitSupervisor?.ProcessId));
                RegisterLaunchProcess(startedProcess, profile.RuntimeKind);
            }
            manifest.ProcessId = startedProcess.Id;
            manifest.ProcessExecutablePath = CodexProcessLifecycle.TryGetExecutablePath(startedProcess);
            _fs.WriteAllTextAtomic(GetManifestPath(home), manifest.Serialize());
            manifest.ProcessStartedAt = CodexProcessLifecycle.TryGetStartTime(startedProcess)
                ?? throw new InvalidOperationException("Switchboard could not verify the started Codex process timestamp; the isolated session was rolled back.");
            var presentation = ToSession(manifest, home);
            var state = new SessionState(startedProcess, home, manifest, presentation, profileLock);
            createdState = state;

            _fs.WriteAllTextAtomic(GetManifestPath(home), manifest.Serialize());
            lock (_sync)
            {
                _sessions.Add(sessionId, state);
            }

            profileLock = null;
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
                    try
                    {
                        _fs.WriteAllTextAtomic(GetManifestPath(home), manifest.Serialize());
                    }
                    catch
                    {
                        // The pre-start marker and isolated credential are still
                        // preserved even if refreshing recovery metadata fails.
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
                    lock (_sync)
                    {
                        _sessions[manifest.SessionId] = retainedState;
                    }

                    createdState = retainedState;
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

            profileLock?.Dispose();
            throw;
        }
    }

    public async Task StopSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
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

        await CodexProcessLifecycle.StopAsync(state.Process, state.Presentation.RuntimeKind, sessionId,
            DesktopExitSupervisor, state.Manifest.DesktopExitSupervisor, cancellationToken).ConfigureAwait(false);
        await CompleteSessionAsync(state).ConfigureAwait(false);
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        Guid[] sessionIds;
        lock (_sync)
        {
            sessionIds = _sessions.Keys.ToArray();
        }

        await Task.WhenAll(sessionIds.Select(sessionId => StopSessionAsync(sessionId, cancellationToken)))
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
            try
            {
                manifest = CodexManagedLaunchRecord.Deserialize<LaunchManifest>(_fs.ReadAllText(manifestPath));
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
                    var state = new SessionState(process, home, manifest, ToSession(manifest, home), profileLock);
                    lock (_sync)
                    {
                        _sessions[manifest.SessionId] = state;
                    }

                    using (_processRegistry.AcquireProcessLifecycleLease())
                    {
                        RegisterLaunchProcess(process, runtimeKind);
                    }
                    WatchProcess(state);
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
        if (manifest.TargetKind != CodexLaunchTargetKind.ChatGptAccount)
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

            var authPath = CodexRuntimeAuthFile.GetPath(state.Home);
            var manifestPath = GetManifestPath(state.Home);
            var keepRecoveryData = false;
            if (state.ProfileLock is not null && _fs.FileExists(authPath))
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
                _fs.Delete(authPath);
                _fs.Delete(manifestPath);
            }

            state.ProfileLock?.Dispose();
            state.ProfileLock = null;
            _processRegistry.UnregisterOwnedProcess(state.Manifest.ProcessId);
            lock (_sync)
            {
                _sessions.Remove(state.Manifest.SessionId);
            }

            state.IsCompleted = true;
            state.Process.Dispose();
            PublishSessionsChanged();
        }
        finally
        {
            state.CompletionGate.Release();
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

    private void WriteHomeConfiguration(
        ApiProviderProfile? provider, string? model, CodexModelOverrides? modelOverrides, string? catalogPath,
        EffectiveToolPolicy? toolPolicy, string home, string? sharedSqliteHome, CodexCredentialCommand? credentialCommand)
    {
        var transport = provider?.TransportOverrides;
        var route = provider is null ? null : new CodexIsolatedProviderRoute(
            provider.StableCodexProviderId, provider.DisplayName, provider.BaseUrl, provider.WireApi, string.Empty,
            toolPolicy?.AllowHostedWebSearch, toolPolicy?.AllowStandaloneWebSearch == true,
            transport?.RequestMaxRetries, transport?.StreamMaxRetries, transport?.StreamIdleTimeoutMs,
            transport?.WebSocketConnectTimeoutMs, transport?.SupportsWebSockets, transport?.SupportsStandaloneWebSearch,
            transport?.QueryParams, transport?.HttpHeaders, transport?.EnvHttpHeaders)
        {
            CredentialCommand = credentialCommand,
        };
        var config = CodexIsolatedConfig.Render(new(model, route, modelOverrides, catalogPath, sharedSqliteHome));
        _fs.WriteAllTextAtomic(Path.Combine(home, "config.toml"), config);
    }

    private string ResolveMainSqliteHome()
    {
        try
        {
            var configPath = _paths.Codex.ConfigTomlPath;
            var config = _fs.FileExists(configPath) ? _fs.ReadAllText(configPath) : null;
            return CodexSqliteHome.Resolve(_paths.Codex.CodexHome, config,
                Environment.GetEnvironmentVariable(CodexSqliteHome.EnvironmentVariable));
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

    private string GetHomePath(CodexLaunchProfile profile)
    {
        // Preserve the original CLI home path for profiles saved before runtime support.
        var runtimeSuffix = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop ? "-desktop" : string.Empty;
        return Path.Combine(
            _paths.LaunchHomesDir,
            $"{profile.Id:N}-{(int)profile.TargetKind}-{profile.CredentialProfileId:N}{runtimeSuffix}");
    }

    private static string GetManifestPath(string home) => Path.Combine(home, ManifestFileName);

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
    };

    private CodexLaunchRuntimeKind ResolveRuntimeKind(LaunchManifest manifest, string home)
    {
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
        public IDisposable? ProfileLock { get; set; } = profileLock;
        public SemaphoreSlim CompletionGate { get; } = new(1, 1);
        public bool IsCompleted { get; set; }
        public bool WatcherAttached { get; set; }
    }

    private sealed class LaunchManifest : CodexManagedLaunchRecord
    {
        public Guid LaunchProfileId { get; set; }
        public CodexLaunchTargetKind TargetKind { get; set; }
        public Guid CredentialProfileId { get; set; }
        public Guid? CredentialOwnerId { get; set; }
        public string? CredentialRevision { get; set; }
        public string ProfileName { get; set; } = string.Empty;
        public string CredentialName { get; set; } = string.Empty;
        public string? Model { get; set; }
        public string WorkingDirectory { get; set; } = string.Empty;
        public string? InitialAuthFingerprint { get; set; }
    }
}
