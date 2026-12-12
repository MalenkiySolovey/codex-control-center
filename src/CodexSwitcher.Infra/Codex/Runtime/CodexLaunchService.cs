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
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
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
    private readonly object _sync = new();
    private readonly SemaphoreSlim _mainDesktopActivation = new(1, 1);
    private readonly object _warningSync = new();
    private readonly Dictionary<Guid, SessionState> _sessions = [];
    private readonly HashSet<Guid> _launchingProfileIds = [];
    private readonly HashSet<Guid> _launchingChatGptProfileIds = [];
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
        ApiUsageObservationCollector? usageCollector = null)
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

    public bool IsChatGptProfileInUse(Guid profileId)
    {
        lock (_sync)
        {
            return _launchingChatGptProfileIds.Contains(profileId) ||
                _sessions.Values.Any(session =>
                    (!session.Manifest.UseMultipleProviders && session.Manifest.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                    session.Manifest.CredentialProfileId == profileId) ||
                    session.Backend?.Multiplexer?.ReadAdmission().Profiles.GetValueOrDefault(profileId,
                        CodexMultiplexerAvailability.Disabled) is CodexMultiplexerAvailability.Enabled or CodexMultiplexerAvailability.Draining);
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

            if (!profile.UseMultipleProviders && profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount &&
                IsChatGptProfileInUse(profile.CredentialProfileId))
            {
                throw new InvalidOperationException("This ChatGPT account already has a managed Codex session running or launching.");
            }

            _launchingProfileIds.Add(profile.Id);
            if (!profile.UseMultipleProviders && profile.TargetKind == CodexLaunchTargetKind.ChatGptAccount)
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
            SessionState? existing;
            lock (_sync)
            {
                existing = _sessions.Values.FirstOrDefault(session =>
                    session.Manifest.UseMultipleProviders && session.Manifest.DesktopUserDataDirectory is not null);
            }

            if (existing is not null)
            {
                if (!existing.MainDesktopReady)
                {
                    throw new InvalidOperationException(
                        "A previous main Codex session is still recorded. Resolve it before opening the managed main window.");
                }
                ActivateDesktopWindow(existing.Process);
                return existing.Presentation;
            }

            var profiles = (_settings.CodexLaunchProfiles ?? [])
                .Where(profile => profile.UseMainDesktop)
                .ToArray();
            if (profiles.Length == 0)
            {
                throw new InvalidOperationException(
                    "Configure one Desktop launch profile as the main Codex window before using the Codex shortcut.");
            }

            if (profiles.Length > 1)
            {
                throw new InvalidOperationException(
                    "Only one Desktop launch profile may be configured as the main Codex window.");
            }

            var session = await LaunchAsync(profiles[0], cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                existing = _sessions.Values.FirstOrDefault(item => item.Manifest.SessionId == session.Id);
            }

            if (existing is not null)
            {
                ActivateDesktopWindow(existing.Process);
            }

            return session;
        }
        finally
        {
            _mainDesktopActivation.Release();
        }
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
        if (profile.UseManagedWorkspace && !CodexManagedDesktopBackend.Supports(desktopInstallation))
        {
            throw new InvalidOperationException("The managed workspace requires a supported Codex Desktop build.");
        }

        var executable = desktopInstallation?.ExecutablePath ?? ResolveExecutable();
        var arguments = CodexProcessLauncher.ParseProfileArguments(profile.Arguments);
        CodexProfileConfiguration.ValidateLaunchArguments(arguments);
        var workingDirectory = CodexProcessLauncher.ResolveWorkingDirectory(profile.WorkingDirectory);
        var home = GetHomePath(_paths.LaunchHomesDir, profile);
        var mainHome = profile.UseMainDesktop
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : null;
        string? mainDesktopData = null;
        string? mainDesktopStartupPath = null;
        if (profile.UseMainDesktop)
            (mainDesktopData, mainDesktopStartupPath) = ResolveMainDesktopData(desktopInstallation!);
        using var mainDesktopLease = mainDesktopData is null ? null : MainCodexDesktopLease.Acquire(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        CodexProfileFiles.ValidateLocalPath(GetManifestPath(home));
        CodexProfileFiles.ValidateLocalPath(CodexRuntimeAuthFile.GetPath(home));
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
        CodexManagedDesktopBackend? backend = null;
        var retainBackendAfterFailure = false;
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

                    modelOverrides = inventoryItem.UserOverrides ?? provider.ModelOverrides;
                }
                else
                {
                    if (!string.Equals(provider.GetEffectiveSelectedModel(), model, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("The exact API model cannot be validated because this provider has no inventory. Select its current model or refresh its inventory first.");
                    }

                    modelOverrides = provider.ModelOverrides;
                }

                catalogPath = _catalogService.EnsureProfileModelCatalog(provider, toolPolicy: toolPolicy);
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

            var connection = _paths.GetCodexProfileFiles(profile.CredentialProfileId,
                api: profile.TargetKind == CodexLaunchTargetKind.ApiProvider);
            var revision = profile.UseMultipleProviders ? default :
                WriteHomeConfiguration(connection, provider, model, modelOverrides, catalogPath, toolPolicy, home,
                    sharedSqliteHome, credentialCommand, credentialOwnerId ?? profile.CredentialProfileId,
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
                    EnsureMainDesktopProfileAvailable(mainDesktopData);
                }
                startedProcess = CodexProcessLauncher.Start(new CodexProcessLaunchOptions(
                    executable, arguments, workingDirectory, mainHome ?? home, sharedSqliteHome,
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
            var state = new SessionState(startedProcess, home, manifest, presentation, profileLock);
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
                    lock (_sync)
                    {
                        retainedState.MainDesktopLease ??= mainDesktopLease?.TransferToSession();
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

        // The Exited observer also completes the session and disposes this Process.
        await state.CompletionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.IsCompleted) return;
            await CodexProcessLifecycle.StopAsync(state.Process, state.Presentation.RuntimeKind, sessionId,
                DesktopExitSupervisor, state.Manifest.DesktopExitSupervisor, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.CompletionGate.Release();
        }
        await CompleteSessionAsync(state).ConfigureAwait(false);
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        Guid[] sessionIds;
        lock (_sync)
        {
            sessionIds = _sessions.Values.Where(state => !state.Recovered)
                .Select(state => state.Manifest.SessionId).ToArray();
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
                CodexProfileFiles.ValidateLocalPath(manifestPath);
                CodexProfileFiles.ValidateLocalPath(CodexRuntimeAuthFile.GetPath(home));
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
                    var state = new SessionState(process, home, manifest, ToSession(manifest, home), profileLock)
                    {
                        Recovered = true,
                    };
                    lock (_sync)
                    {
                        _sessions[manifest.SessionId] = state;
                    }

                    using (_processRegistry.AcquireProcessLifecycleLease())
                    {
                        // Keep the process identifiable for recovery, but do not inherit permission to stop it at exit.
                        _processRegistry.RegisterOwnedProcess(process, allowForceTerminationOnShutdown: false);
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
            var keepRecoveryData = false;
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
            }

            state.ProfileLock?.Dispose();
            state.ProfileLock = null;
            _processRegistry.UnregisterOwnedProcess(state.Manifest.ProcessId);
            lock (_sync)
            {
                _sessions.Remove(state.Manifest.SessionId);
            }
            state.MainDesktopLease?.Dispose();
            state.MainDesktopLease = null;

            state.IsCompleted = true;
            state.Process.Dispose();
            PublishSessionsChanged();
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
        CodexProfileFiles connection, ApiProviderProfile? provider, string? model, CodexModelOverrides? modelOverrides,
        string? catalogPath, EffectiveToolPolicy? toolPolicy, string home, string? sharedSqliteHome,
        CodexCredentialCommand? credentialCommand, Guid owner, string authorization, string executable, Version? desktopVersion)
    {
        var route = provider is null ? null : BuildProfileRoute(provider, toolPolicy, credentialCommand);
        if (provider is not null && ApiProviderLegacyModelDefaults.CanImport(provider))
        {
            ImportLegacyModelDefaults(connection, provider);
            modelOverrides = null;
        }
        var trusted = new CodexIsolatedConfig(model, route, modelOverrides, catalogPath, sharedSqliteHome)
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
            var inventory = provider.ModelInventory?.Models.FirstOrDefault(item => item.Slug == selected);
            var catalog = _catalogService.FindPublishedProfileModelCatalog(provider, policy, catalogRuntime)
                ?? throw new InvalidDataException("The model catalog has no published revision for this connection.");
            trusted = startup with
            {
                Model = selected,
                Provider = route,
                ModelOverrides = ApiProviderLegacyModelDefaults.CanImport(provider) ? null : inventory?.UserOverrides ?? provider.ModelOverrides,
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

    private static string ProfileCredentialRevision(string authorization) =>
        CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(authorization));

    private static CodexIsolatedProviderRoute BuildProfileRoute(ApiProviderProfile provider, EffectiveToolPolicy? toolPolicy,
        CodexCredentialCommand? command)
    {
        var transport = provider.TransportOverrides;
        return new(provider.StableCodexProviderId, provider.DisplayName, provider.BaseUrl, provider.WireApi, string.Empty,
            toolPolicy?.AllowHostedWebSearch, toolPolicy?.AllowStandaloneWebSearch == true,
            transport?.RequestMaxRetries, transport?.StreamMaxRetries, transport?.StreamIdleTimeoutMs,
            transport?.WebSocketConnectTimeoutMs, transport?.SupportsWebSockets, transport?.SupportsStandaloneWebSearch,
            transport?.QueryParams, transport?.HttpHeaders, transport?.EnvHttpHeaders)
        {
            CredentialCommand = command,
        };
    }

    private static string ProfileRouteRevision(CodexIsolatedProviderRoute? route) =>
        CodexProfileRevisionStore.Hash(JsonSerializer.SerializeToUtf8Bytes(route is null ? null : route with { Name = string.Empty }));

    private void OnProfileRevisionChanged(object? sender, EventArgs args) => PublishSessionsChanged();

    private static (string DataPath, string StartupPath) ResolveMainDesktopData(CodexDesktopInstallation installation)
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
        if (!File.Exists(Path.Combine(path, "Local State")))
            throw new DirectoryNotFoundException("The main Codex Desktop profile was not found.");
        // Windows redirects the regular Chromium startup path into the package's LocalCache.
        EnsureMainDesktopProfileAvailable(path);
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

        if (profile.UseManagedWorkspace && (profile.RuntimeKind != CodexLaunchRuntimeKind.Desktop || profile.ShareChatsWithMainCodex))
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
        public bool MainDesktopReady { get; set; }
        public IDisposable? ProfileLock { get; set; } = profileLock;
        public FileStream? MainDesktopLease { get; set; }
        public SemaphoreSlim CompletionGate { get; } = new(1, 1);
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
