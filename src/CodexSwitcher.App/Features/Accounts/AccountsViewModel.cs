using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Environment;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Common.Logging;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Common.Time;
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Security.Totp;
using CodexSwitcher.Core.Security.Verification;
using CodexSwitcher.Core.Settings.Contracts;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Core.Threads.Contracts;
using CodexSwitcher.Core.Threads.Models;
using CodexSwitcher.Core.Transfer.Contracts;
using CodexSwitcher.Core.Transfer.Models;
using CodexSwitcher.Core.Transfer.Services;
using CodexSwitcher.Core.Usage.Contracts;
using CodexSwitcher.Core.Usage.Formatting;
using CodexSwitcher.Core.Usage.Models;
using CodexSwitcher.Core.Usage.Services;
using CodexSwitcher.Infra.Accounts.Storage;
using CodexSwitcher.Infra.Codex.Routing;
using CodexSwitcher.Infra.Codex.Runtime;
using CodexSwitcher.Infra.Codex.Threads;
using CodexSwitcher.Infra.Codex.Usage;
using CodexSwitcher.Infra.Common.Logging;
using CodexSwitcher.Infra.Common.Paths;
using CodexSwitcher.Infra.Common.Storage;
using CodexSwitcher.Infra.Common.Time;
using CodexSwitcher.Infra.Providers.Inspection;
using CodexSwitcher.Infra.Providers.Secrets;
using CodexSwitcher.Infra.Providers.Storage;
using CodexSwitcher.Infra.Scheduling;
using CodexSwitcher.Infra.Security.Totp;
using CodexSwitcher.Infra.Settings;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Routing.Services;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using System.Collections.ObjectModel;
using CodexSwitcher.App.Dialogs;
using CodexSwitcher.App.Localization;
using CodexSwitcher.App.Services;
using CodexSwitcher.App.Shell.State;
using CodexSwitcher.App.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace CodexSwitcher.App.Features.Accounts;

/// <summary>
/// Dedicated ViewModel orchestrating presentation, commands, filtering, and lifecycle for ChatGPT accounts.
/// Encapsulates account switching, profile reconciliation, TOTP coordination, and quota usage presentation.
/// </summary>
public sealed partial class AccountsViewModel : ObservableObject, IDisposable
{
    private static Strings Loc => Strings.Current;

    private readonly AccountRegistry _registry;
    private readonly AccountCredentialService _credentials;
    private readonly AccountTransferService _transfer;
    private readonly CodexAuthReconciler _authReconciler;
    private readonly SwitchService _switch;
    private readonly SettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly IClock _clock;
    private readonly IAccountDialogService _ui;
    private readonly TotpPresentationCoordinator _totp;
    private readonly AccountUsageCoordinator _usage;
    private readonly ICodexTargetSwitchService? _targetSwitchService;
    private readonly ICodexSignedOutService? _signedOutService;
    private readonly ICodexLaunchService? _launchService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppNotificationService _notifications;
    private readonly IAppBusyService _busy;
    private readonly IAccountNicknameMutationService? _nicknameMutationService;
    private readonly IAccountNicknameAuthorityService? _nicknameAuthority;

    private readonly ObservableCollection<AccountItemViewModel> _all = [];
    private ActiveTarget? _lastActiveTarget;
    private bool _lastIsRoutingActiveToApi;

    public ObservableCollection<AccountItemViewModel> Items { get; } = [];
    public ObservableCollection<AccountItemViewModel> AllItems => _all;

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial bool IsRefreshingUsage { get; set; }

    [ObservableProperty]
    public partial bool ShowEmptyState { get; set; }

    [ObservableProperty]
    public partial bool ShowAdoptPrompt { get; set; }

    [ObservableProperty]
    public partial bool HasDetectedActiveAccount { get; set; }

    [ObservableProperty]
    public partial string DetectedActiveAccountDetails { get; set; }

    public bool ShowNormalEmptyState => ShowEmptyState && !HasDetectedActiveAccount;
    public bool ShowDetectedAccountEmptyState => ShowEmptyState && HasDetectedActiveAccount;
    public int AccountCount => _all.Count;
    public bool CanReorderItems => string.IsNullOrWhiteSpace(SearchText);

    public ProfileMetadata? ActiveProfile => _registry.Profiles.FirstOrDefault(p => p.IsActive);
    public IReadOnlyList<ProfileMetadata> Profiles => _registry.Profiles;

    public event EventHandler? TargetStateChanged;
    public event EventHandler? OrderChanged;

    public AccountsViewModel(
        AccountRegistry registry,
        AccountCredentialService credentials,
        AccountTransferService transfer,
        CodexAuthReconciler authReconciler,
        SwitchService switchService,
        SettingsStore settingsStore,
        AppSettings settings,
        IClock clock,
        IAccountDialogService ui,
        TotpPresentationCoordinator totpCoordinator,
        AccountUsageCoordinator usageCoordinator,
        IAppNotificationService notifications,
        IAppBusyService busy,
        ICodexTargetSwitchService? targetSwitchService = null,
        ICodexLaunchService? launchService = null,
        IUiDispatcher? dispatcher = null,
        ICodexSignedOutService? signedOutService = null,
        IAccountNicknameMutationService? nicknameMutationService = null,
        IAccountNicknameAuthorityService? nicknameAuthority = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _transfer = transfer ?? throw new ArgumentNullException(nameof(transfer));
        _authReconciler = authReconciler ?? throw new ArgumentNullException(nameof(authReconciler));
        _switch = switchService ?? throw new ArgumentNullException(nameof(switchService));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _totp = totpCoordinator ?? throw new ArgumentNullException(nameof(totpCoordinator));
        _usage = usageCoordinator ?? throw new ArgumentNullException(nameof(usageCoordinator));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _busy = busy ?? throw new ArgumentNullException(nameof(busy));
        _targetSwitchService = targetSwitchService;
        _signedOutService = signedOutService;
        _nicknameMutationService = nicknameMutationService;
        _nicknameAuthority = nicknameAuthority;
        _launchService = launchService;
        _dispatcher = dispatcher ?? ImmediateUiDispatcher.Instance;

        _usage.RefreshingStateChanged += r => IsRefreshingUsage = r;
        if (_launchService is not null)
        {
            _launchService.SessionsChanged += OnLaunchSessionsChanged;
        }

        SearchText = string.Empty;
        DetectedActiveAccountDetails = string.Empty;
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(CanReorderItems));
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        await RunBusy(Loc.BusyLoading, () =>
        {
            _authReconciler.Load(auditOrphans: false);
            return Task.CompletedTask;
        });

        if (_nicknameAuthority is not null)
        {
            await _nicknameAuthority.InitializeAsync();
            await ResolveNicknameAuthorityConflictsAsync();
            if (_nicknameAuthority.IsAuthorityPotentiallyActive && !_nicknameAuthority.IsAuthorityActive &&
                _nicknameAuthority.GetPendingConflicts().Count == 0)
            {
                ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameAuthorityUnavailableMsg, InfoBarSeverity.Warning);
            }
        }

        // Cache-first startup: restore cached usage immediately without network delay
        await _usage.LoadCacheAsync(Loc.Pt);

        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        StartupTracer.Instance.RecordMilestone("T13:CachedCardsVisible");
    }

    private int _postInteractiveInitializationStarted;

    public void StartPostInteractiveInitialization()
    {
        if (Interlocked.Exchange(ref _postInteractiveInitializationStarted, 1) != 0)
        {
            return;
        }

        _usage.StartTimers(() => _registry.Profiles);

        if (_registry.Profiles.Count > 0)
        {
            StartupTracer.Instance.RecordMilestone("T14:BackgroundInitScheduled");
            _ = RunPostInteractiveRefreshAsync();
        }
    }

    private async Task RunPostInteractiveRefreshAsync()
    {
        try
        {
            await Task.Run(_credentials.AuditOrphanVaultBlobs).ConfigureAwait(false);
            await _usage.TriggerBackgroundRefreshForProfiles(_registry.Profiles).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // App shutdown owns cancellation; a later launch can retry the refresh.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[StartupRefresh] Background initialization failed: {ex.GetType().Name}");
        }
        finally
        {
            StartupTracer.Instance.RecordMilestone("T15:BackgroundInitFinished");
            StartupTracer.Instance.FlushToFile();
        }
    }

    public void Rebuild(ActiveTarget? activeTarget, bool isRoutingActiveToApi)
    {
        _lastActiveTarget = activeTarget;
        _lastIsRoutingActiveToApi = isRoutingActiveToApi;

        var now = _clock.UtcNow;

        var existingMap = _all.ToDictionary(a => a.Id);
        var targetItems = new List<AccountItemViewModel>();
        var ordered = _registry.Profiles
            .OrderBy(p => p.SortOrder)
            .ThenByDescending(p => p.CreatedAt);
        foreach (var p in ordered)
        {
            bool isCompact = _settings.CollapsedProfileIds.Contains(p.Id);
            bool isRoutingActive = !isRoutingActiveToApi && p.IsActive;

            if (existingMap.TryGetValue(p.Id, out var existing))
            {
                existing.UpdateState(p, isRoutingActive, now, _settings);
                existing.IsManagedLaunchInUse = _launchService?.IsChatGptProfileInUseOutsideMainDesktop(p.Id) == true;
                existing.HasTotpConfigured = _totp.HasCredential(p.Id);
                existing.IsCompact = isCompact;
                targetItems.Add(existing);
            }
            else
            {
                var usageVm = _usage.GetOrCreateUsageVm(p.Id);
                var item = new AccountItemViewModel(p, now, _settings, usageVm, isCompact, isRoutingActive);
                item.IsManagedLaunchInUse = _launchService?.IsChatGptProfileInUseOutsideMainDesktop(p.Id) == true;
                item.HasTotpConfigured = _totp.HasCredential(p.Id);
                targetItems.Add(item);
            }
        }

        SyncCollection(_all, targetItems);

        ShowEmptyState = _all.Count == 0;
        UpdateDetectedAccountState();
        ApplyFilter();

        OnPropertyChanged(nameof(AccountCount));
        OnPropertyChanged(nameof(ShowNormalEmptyState));
        OnPropertyChanged(nameof(ShowDetectedAccountEmptyState));
        _totp.EnsureTotpPresentationTimer(_all);
    }

    private void UpdateDetectedAccountState()
    {
        var (detected, email, plan) = _authReconciler.GetUnmanagedActiveAccountInfo();
        HasDetectedActiveAccount = detected;
        if (detected)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(email)) parts.Add(email);
            if (!string.IsNullOrWhiteSpace(plan)) parts.Add(plan);
            DetectedActiveAccountDetails = parts.Count > 0 ? string.Join(" · ", parts) : string.Empty;
        }
        else
        {
            DetectedActiveAccountDetails = string.Empty;
        }

        ShowAdoptPrompt = detected && !ShowEmptyState;
        OnPropertyChanged(nameof(ShowNormalEmptyState));
        OnPropertyChanged(nameof(ShowDetectedAccountEmptyState));
    }

    private void ApplyFilter()
    {
        var query = SearchText?.Trim();
        IEnumerable<AccountItemViewModel> items = _all;
        if (!string.IsNullOrEmpty(query))
        {
            items = _all.Where(a =>
                a.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                a.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        SyncCollection(Items, items.ToList());
    }

    private static void SyncCollection(ObservableCollection<AccountItemViewModel> collection, List<AccountItemViewModel> target)
    {
        if (collection.SequenceEqual(target))
        {
            return;
        }

        for (int i = collection.Count - 1; i >= 0; i--)
        {
            if (!target.Contains(collection[i]))
            {
                collection.RemoveAt(i);
            }
        }

        for (int i = 0; i < target.Count; i++)
        {
            var item = target[i];
            var currentIndex = collection.IndexOf(item);
            if (currentIndex < 0)
            {
                collection.Insert(i, item);
            }
            else if (currentIndex != i)
            {
                collection.Move(currentIndex, i);
            }
        }
    }

    public void SetForegroundActive(bool active)
    {
        _usage.SetForegroundActive(active, _registry.Profiles);
    }

    public void HideAllRevealedTotp()
    {
        _totp.HideAll(_all);
    }

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        await _usage.RefreshAllAsync(_registry.Profiles);
    }

    [RelayCommand]
    private async Task RefreshAccountAsync(AccountItemViewModel? item)
    {
        if (item is null) return;
        await _usage.RefreshAccountAsync(item.Profile);
    }

    [RelayCommand]
    private async Task SwitchAsync(AccountItemViewModel? item)
    {
        if (item is null) return;
        if (_launchService?.IsChatGptProfileInUseOutsideMainDesktop(item.Id) == true)
        {
            ShowInfo(Loc.ErrorTitle,
                Loc.GlobalSwitchSeparateAccountInUse,
                InfoBarSeverity.Warning);
            return;
        }
        if (!item.CanSwitch) return;

        _authReconciler.Reconcile();
        var from = _registry.Profiles.FirstOrDefault(p => p.IsActive);
        var restartManaged = _targetSwitchService is not null &&
            _launchService?.ReadMainDesktopState() == MainCodexDesktopState.Managed;
        SwitchPlan plan;
        try
        {
            plan = _switch.BuildPlan(from, item.Profile, _settings.CloseReopenMode) with { WillRestartManagedMain = restartManaged };
        }
        catch (InvalidOperationException exception)
        {
            ShowInfo(Loc.ErrorTitle, exception.Message, InfoBarSeverity.Warning);
            return;
        }

        var needsConfirmation = restartManaged || _settings.AlwaysConfirmSwitch || _settings.CloseReopenMode == CloseReopenMode.Automatic;
        if (needsConfirmation && !await _ui.ConfirmSwitchAsync(plan)) return;

        var options = SwitchExecutionOptions.From(_settings) with
        {
            PrimaryRestartConfirmed = needsConfirmation && plan.DesktopToClose.Count > 0,
            ManagedRestartConfirmed = needsConfirmation && restartManaged,
        };
        SwitchResult? result = null;
        await RunBusy(Loc.BusySwitching(item.DisplayName), async () =>
        {
            if (_targetSwitchService is not null)
            {
                var targetRes = await _targetSwitchService.SwitchToChatGptAsync(
                    item.Id,
                    _registry.Profiles.ToList(),
                    options);
                var outcome = targetRes.Outcome switch
                {
                    TargetSwitchOutcome.Success => SwitchOutcome.Success,
                    TargetSwitchOutcome.SuccessWithReopenWarning => SwitchOutcome.SuccessWithReopenWarning,
                    TargetSwitchOutcome.RolledBack => SwitchOutcome.RolledBack,
                    TargetSwitchOutcome.AbortedProcessRemnant => SwitchOutcome.AbortedProcessRemnant,
                    _ => SwitchOutcome.Failed,
                };
                result = new SwitchResult(outcome, targetRes.Message, targetRes.Error, targetRes.ClosedProcesses, targetRes.ReopenFailures);
            }
            else
            {
                result = await Task.Run(() => _switch.SwitchAsync(
                    item.Id, options));
            }
        });

        if (TargetStateChanged != null)
        {
            TargetStateChanged.Invoke(this, EventArgs.Empty);
        }
        else
        {
            Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        }

        if (result is not null)
            ShowSwitchResult(result, item.DisplayName);
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        byte[]? authJson = null;
        await RunBusy(Loc.BusyWaitingLogin, async () =>
        {
            authJson = await _ui.RunEphemeralLoginAsync();
        });

        if (authJson is null)
        {
            ShowInfo(Loc.LoginCanceledTitle, Loc.LoginCanceledMsg, InfoBarSeverity.Informational);
            return;
        }

        var profile = _credentials.AddFromAuthJson(authJson, null);
        (string Title, string Message, InfoBarSeverity Severity)? nicknameWarning = null;
        var nick = await _ui.PromptTextAsync(Loc.NicknameTitle, Loc.NicknamePrompt,
            profile.DetectedDisplayName ?? string.Empty, Loc.Save);
        if (!string.IsNullOrWhiteSpace(nick) && _nicknameAuthority?.IsAuthorityPotentiallyActive == true)
        {
            var result = await _nicknameAuthority.RenameAsync(profile.Id, nick);
            nicknameWarning = result.Outcome switch
            {
                AccountNicknameMutationOutcome.Conflict => (Loc.NicknameConflictTitle, Loc.NicknameConflictMsg, InfoBarSeverity.Warning),
                AccountNicknameMutationOutcome.FailedDiverged => (Loc.NicknameUpdateFailedTitle, Loc.NicknameAuthorityUnavailableMsg, InfoBarSeverity.Warning),
                AccountNicknameMutationOutcome.ProvenNotApplied => (Loc.NicknameUpdateFailedTitle, Loc.NicknameNotAppliedMsg, InfoBarSeverity.Warning),
                AccountNicknameMutationOutcome.DaemonAppliedCachePending => (Loc.NicknameUpdateFailedTitle, Loc.NicknameCacheRepairPendingMsg, InfoBarSeverity.Warning),
                AccountNicknameMutationOutcome.OutcomeUnknown => (Loc.NicknameUpdateFailedTitle, Loc.NicknameOutcomeUnknownMsg, InfoBarSeverity.Warning),
                _ => null
            };
        }
        else if (!string.IsNullOrWhiteSpace(nick))
            _registry.Rename(profile.Id, nick);
        else if (_nicknameAuthority?.IsAuthorityActive == true)
            await _nicknameAuthority.SynchronizeActiveSourceAsync();

        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        var savedProfile = _registry.Find(profile.Id) ?? profile;
        ShowInfo(Loc.AddedTitle, Loc.AddedMsg(savedProfile.DisplayName), InfoBarSeverity.Success);
        if (nicknameWarning is { } warning)
            ShowInfo(warning.Title, warning.Message, warning.Severity);
        _ = _usage.TriggerBackgroundRefreshForProfiles([savedProfile]);
    }

    [RelayCommand]
    private async Task AdoptActiveAsync()
    {
        ProfileMetadata? adopted = null;
        await RunBusy(Loc.BusyImporting, () =>
        {
            adopted = _authReconciler.AdoptActiveAccount();
            return Task.CompletedTask;
        });
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        if (adopted is not null)
        {
            ShowInfo(Loc.ImportedTitle, Loc.ImportedMsg(adopted.DisplayName), InfoBarSeverity.Success);
            _ = _usage.TriggerBackgroundRefreshForProfiles([adopted]);
        }
    }

    [RelayCommand]
    private async Task DetectAccountAsync()
    {
        ReconciliationResult? result = null;
        ProfileMetadata? adopted = null;
        await RunBusy(Loc.BusyDetecting, () =>
        {
            result = _authReconciler.Load();
            if (result is { Match: ActiveMatch.None, ActiveFingerprint: not null })
                adopted = _authReconciler.AdoptActiveAccount();
            return Task.CompletedTask;
        });
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);

        if (result is null) return;

        if (adopted is not null)
        {
            ShowInfo(Loc.ImportedTitle, Loc.ImportedMsg(adopted.DisplayName), InfoBarSeverity.Success);
            _ = _usage.TriggerBackgroundRefreshForProfiles([adopted]);
        }
        else if (result.ActiveFingerprint is null)
            ShowInfo(Loc.DetectNoneTitle, Loc.DetectNoneMsg, InfoBarSeverity.Informational);
        else
        {
            var active = _registry.Profiles.FirstOrDefault(p => p.IsActive);
            ShowInfo(Loc.DetectKnownTitle,
                Loc.DetectKnownMsg(active?.DisplayName ?? Loc.CodexAccount), InfoBarSeverity.Informational);
        }
    }

    [RelayCommand]
    private async Task OpenCodexSignInAsync()
    {
        if (_signedOutService is null)
        {
            ShowInfo(Loc.OpenCodexSignInConfirmTitle, "The signed-out Codex workflow is unavailable.", InfoBarSeverity.Warning);
            return;
        }

        var confirmed = await _ui.ConfirmAsync(
            Loc.OpenCodexSignInConfirmTitle,
            Loc.OpenCodexSignInConfirmMessage,
            Loc.OpenCodexSignInConfirmButton,
            destructive: true);
        if (!confirmed)
        {
            return;
        }

        SignedOutOpenAiResult? result = null;
        await RunBusy(Loc.OpenCodexSignIn, async () =>
        {
            result = await _signedOutService.OpenSignInAsync();
        });

        if (result is null)
        {
            return;
        }

        ShowInfo(
            Loc.OpenCodexSignIn,
            result.Message,
            result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        if (result.Succeeded)
        {
            _lastActiveTarget = null;
            _lastIsRoutingActiveToApi = false;
            if (TargetStateChanged is not null)
            {
                TargetStateChanged.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Rebuild(null, isRoutingActiveToApi: false);
            }
        }
    }

    [RelayCommand]
    private async Task ImportAccountsAsync()
    {
        var document = await _ui.PickImportFileAsync();
        if (document is null) return;

        var prevProfiles = _registry.Profiles.ToList();
        var count = 0;
        var failedNicknames = 0;
        await RunBusy(Loc.BusyImporting, async () =>
        {
            if (_nicknameAuthority?.IsAuthorityPotentiallyActive == true)
            {
                var result = await _nicknameAuthority.ImportAsync(document);
                count = result.ImportedAccounts;
                failedNicknames = result.FailedNicknames;
            }
            else
            {
                count = _transfer.Import(document);
            }
        });
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        if (count > 0)
        {
            ShowInfo(Loc.ImportedTitle, Loc.ImportedAccountsMsg(count), InfoBarSeverity.Success);
            if (failedNicknames > 0)
                ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameAuthorityUnavailableMsg, InfoBarSeverity.Warning);
            var newProfiles = _registry.Profiles.Where(p => !prevProfiles.Any(prev => prev.Id == p.Id)).ToList();
            if (newProfiles.Count > 0)
            {
                _ = _usage.TriggerBackgroundRefreshForProfiles(newProfiles);
            }
        }
    }

    [RelayCommand]
    private async Task ExportAllAsync()
    {
        if (_all.Count == 0) return;
        if (!await _ui.ConfirmAsync(Loc.ExportTitle, Loc.ExportWarning, Loc.Export, destructive: false)) return;

        var saved = false;
        await RunBusy(Loc.BusyExporting, async () =>
        {
            try
            {
                var document = _nicknameAuthority is null
                    ? _transfer.ExportAll()
                    : await _nicknameAuthority.ExportAllAsync();
                saved = await _ui.SaveExportFileAsync("codex-switcher-accounts.codexswitcher", document);
            }
            catch (Exception)
            {
                ShowInfo(Loc.ExportTitle, Loc.NicknameExportUnavailableMsg, InfoBarSeverity.Warning);
            }
        });
        if (saved) ShowInfo(Loc.ExportedTitle, Loc.ExportedAllMsg(_all.Count), InfoBarSeverity.Success);
    }

    [RelayCommand]
    private async Task ExportOneAsync(AccountItemViewModel? item)
    {
        if (item is null) return;
        if (!await _ui.ConfirmAsync(Loc.ExportTitle, Loc.ExportOneWarning(item.DisplayName), Loc.Export, destructive: false)) return;

        var saved = false;
        await RunBusy(Loc.BusyExporting, async () =>
        {
            try
            {
                var document = _nicknameAuthority is null
                    ? _transfer.ExportOne(item.Id)
                    : await _nicknameAuthority.ExportOneAsync(item.Id);
                saved = await _ui.SaveExportFileAsync("codex-switcher-account.codexswitcher", document);
            }
            catch (Exception)
            {
                ShowInfo(Loc.ExportTitle, Loc.NicknameExportUnavailableMsg, InfoBarSeverity.Warning);
            }
        });
        if (saved) ShowInfo(Loc.ExportedTitle, Loc.ExportedOneMsg(item.DisplayName), InfoBarSeverity.Success);
    }

    [RelayCommand]
    private async Task RenameAsync(AccountItemViewModel? item)
    {
        if (item is null) return;
        var nick = await _ui.PromptTextAsync(Loc.RenameTitle, Loc.RenamePrompt, item.DisplayName, Loc.Save);
        if (nick is null) return;
        if (_nicknameAuthority?.IsAuthorityPotentiallyActive == true)
        {
            var result = await _nicknameAuthority.RenameAsync(item.Id, nick);
            switch (result.Outcome)
            {
                case AccountNicknameMutationOutcome.Conflict:
                    ShowInfo(Loc.NicknameConflictTitle, Loc.NicknameConflictMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.FailedDiverged:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameAuthorityUnavailableMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.ProvenNotApplied:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameNotAppliedMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.DaemonAppliedCachePending:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameCacheRepairPendingMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.OutcomeUnknown:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameOutcomeUnknownMsg, InfoBarSeverity.Warning);
                    break;
            }
        }
        else if (_nicknameMutationService is null)
        {
            _registry.Rename(item.Id, nick);
        }
        else
        {
            var result = await _nicknameMutationService.RenameAsync(item.Id, nick);
            switch (result.Outcome)
            {
                case AccountNicknameMutationOutcome.Conflict:
                    ShowInfo(Loc.NicknameConflictTitle, Loc.NicknameConflictMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.FailedCompensated:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameUpdateCompensatedMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.FailedDiverged:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameUpdateDivergedMsg, InfoBarSeverity.Error);
                    break;
                case AccountNicknameMutationOutcome.ProvenNotApplied:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameNotAppliedMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.DaemonAppliedCachePending:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameCacheRepairPendingMsg, InfoBarSeverity.Warning);
                    break;
                case AccountNicknameMutationOutcome.OutcomeUnknown:
                    ShowInfo(Loc.NicknameUpdateFailedTitle, Loc.NicknameOutcomeUnknownMsg, InfoBarSeverity.Warning);
                    break;
            }
        }
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
    }

    private async Task ResolveNicknameAuthorityConflictsAsync()
    {
        if (_nicknameAuthority is null)
            return;

        for (var attempt = 0; attempt < 32; attempt++)
        {
            var conflicts = _nicknameAuthority.GetPendingConflicts();
            if (conflicts.Count == 0)
                return;
            var conflict = conflicts[0];

            var profile = _registry.Find(conflict.AccountId);
            var accountName = profile?.DisplayName ?? Loc.CodexAccount;
            var selected = await _ui.PromptTextAsync(
                Loc.NicknameConflictTitle,
                Loc.NicknameMigrationConflictPrompt(conflict.LocalNickname, conflict.DaemonNickname),
                conflict.LocalNickname ?? string.Empty,
                Loc.Save);
            if (selected is null)
                return;

            var result = await _nicknameAuthority.ResolveMigrationConflictAsync(conflict.AccountId, selected);
            if (result.Outcome is AccountNicknameMutationOutcome.Conflict or AccountNicknameMutationOutcome.FailedDiverged)
            {
                ShowInfo(Loc.NicknameConflictTitle, Loc.NicknameConflictMsg, InfoBarSeverity.Warning);
                return;
            }
            ShowInfo(Loc.NicknameConflictTitle, Loc.NicknameMigrationConflictResolved(accountName), InfoBarSeverity.Informational);
        }
    }

    [RelayCommand]
    private async Task EditSubscriptionTrackingAsync(AccountItemViewModel? item)
    {
        if (item is null) return;
        var updated = await _ui.PromptSubscriptionTrackingAsync(item.DisplayName, item.Profile.SubscriptionTracking, item.Profile.DetectedSubscription);
        if (ReferenceEquals(updated, item.Profile.SubscriptionTracking))
            return;

        _registry.UpdateSubscriptionTracking(item.Id, updated);
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
    }

    [RelayCommand]
    private async Task RemoveAsync(AccountItemViewModel? item)
    {
        if (item is null) return;
        var ok = await _ui.ConfirmAsync(Loc.RemoveTitle, Loc.RemoveConfirm(item.DisplayName),
            Loc.Remove, destructive: true);
        if (!ok) return;

        _usage.Invalidate(item.Id);
        _credentials.Remove(item.Id);
        if (_settings.CollapsedProfileIds.Remove(item.Id))
        {
            _settingsStore.Save(_settings);
        }
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        ShowInfo(Loc.RemovedTitle, Loc.RemovedMsg(item.DisplayName), InfoBarSeverity.Informational);
    }

    [RelayCommand]
    private void ToggleAccountCollapse(AccountItemViewModel? item)
    {
        if (item is null) return;
        _totp.ResetOnCollapse(item, _all);
        item.IsCompact = !item.IsCompact;
        if (item.IsCompact)
            _settings.CollapsedProfileIds.Add(item.Id);
        else
            _settings.CollapsedProfileIds.Remove(item.Id);

        _settingsStore.Save(_settings);
    }

    public void SetMultiplexerAvailability(AccountItemViewModel item, bool enabled)
    {
        try
        {
            if (_registry.SetMultiplexerEnabled(item.Id, enabled)) item.MultiplexerEnabled = enabled;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowInfo(Loc.ErrorTitle, exception.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task ReauthenticateAsync(AccountItemViewModel? item)
    {
        if (item is null) return;

        byte[]? authJson = null;
        await RunBusy(Loc.BusyWaitingLogin, async () =>
        {
            authJson = await _ui.RunEphemeralLoginAsync();
        });

        if (authJson is null)
        {
            ShowInfo(Loc.LoginCanceledTitle, Loc.LoginCanceledMsg, InfoBarSeverity.Informational);
            return;
        }

        try
        {
            var updated = _authReconciler.Reauthenticate(item.Id, authJson);
            _usage.Invalidate(item.Id);
            Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
            ShowInfo(Loc.AddedTitle, Loc.ReauthenticatedMsg(updated.DisplayName), InfoBarSeverity.Success);
            _ = _usage.TriggerBackgroundRefreshForProfiles([updated]);
        }
        catch (Exception ex)
        {
            ShowInfo(Loc.ErrorTitle, ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private void Reorder(IReadOnlyList<Guid>? orderedIds)
    {
        if (orderedIds is null || orderedIds.Count == 0) return;
        if (!CanReorderItems) return;
        _registry.Reorder(orderedIds);
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        OrderChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void MoveUp(AccountItemViewModel? item) => MoveAccount(item, -1);

    [RelayCommand]
    private void MoveDown(AccountItemViewModel? item) => MoveAccount(item, 1);

    private void MoveAccount(AccountItemViewModel? item, int offset)
    {
        if (item is null || !CanReorderItems)
        {
            return;
        }

        var orderedIds = Items.Select(account => account.Id).ToList();
        var currentIndex = orderedIds.IndexOf(item.Id);
        var targetIndex = currentIndex + offset;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= orderedIds.Count)
        {
            return;
        }

        (orderedIds[currentIndex], orderedIds[targetIndex]) = (orderedIds[targetIndex], orderedIds[currentIndex]);
        _registry.Reorder(orderedIds);
        Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi);
        OrderChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task RevealTotpAsync(AccountItemViewModel? item)
    {
        await _totp.RevealTotpAsync(item, _all);
    }

    [RelayCommand]
    private void HideTotp(AccountItemViewModel? item)
    {
        _totp.HideTotp(item, _all);
    }

    [RelayCommand]
    private void CopyTotpCode(AccountItemViewModel? item)
    {
        _totp.CopyTotpCode(item);
    }

    [RelayCommand]
    private async Task AddOrManageTotpAsync(AccountItemViewModel? item)
    {
        await _totp.AddOrManageTotpAsync(item, _all);
    }

    public void Cleanup()
    {
        _usage.Dispose();
        _totp.Dispose();
    }

    public void Dispose()
    {
        if (_launchService is not null)
        {
            _launchService.SessionsChanged -= OnLaunchSessionsChanged;
        }
        Cleanup();
    }

    private void OnLaunchSessionsChanged(object? sender, EventArgs e)
    {
        _dispatcher.Enqueue(() => Rebuild(_lastActiveTarget, _lastIsRoutingActiveToApi));
    }

    private void ShowSwitchResult(SwitchResult result, string toName)
    {
        var (title, message, severity) = result.Outcome switch
        {
            SwitchOutcome.Success => (Loc.SwitchedTitle, Loc.SwitchedMsg(toName), InfoBarSeverity.Success),
            SwitchOutcome.SuccessWithReopenWarning => (Loc.SwitchReopenWarnTitle, Loc.SwitchReopenWarnMsg, InfoBarSeverity.Warning),
            SwitchOutcome.RolledBack => (Loc.SwitchRolledBackTitle, Loc.SwitchRolledBackMsg, InfoBarSeverity.Warning),
            SwitchOutcome.AbortedProcessRemnant => (Loc.SwitchAbortedTitle, Loc.SwitchAbortedMsg, InfoBarSeverity.Warning),
            _ => (Loc.SwitchFailedTitle, Loc.SwitchFailedMsg, InfoBarSeverity.Error),
        };
        if (result.Outcome != SwitchOutcome.Success && !string.IsNullOrWhiteSpace(result.Message))
            message = result.Message;
        ShowInfo(title, message, severity);
    }

    private void ShowInfo(string title, string message, InfoBarSeverity severity)
    {
        _notifications.Show(title, message, severity);
    }

    private async Task RunBusy(string text, Func<Task> action)
    {
        try
        {
            await _busy.RunAsync(text, action);
        }
        catch (Exception ex)
        {
            ShowInfo(Loc.ErrorTitle, ex.Message, InfoBarSeverity.Error);
        }
    }
}
