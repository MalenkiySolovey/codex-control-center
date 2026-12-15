using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Environment;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Common.Logging;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Common.Time;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Security.Totp;
using CodexSwitcher.Core.Security.Verification;
using CodexSwitcher.Core.Settings.Contracts;
using CodexSwitcher.Core.Settings.Models;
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
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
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

namespace CodexSwitcher.App.Features.Providers;

/// <summary>
/// Dedicated ViewModel orchestrating presentation, commands, and workflows for API Providers.
/// Isolates provider capabilities, route switching, model discovery, and cross-provider thread handoff.
/// Strictly enforces that stored plaintext credentials are never retrieved into the presentation layer.
/// </summary>
public sealed partial class ApiProvidersViewModel : ObservableObject, IDisposable
{
    private static Strings Loc => Strings.Current;

    private readonly IApiProviderStore _apiProviderStore;
    private readonly ICodexLaunchService? _managedLaunches;
    private readonly IApiModelInventoryRefreshService _modelRefreshService;
    private readonly ICodexModelCatalogService? _modelCatalogs;
    private readonly IProviderInspectionService? _providerInspectionService;
    private readonly ApiUsageHistoryService? _usageHistory;
    private readonly IApiKeySecretStore _secretStore;
    private readonly ICodexTargetSwitchService _targetSwitchService;
    private readonly IProviderCatalogService _catalogService;
    private readonly IProviderModelCache _modelCache;
    private readonly AccountRegistry _accountRegistry;
    private readonly IProviderDialogService _ui;
    private readonly IClock _clock;
    private readonly AppSettings _settings;
    private readonly IAppNotificationService _notifications;
    private readonly IAppBusyService _busyService;
    private readonly IProviderCompatibilityProbeService? _probeService;
    private readonly IUiDispatcher _dispatcher;
    private readonly AppPaths? _paths;
    private readonly CancellationTokenSource _cts = new();

    public ObservableCollection<ApiProviderItemViewModel> Items { get; } = [];
    public ObservableCollection<ApiProviderItemViewModel> FilteredItems { get; } = [];
    public bool CanReorderItems => string.IsNullOrWhiteSpace(SearchText);

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowEmptyState { get; set; }

    [ObservableProperty]
    public partial bool ShowNoSearchResults { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? BusyText { get; set; }

    public event EventHandler? TargetStateChanged;

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanReorderItems));
        ApplySearchFilter();
    }

    public ApiProvidersViewModel(
        IApiProviderStore apiProviderStore,
        IApiModelInventoryRefreshService modelRefreshService,
        IApiKeySecretStore secretStore,
        ICodexTargetSwitchService targetSwitchService,
        IProviderCatalogService catalogService,
        IProviderModelCache modelCache,
        AccountRegistry accountRegistry,
        IProviderDialogService ui,
        IClock clock,
        AppSettings settings,
        IAppNotificationService notifications,
        IAppBusyService busyService,
        IAppLifetime? appLifetime = null,
        IProviderCompatibilityProbeService? probeService = null,
        IUiDispatcher? dispatcher = null,
        IProviderInspectionService? providerInspectionService = null,
        ICodexModelCatalogService? modelCatalogs = null,
        ICodexLaunchService? managedLaunches = null,
        ApiUsageHistoryService? usageHistory = null,
        AppPaths? paths = null)
    {
        _paths = paths;
        _apiProviderStore = apiProviderStore ?? throw new ArgumentNullException(nameof(apiProviderStore));
        _modelRefreshService = modelRefreshService ?? throw new ArgumentNullException(nameof(modelRefreshService));
        _modelCatalogs = modelCatalogs;
        _managedLaunches = managedLaunches;
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _targetSwitchService = targetSwitchService ?? throw new ArgumentNullException(nameof(targetSwitchService));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _modelCache = modelCache ?? throw new ArgumentNullException(nameof(modelCache));
        _accountRegistry = accountRegistry ?? throw new ArgumentNullException(nameof(accountRegistry));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _busyService = busyService ?? throw new ArgumentNullException(nameof(busyService));
        _probeService = probeService;
        _dispatcher = dispatcher ?? ImmediateUiDispatcher.Instance;
        _providerInspectionService = providerInspectionService;
        _usageHistory = usageHistory;
        _modelRefreshService.RefreshStateChanged += OnRefreshStateChanged;

        appLifetime?.ApplicationStopping.Register(() => CancelOperations());
    }

    /// <summary>
    /// Rebuilds the provider cards list with updated active routing indicators and model caches.
    /// Cached billing needs separate credential verification; enumeration only checks key presence.
    /// </summary>
    public void Rebuild(ActiveTarget? activeTarget, bool isRoutingActiveToApi)
    {
        var existingMap = Items.ToDictionary(x => x.Id);
        var targetList = new List<ApiProviderItemViewModel>();
        IReadOnlyList<ApiProviderProfile> apiProfiles;
        try
        {
            apiProfiles = _apiProviderStore.GetAll();
            ApiProviderIndexRecoveryNotice.Clear(_notifications);
        }
        catch (CorruptApiProviderIndexException)
        {
            Items.Clear();
            FilteredItems.Clear();
            ShowEmptyState = true;
            ApplySearchFilter();
            ApiProviderIndexRecoveryNotice.Show(_notifications);
            return;
        }

        foreach (var prof in apiProfiles)
        {
            var desc = _catalogService.GetDescriptor(prof.CatalogProviderId);
            var credentialOwnerId = prof.EndpointId ?? prof.Id;
            bool hasSecret = _secretStore.HasApiKey(credentialOwnerId);
            bool isTargetActive = isRoutingActiveToApi && activeTarget is ActiveTarget.Api a && a.Profile.Id == prof.Id;

            if (existingMap.TryGetValue(prof.Id, out var existing))
            {
                existing.UpdateProfile(prof, desc, hasSecret, isTargetActive, credentialRevision: null);
                var routeKey = !string.IsNullOrWhiteSpace(prof.SelectedRouteId) ? prof.SelectedRouteId : prof.BaseUrl;
                if (_modelCache.TryGetModels(prof.Id, routeKey, 1, out var cachedModels) && cachedModels.Count > 0)
                {
                    existing.SetDiscoveredModels(cachedModels);
                }
                if (_modelRefreshService.GetLatestResult(prof.Id) is { } latestRefresh)
                {
                    existing.ApplyRefreshResult(latestRefresh);
                }
                targetList.Add(existing);
            }
            else
            {
                var vm = new ApiProviderItemViewModel(prof, desc, hasSecret, isTargetActive);
                var routeKey = !string.IsNullOrWhiteSpace(prof.SelectedRouteId) ? prof.SelectedRouteId : prof.BaseUrl;
                if (_modelCache.TryGetModels(prof.Id, routeKey, 1, out var cachedModels) && cachedModels.Count > 0)
                {
                    vm.SetDiscoveredModels(cachedModels);
                }
                if (_modelRefreshService.GetLatestResult(prof.Id) is { } latestRefresh)
                {
                    vm.ApplyRefreshResult(latestRefresh);
                }
                targetList.Add(vm);
            }
        }

        SyncCollection(Items, targetList);
        ShowEmptyState = Items.Count == 0;
        ApplySearchFilter();
    }

    private void ApplySearchFilter()
    {
        var query = SearchText?.Trim();
        var matches = string.IsNullOrEmpty(query)
            ? Items.ToList()
            : Items.Where(item =>
                    ContainsSearchText(item.DisplayName, query)
                    || ContainsSearchText(item.CatalogProviderName, query)
                    || ContainsSearchText(item.SelectedRoute, query)
                    || ContainsSearchText(item.SelectedModel, query)
                    || ContainsSearchText(item.BaseUrl, query))
                .ToList();

        SyncCollection(FilteredItems, matches);
        ShowNoSearchResults = !ShowEmptyState && FilteredItems.Count == 0;
    }

    private static bool ContainsSearchText(string? value, string query) =>
        !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static void SyncCollection(ObservableCollection<ApiProviderItemViewModel> collection, List<ApiProviderItemViewModel> target)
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

    public void CancelOperations()
    {
        try
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        CancelOperations();
        _modelRefreshService.RefreshStateChanged -= OnRefreshStateChanged;
        _cts.Dispose();
    }

    private void OnRefreshStateChanged(object? sender, ModelInventoryRefreshResult result)
    {
        _dispatcher.Enqueue(() =>
        {
            var item = Items.FirstOrDefault(candidate => candidate.Id == result.ProfileId);
            if (item is null)
            {
                return;
            }

            if (_apiProviderStore.GetById(result.ProfileId) is { } persisted)
            {
                item.UpdateProfile(persisted, item.Descriptor, item.HasSecret, item.IsTargetActive, GetCredentialRevision(persisted));
            }
            item.ApplyRefreshResult(result);
            ApplySearchFilter();
        });
    }

    private void ShowInfo(string title, string message, InfoBarSeverity severity)
    {
        _notifications.Show(title, message, severity);
    }

    public void SetMultiplexerAvailability(ApiProviderItemViewModel item, bool enabled)
    {
        try
        {
            if (_apiProviderStore.SetMultiplexerEnabled(item.Id, enabled)) item.MultiplexerEnabled = enabled;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowInfo(Loc.ErrorTitle, exception.Message, InfoBarSeverity.Error);
        }
    }

    private async Task RunBusyAsync(string text, Func<Task> action)
    {
        IsBusy = true;
        BusyText = text;
        try
        {
            await _busyService.RunAsync(text, action);
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    [RelayCommand]
    public async Task AddApiProviderAsync()
    {
        var descriptors = _catalogService.CurrentResult.Catalog.Providers ?? (IReadOnlyList<ProviderDescriptor>)Array.Empty<ProviderDescriptor>();
        var result = await _ui.PromptAddApiProviderAsync(descriptors);
        if (result is null) return;

        var id = Guid.NewGuid();
        var endpointId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            EndpointId = endpointId,
            Nickname = result.Nickname,
            CatalogProviderId = result.CatalogProviderId,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            BaseUrl = result.BaseUrl,
            SelectedRouteId = result.SelectedRouteId,
            KeyPreview = ApiProviderProfile.ComputeKeyPreview(result.ApiKey),
            Status = string.IsNullOrWhiteSpace(result.ApiKey) ? ApiProviderProfileStatus.CredentialMissing : ApiProviderProfileStatus.Active,
            CreatedAt = _clock.UtcNow,
            ModelOverrides = result.ModelOverrides,
            TransportOverrides = result.TransportOverrides,
            RoutePoolLabel = result.RoutePoolLabel,
            ProviderPresetId = result.ProviderPresetId,
            DiscoveredModels = result.DiscoveredModels,
            CompatibilityLevel = result.CompatibilityLevel,
            LastProbeReport = result.LastProbeReport,
        };

        profile.SetSelectedModel(result.SelectedModel);
        ApplyDiscoveredModelsToInventory(profile, result.DiscoveredModels, _clock.UtcNow);

        if (!string.IsNullOrWhiteSpace(result.ApiKey))
        {
            _secretStore.SaveApiKey(profile.EndpointId ?? profile.Id, result.ApiKey);
        }

        _apiProviderStore.Save(profile);

        try
        {
            _paths?.GetCodexProfileFiles(profile.Id, api: true).EnsureConfiguration(profile.StableCodexProviderId);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowInfo(Loc.ProviderDialogTitle, Loc.ProfileFilesFailed, InfoBarSeverity.Warning);
            TargetStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (result.SaveAndSwitch)
        {
            await SwitchToApiProviderInternalAsync(profile);
            TargetStateChanged?.Invoke(this, EventArgs.Empty);
            return; // Keep the Switch result visible; the profile was already saved.
        }

        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo(Loc.ProviderDialogTitle, $"API Provider '{profile.Nickname}' saved.", InfoBarSeverity.Success);
    }

    [RelayCommand]
    public async Task SwitchToApiProviderAsync(ApiProviderItemViewModel? item)
    {
        if (item is null || !item.CanSwitch) return;

        if (!item.HasSecret)
        {
            ShowInfo(Loc.ErrorTitle, Loc.ApiKeyRequired, InfoBarSeverity.Warning);
            return;
        }

        if (!await _ui.ConfirmSwitchToApiAsync(item.DisplayName, item.SelectedModel, item.SelectedRoute))
            return;

        await SwitchToApiProviderInternalAsync(item.Profile, primaryRestartConfirmed: true);
        TargetStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<TargetSwitchResult?> SwitchToApiProviderInternalAsync(ApiProviderProfile profile, bool primaryRestartConfirmed = false)
    {
        TargetSwitchResult? result = null;
        await RunBusyAsync(Loc.BusySwitching(profile.Nickname), async () =>
        {
            try
            {
                result = await _targetSwitchService.SwitchToApiProviderAsync(
                    profile.Id,
                    SwitchExecutionOptions.From(_settings) with
                    {
                        PrimaryRestartConfirmed = primaryRestartConfirmed,
                        ManagedRestartConfirmed = primaryRestartConfirmed,
                    });

                if (result.Outcome == TargetSwitchOutcome.SuccessWithReopenWarning)
                {
                    ShowInfo(Loc.SwitchReopenWarnTitle, result.Message, InfoBarSeverity.Warning);
                }
                else if (result.Outcome is TargetSwitchOutcome.Success or TargetSwitchOutcome.NoOp)
                {
                    ShowInfo(Loc.SwitchedTitle, Loc.SwitchedMsg(profile.Nickname), InfoBarSeverity.Success);
                }
                else
                {
                    var msg = !string.IsNullOrWhiteSpace(result.Message) ? result.Message : Loc.SwitchFailedMsg;
                    ShowInfo(Loc.SwitchFailedTitle, msg, InfoBarSeverity.Error);
                }
            }
            catch (Exception ex)
            {
                ShowInfo(Loc.SwitchFailedTitle, ex.Message, InfoBarSeverity.Error);
            }
        });

        return result;
    }

    [RelayCommand]
    public async Task ToggleRouteAsync(ApiProviderItemViewModel? item)
    {
        if (item is null || item.Routes.Count <= 1 || item.Descriptor is null) return;

        var currentRouteId = item.Profile.SelectedRouteId;
        var routes = item.Descriptor.Routes;
        var currentIndex = routes.FindIndex(r => r.Id.Equals(currentRouteId, StringComparison.OrdinalIgnoreCase));
        var nextIndex = currentIndex >= 0 ? (currentIndex + 1) % routes.Count : 0;
        var nextRoute = routes[nextIndex];

        await ChangeApiRouteAsync(item, nextRoute.Id, nextRoute.BaseUrl);
    }

    [RelayCommand]
    public async Task SwitchRouteAsync((ApiProviderItemViewModel? Item, string RouteId) args)
    {
        var (item, routeId) = args;
        if (item is null || item.Descriptor is null || string.IsNullOrWhiteSpace(routeId)) return;

        var route = item.Descriptor.Routes.FirstOrDefault(r => r.Id.Equals(routeId, StringComparison.OrdinalIgnoreCase));
        if (route is null || route.Id.Equals(item.Profile.SelectedRouteId, StringComparison.OrdinalIgnoreCase)) return;

        await ChangeApiRouteAsync(item, route.Id, route.BaseUrl);
    }

    private async Task ChangeApiRouteAsync(ApiProviderItemViewModel item, string routeId, string baseUrl)
    {
        var result = await _targetSwitchService.SwitchApiRouteAsync(item.Id, routeId, baseUrl, SwitchExecutionOptions.From(_settings));
        if (result.Outcome != TargetSwitchOutcome.Success)
            ShowInfo(Loc.SwitchFailedTitle, result.Message, InfoBarSeverity.Warning);
        TargetStateChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public async Task EditApiProviderAsync(ApiProviderItemViewModel? item)
    {
        if (item is null || item.IsSelectingModel || item.IsEditingProvider) return;

        item.IsEditingProvider = true;
        try
        {
            await EditApiProviderCoreAsync(item);
        }
        finally
        {
            item.IsEditingProvider = false;
        }
    }

    private async Task EditApiProviderCoreAsync(ApiProviderItemViewModel item)
    {
        var previousProfile = CloneProviderProfile(item.Profile);
        var result = await _ui.PromptEditApiProviderAsync(item.Profile, item.Descriptor);
        if (result is null) return;

        item.Profile.Nickname = result.Nickname;
        item.Profile.BaseUrl = result.BaseUrl;
        item.Profile.SelectedRouteId = result.SelectedRouteId;
        item.Profile.ModelOverrides = result.ModelOverrides;
        item.Profile.TransportOverrides = result.TransportOverrides;
        item.Profile.RoutePoolLabel = result.RoutePoolLabel;
        if (result.ProviderPresetId != null) item.Profile.ProviderPresetId = result.ProviderPresetId;
        if (result.ModelInventory is not null)
        {
            item.Profile.ModelInventory = result.ModelInventory;
            // The inventory has already applied the discovery completeness contract.
            // The compatibility list can be a single page, not a second observation.
            if (result.DiscoveredModels is not null)
            {
                item.Profile.DiscoveredModels = result.DiscoveredModels.Distinct(StringComparer.Ordinal).ToList();
            }
        }
        else
        {
            ApplyDiscoveredModelsToInventory(item.Profile, result.DiscoveredModels, _clock.UtcNow);
        }
        if (result.CompatibilityLevel != CodexCompatibilityLevel.Unknown) item.Profile.CompatibilityLevel = result.CompatibilityLevel;
        if (result.LastProbeReport != null) item.Profile.LastProbeReport = result.LastProbeReport;
        item.Profile.SetSelectedModel(result.ModelInventory is not null
            ? result.ModelInventory.SelectedModel
            : result.SelectedModel);

        if (_modelCatalogs is not null)
        {
            try
            {
                await Task.Run(() => _modelCatalogs.EnsureProfileModelCatalog(item.Profile));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
            {
                item.UpdateProfile(previousProfile, item.Descriptor, item.HasSecret, item.IsTargetActive,
                    credentialRevision: GetCredentialRevision(previousProfile));
                ShowInfo(Loc.EditProviderDialogTitle, Loc.ModelReasoningConflict, InfoBarSeverity.Error);
                return;
            }
        }

        _apiProviderStore.Save(item.Profile);
        item.UpdateProfile(item.Profile, item.Descriptor, item.HasSecret, item.IsTargetActive, GetCredentialRevision(item.Profile));
        ApplySearchFilter();

        if (item.IsTargetActive && !HasManagedSession(item.Id))
        {
            var switchResult = await SwitchToApiProviderInternalAsync(item.Profile);
            if (switchResult?.Outcome is not (TargetSwitchOutcome.Success or TargetSwitchOutcome.SuccessWithReopenWarning or TargetSwitchOutcome.NoOp))
            {
                _apiProviderStore.Save(previousProfile);
                item.UpdateProfile(previousProfile, item.Descriptor, item.HasSecret, isTargetActive: true,
                    credentialRevision: GetCredentialRevision(previousProfile));
                TargetStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }

        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo(Loc.EditProviderDialogTitle, "Provider updated.", InfoBarSeverity.Success);
    }

    [RelayCommand]
    public async Task RotateApiKeyAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        var newKey = await _ui.PromptRotateApiKeyAsync(item.DisplayName);
        if (string.IsNullOrWhiteSpace(newKey)) return;

        var secretOwnerId = item.Profile.EndpointId ?? item.Profile.Id;
        _secretStore.SaveApiKey(secretOwnerId, newKey);
        item.Profile.Status = ApiProviderProfileStatus.Active;
        item.Profile.KeyPreview = ApiProviderProfile.ComputeKeyPreview(newKey);
        _apiProviderStore.Save(item.Profile);
        item.UpdateProfile(item.Profile, item.Descriptor, hasSecret: true, isTargetActive: item.IsTargetActive,
            credentialRevision: _secretStore.GetApiKeyRevision(secretOwnerId));

        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo(Loc.RotateKeyDialogTitle, "API key updated successfully.", InfoBarSeverity.Success);
    }

    [RelayCommand]
    public async Task RemoveCredentialAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        bool ok = await _ui.ConfirmAsync(
            Loc.RemoveCredentialConfirmTitle(item.DisplayName),
            Loc.RemoveCredentialConfirmMessage,
            Loc.RemoveCredential,
            destructive: true);

        if (!ok) return;

        var secretOwnerId = item.Profile.EndpointId ?? item.Profile.Id;
        _secretStore.DeleteApiKey(secretOwnerId);
        item.Profile.Status = ApiProviderProfileStatus.CredentialMissing;
        item.Profile.KeyPreview = string.Empty;
        _apiProviderStore.Save(item.Profile);
        item.UpdateProfile(item.Profile, item.Descriptor, hasSecret: false, isTargetActive: item.IsTargetActive,
            credentialRevision: null);

        if (item.IsTargetActive)
        {
            await _targetSwitchService.SwitchToChatGptAsync(null, _accountRegistry.Profiles.ToList(), SwitchExecutionOptions.From(_settings));
        }

        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo(Loc.RemoveCredential, "API key credential removed.", InfoBarSeverity.Informational);
    }

    [RelayCommand]
    public async Task RemoveApiProviderAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        bool ok = await _ui.ConfirmAsync(
            Loc.RemoveTitle,
            Loc.RemoveConfirm(item.DisplayName),
            Loc.Remove,
            destructive: true);

        if (!ok) return;

        var secretOwnerId = item.Profile.EndpointId ?? item.Profile.Id;
        _apiProviderStore.Delete(item.Profile.Id);
        try { _usageHistory?.ForgetProfile(item.Id); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ShowInfo(Loc.ApiUsageLabel, "Saved API usage could not be removed.", InfoBarSeverity.Warning);
        }

        var remaining = _apiProviderStore.GetAll();
        if (!remaining.Any(p => (p.EndpointId ?? p.Id) == secretOwnerId))
        {
            _secretStore.DeleteApiKey(secretOwnerId);
        }

        if (item.IsTargetActive)
        {
            await _targetSwitchService.SwitchToChatGptAsync(null, _accountRegistry.Profiles.ToList(), SwitchExecutionOptions.From(_settings));
        }

        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo(Loc.RemovedTitle, Loc.RemovedMsg(item.DisplayName), InfoBarSeverity.Informational);
    }

    [RelayCommand]
    public void MoveUp(ApiProviderItemViewModel? item)
    {
        if (item is null) return;
        var idx = Items.IndexOf(item);
        if (idx <= 0) return;

        Items.Move(idx, idx - 1);
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].Profile.SortOrder = i;
        }

        _apiProviderStore.SaveAll(Items.Select(x => x.Profile), ApiProviderSaveIntent.NormalUpdate);
    }

    [RelayCommand]
    public void MoveDown(ApiProviderItemViewModel? item)
    {
        if (item is null) return;
        var idx = Items.IndexOf(item);
        if (idx < 0 || idx >= Items.Count - 1) return;

        Items.Move(idx, idx + 1);
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].Profile.SortOrder = i;
        }

        _apiProviderStore.SaveAll(Items.Select(x => x.Profile), ApiProviderSaveIntent.NormalUpdate);
    }

    [RelayCommand]
    public void Reorder(IReadOnlyList<Guid>? orderedIds)
    {
        if (orderedIds is null || orderedIds.Count == 0) return;

        var order = 0;
        foreach (var id in orderedIds)
        {
            var item = Items.FirstOrDefault(x => x.Id == id);
            if (item is null) continue;
            item.Profile.SortOrder = order++;
        }

        _apiProviderStore.SaveAll(Items.OrderBy(x => x.Profile.SortOrder).Select(x => x.Profile), ApiProviderSaveIntent.NormalUpdate);
    }

    [RelayCommand]
    public async Task ContinueOnAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;
        if (_managedLaunches is not ICodexManagedThreadReplacement replacement)
        {
            ShowInfo(Loc.ThreadPickerTitle, Loc.ThreadReplacementNeedsManagedWindow, InfoBarSeverity.Informational);
            return;
        }

        try
        {
            if (_apiProviderStore.GetById(item.Id) is not { MultiplexerEnabled: true, Status: ApiProviderProfileStatus.Active } target ||
                target.GetEffectiveSelectedModel() is not { Length: > 0 } model)
            {
                ShowInfo(Loc.ThreadPickerTitle, Loc.ThreadReplacementTargetUnavailable, InfoBarSeverity.Warning);
                return;
            }

            var choices = await replacement.ListReplacementChoicesAsync(item.Id, _cts.Token);
            if (choices.Threads.Count == 0)
            {
                ShowInfo(Loc.ThreadPickerTitle, Loc.ThreadReplacementNoChats, InfoBarSeverity.Informational);
                return;
            }
            var selected = await _ui.PromptContinueOnThreadAsync(choices.Threads, target.DisplayName, model);
            if (selected is null || !Guid.TryParse(selected.Id, out var thread)) return;

            await RunBusyAsync(Loc.ContinueOn, () =>
                replacement.ReplaceThreadConnectionAsync(choices.SessionId, choices.AdmissionRevision, thread, item.Id, _cts.Token));
            ShowInfo(Loc.ThreadPickerTitle, Loc.ThreadReplacementComplete(target.DisplayName), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowInfo(Loc.ThreadPickerTitle, exception.Message, InfoBarSeverity.Warning);
        }
    }

    [RelayCommand]
    public async Task SelectModelAsync(ApiProviderModelSelectionRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ModelSlug)) return;

        var item = request.Item;
        if (item.IsSelectingModel || item.IsEditingProvider) return;

        item.IsSelectingModel = true;
        ApiProviderModelSelectionResult? result = null;
        try
        {
            await RunBusyAsync(Loc.SelectingApiModelFor(item.DisplayName), async () =>
            {
                result = await _modelRefreshService.SelectModelAsync(
                    item.Id,
                    request.ModelSlug,
                    SwitchExecutionOptions.From(_settings),
                    _cts.Token);
            });

            if (result is null) return;

            if (result.Outcome == ApiProviderModelSelectionOutcome.Superseded ||
                result.Outcome == ApiProviderModelSelectionOutcome.NoOp)
            {
                return;
            }

            if (result.Outcome == ApiProviderModelSelectionOutcome.Selected)
            {
                var warning = result.SwitchResult?.Outcome == TargetSwitchOutcome.SuccessWithReopenWarning;
                var message = result.WasActiveTarget
                    ? Loc.ActiveApiModelSelectedMessage(request.ModelSlug, item.DisplayName)
                    : Loc.InactiveApiModelSelectedMessage(request.ModelSlug, item.DisplayName);
                if (warning && !string.IsNullOrWhiteSpace(result.Message))
                {
                    message += $"\n{result.Message}";
                }

                ShowInfo(Loc.ApiModelSelectedTitle, message, warning ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            }
            else
            {
                ShowInfo(
                    Loc.ApiModelSelectionFailedTitle,
                    string.IsNullOrWhiteSpace(result.Message) ? Loc.ModelRefreshFailedMessage : result.Message,
                    result.Persisted ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Application shutdown cancels outstanding provider operations.
        }
        catch
        {
            ShowInfo(Loc.ApiModelSelectionFailedTitle, Loc.ModelRefreshFailedMessage, InfoBarSeverity.Error);
        }
        finally
        {
            if (_apiProviderStore.GetById(item.Id) is { } persisted)
            {
                item.UpdateProfile(persisted, item.Descriptor, item.HasSecret, item.IsTargetActive, GetCredentialRevision(persisted));
            }

            item.IsSelectingModel = false;
            ApplySearchFilter();
            // Active model selection can rewrite config.toml through the
            // routing transaction. Refresh the shared routing summary after
            // both success and rollback so the toolbar and launch profiles
            // reflect the authoritative config immediately.
            TargetStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    public async Task DiscoverModelsAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;
        if (item.IsLoadingModels) return;

        item.IsLoadingModels = true;
        item.ModelsStatusMessage = Loc.DiscoveringModels;

        long requestGeneration = 0;
        try
        {
            var progress = new Progress<string>(message =>
            {
                var latest = _modelRefreshService.GetLatestResult(item.Id);
                if (requestGeneration > 0 && latest?.RequestGeneration == requestGeneration &&
                    latest.Outcome == ModelInventoryRefreshOutcome.Refreshing)
                {
                    item.ModelsStatusMessage = message;
                }
            });
            var refreshTask = _modelRefreshService.RefreshAsync(
                item.Id,
                new RefreshModelsOptions(
                    SwitchExecutionOptions.From(_settings),
                    progress,
                    generation => requestGeneration = generation),
                _cts.Token);
            var result = await refreshTask;
            item.ApplyRefreshResult(result);
            if (_apiProviderStore.GetById(item.Id) is { } persisted)
            {
                item.UpdateProfile(persisted, item.Descriptor, item.HasSecret, item.IsTargetActive, GetCredentialRevision(persisted));
                item.ApplyRefreshResult(result);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            ApplyRefreshFailureIfCurrent(item, requestGeneration, "Discovery canceled.");
        }
        catch
        {
            // The shared service normally returns sanitized failures. If an
            // unexpected exception escapes, never let this older request
            // overwrite a newer result or expose a raw provider exception.
            ApplyRefreshFailureIfCurrent(item, requestGeneration, "Model refresh failed.");
        }
    }

    private bool HasManagedSession(Guid profileId) => _managedLaunches?.GetRunningSessions()
        .Any(session => session.CredentialProfileId == profileId && session.ConfigurationRevision is not null) == true;

    private void ApplyRefreshFailureIfCurrent(
        ApiProviderItemViewModel item,
        long requestGeneration,
        string fallbackMessage)
    {
        var latest = _modelRefreshService.GetLatestResult(item.Id);
        if (requestGeneration <= 0)
        {
            if (latest?.Outcome != ModelInventoryRefreshOutcome.Refreshing)
            {
                item.IsLoadingModels = false;
            }
            return;
        }

        if (latest is not null && latest.RequestGeneration > requestGeneration)
        {
            return;
        }

        if (latest is not null && latest.RequestGeneration == requestGeneration &&
            latest.Outcome != ModelInventoryRefreshOutcome.Refreshing)
        {
            item.ApplyRefreshResult(latest);
            return;
        }

        item.ApplyRefreshFailure(requestGeneration, fallbackMessage);
    }

    [RelayCommand]
    public Task ShowApiUsageAsync(ApiProviderItemViewModel? item) =>
        item is null ? Task.CompletedTask : _ui.ShowApiUsageAsync(item.Id);

    [RelayCommand]
    public async Task RefreshBillingAsync(ApiProviderItemViewModel? item)
    {
        if (item is null || item.IsRefreshingBilling)
        {
            return;
        }

        if (!item.HasSecret)
        {
            ShowInfo("Provider billing", "Add an API key before refreshing provider billing.", InfoBarSeverity.Warning);
            return;
        }

        if (_providerInspectionService is null)
        {
            ShowInfo("Provider billing", "Provider inspection is unavailable.", InfoBarSeverity.Warning);
            return;
        }

        item.IsRefreshingBilling = true;
        try
        {
            var observation = await _providerInspectionService.InspectAsync(item.Id, _cts.Token);
            if (_apiProviderStore.GetById(item.Id) is { } persisted)
            {
                item.UpdateProfile(persisted, item.Descriptor, item.HasSecret, item.IsTargetActive, GetCredentialRevision(persisted));
                item.ApplyBillingSnapshot(persisted.LastBillingSnapshot, fromCache: false);
            }

            var snapshot = _apiProviderStore.GetById(item.Id)?.LastBillingSnapshot;
            var hasBillingValue = snapshot?.Metrics?.Any(metric => metric.Value.HasValue) == true ||
                                  snapshot?.Balance.HasValue == true || snapshot?.Used.HasValue == true ||
                                  snapshot?.Remaining.HasValue == true || snapshot?.Limit.HasValue == true;
            var warning = snapshot?.Status is ProviderBillingStatus.AuthRejected or ProviderBillingStatus.Unauthorized or
                              ProviderBillingStatus.Unavailable or ProviderBillingStatus.InvalidResponse or
                              ProviderBillingStatus.Partial or ProviderBillingStatus.Stale ||
                          (!hasBillingValue && snapshot?.Status is ProviderBillingStatus.Unknown or ProviderBillingStatus.Unsupported);
            var message = snapshot?.Diagnostic ?? observation.Error ?? "Provider billing was refreshed.";
            ShowInfo("Provider billing", message, warning ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            item.BillingDiagnostic = "Billing refresh canceled.";
        }
        catch
        {
            // Do not surface raw provider exceptions in the UI. The secure
            // inspection transport already returns sanitized diagnostics.
            item.BillingDiagnostic = "Provider billing refresh failed; the last cached values were kept.";
            ShowInfo("Provider billing", item.BillingDiagnostic, InfoBarSeverity.Warning);
        }
        finally
        {
            item.IsRefreshingBilling = false;
        }
    }

    private string? GetCredentialRevision(ApiProviderProfile profile) =>
        _secretStore.GetApiKeyRevision(profile.EndpointId ?? profile.Id);

    private static void ApplyDiscoveredModelsToInventory(
        ApiProviderProfile profile,
        List<string>? models,
        DateTimeOffset observedAt)
    {
        if (models is null || models.Count == 0)
        {
            return;
        }

        profile.DiscoveredModels = models.Distinct(StringComparer.Ordinal).ToList();
        profile.ModelInventory ??= new ApiProviderModelInventory();
        profile.ModelInventory.MergeDiscoveredModels(profile.DiscoveredModels, observedAt);
        profile.NormalizeSelectedModel();
    }

    private static ApiProviderModelInventory CloneModelInventory(ApiProviderModelInventory? source)
    {
        if (source is null)
        {
            return new ApiProviderModelInventory();
        }

        return new ApiProviderModelInventory
        {
            SelectedModel = source.SelectedModel,
            DiscoveryStatus = source.DiscoveryStatus,
            LastDiscoveryAt = source.LastDiscoveryAt,
            ObservationScope = source.ObservationScope,
            Models = source.Models.Select(entry => new ApiProviderModelItem
            {
                Slug = entry.Slug,
                DisplayName = entry.DisplayName,
                Enabled = entry.Enabled,
                DiscoverySource = entry.DiscoverySource,
                Availability = entry.Availability,
                LastSeenAt = entry.LastSeenAt,
                ContextWindow = entry.ContextWindow,
                ContextEvidence = entry.ContextEvidence,
                Capabilities = entry.Capabilities,
                ObservedVision = entry.ObservedVision,
                UserVision = entry.UserVision,
                ObservedReasoning = entry.ObservedReasoning,
                UserReasoning = entry.UserReasoning,
                NativeUltraReasoning = entry.NativeUltraReasoning,
                UserOverrides = entry.UserOverrides is null
                    ? null
                    : new CodexModelOverrides
                    {
                        ContextWindowTokens = entry.UserOverrides.ContextWindowTokens,
                        AutoCompactTokenLimit = entry.UserOverrides.AutoCompactTokenLimit,
                        AutoCompactTokenLimitScope = entry.UserOverrides.AutoCompactTokenLimitScope,
                        ReasoningEffort = entry.UserOverrides.ReasoningEffort,
                        ReasoningSummary = entry.UserOverrides.ReasoningSummary,
                        Verbosity = entry.UserOverrides.Verbosity,
                        ToolOutputTokenLimit = entry.UserOverrides.ToolOutputTokenLimit,
                    },
            }).ToList(),
        };
    }

    private static ApiProviderProfile CloneProviderProfile(ApiProviderProfile source)
    {
        var clone = new ApiProviderProfile
        {
            Id = source.Id,
            CatalogProviderId = source.CatalogProviderId,
            StableCodexProviderId = source.StableCodexProviderId,
            Nickname = source.Nickname,
            BaseUrl = source.BaseUrl,
            SelectedRouteId = source.SelectedRouteId,
            SelectedModel = source.GetEffectiveSelectedModel(),
            WireApi = source.WireApi,
            KeyPreview = source.KeyPreview,
            Status = source.Status,
            CreatedAt = source.CreatedAt,
            LastSwitchedAt = source.LastSwitchedAt,
            SortOrder = source.SortOrder,
            ModelOverrides = source.ModelOverrides,
            TransportOverrides = source.TransportOverrides,
            EndpointId = source.EndpointId,
            ProviderPresetId = source.ProviderPresetId,
            RoutePoolLabel = source.RoutePoolLabel,
            DiscoveredModels = source.DiscoveredModels is null ? null : new List<string>(source.DiscoveredModels),
            ModelInventory = source.ModelInventory is null ? null : CloneModelInventory(source.ModelInventory),
            CompatibilityLevel = source.CompatibilityLevel,
            LastProbeReport = source.LastProbeReport,
        };

        clone.NormalizeSelectedModel();
        return clone;
    }

    [RelayCommand]
    public void CloneProfile(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        var newId = Guid.NewGuid();
        var original = item.Profile;

        var clone = new ApiProviderProfile
        {
            Id = newId,
            Nickname = $"{original.Nickname} (Copy)",
            CatalogProviderId = original.CatalogProviderId,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(newId),
            BaseUrl = original.BaseUrl,
            SelectedRouteId = original.SelectedRouteId,
            SelectedModel = original.GetEffectiveSelectedModel(),
            WireApi = original.WireApi,
            KeyPreview = original.KeyPreview,
            Status = original.Status,
            CreatedAt = _clock.UtcNow,
            ModelOverrides = original.ModelOverrides,
            TransportOverrides = original.TransportOverrides,
            EndpointId = original.EndpointId ?? original.Id,
            ProviderPresetId = original.ProviderPresetId,
            RoutePoolLabel = original.RoutePoolLabel,
            DiscoveredModels = original.DiscoveredModels != null ? new List<string>(original.DiscoveredModels) : null,
            ModelInventory = CloneModelInventory(original.ModelInventory),
            CompatibilityLevel = original.CompatibilityLevel,
            LastProbeReport = original.LastProbeReport,
        };

        if (item.HasSecret)
        {
            _secretStore.CloneApiKey(original.Id, newId);
            clone.Status = ApiProviderProfileStatus.Active;
        }
        else
        {
            clone.Status = ApiProviderProfileStatus.CredentialMissing;
        }

        _apiProviderStore.Save(clone);
        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo("Provider Cloned", $"Cloned '{original.Nickname}' to '{clone.Nickname}'. Key copied via secure DPAPI store.", InfoBarSeverity.Success);
    }

    [RelayCommand]
    public async Task CloneWithNewKeyAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        var newKey = await _ui.PromptRotateApiKeyAsync($"Clone of {item.DisplayName}");
        if (string.IsNullOrWhiteSpace(newKey)) return;

        var newId = Guid.NewGuid();
        var newEndpointId = Guid.NewGuid();
        var original = item.Profile;

        var clone = new ApiProviderProfile
        {
            Id = newId,
            EndpointId = newEndpointId,
            Nickname = $"{original.Nickname} (New Key)",
            CatalogProviderId = original.CatalogProviderId,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(newId),
            BaseUrl = original.BaseUrl,
            SelectedRouteId = original.SelectedRouteId,
            SelectedModel = original.GetEffectiveSelectedModel(),
            WireApi = original.WireApi,
            KeyPreview = ApiProviderProfile.ComputeKeyPreview(newKey),
            Status = ApiProviderProfileStatus.Active,
            CreatedAt = _clock.UtcNow,
            ModelOverrides = original.ModelOverrides,
            TransportOverrides = original.TransportOverrides,
            ProviderPresetId = original.ProviderPresetId,
            RoutePoolLabel = original.RoutePoolLabel,
            DiscoveredModels = original.DiscoveredModels != null ? new List<string>(original.DiscoveredModels) : null,
            ModelInventory = CloneModelInventory(original.ModelInventory),
            CompatibilityLevel = original.CompatibilityLevel,
            LastProbeReport = original.LastProbeReport,
        };

        _secretStore.SaveApiKey(newEndpointId, newKey);
        _apiProviderStore.Save(clone);

        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo("Provider Cloned", $"Created '{clone.Nickname}' with new API key.", InfoBarSeverity.Success);
    }

    [RelayCommand]
    public async Task AddAnotherModelAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        var newId = Guid.NewGuid();
        var original = item.Profile;
        var endpointId = original.EndpointId ?? original.Id;

        var candidate = new ApiProviderProfile
        {
            Id = newId,
            Nickname = $"{original.Nickname} - New Model",
            CatalogProviderId = original.CatalogProviderId,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(newId),
            BaseUrl = original.BaseUrl,
            SelectedRouteId = original.SelectedRouteId,
            SelectedModel = original.GetEffectiveSelectedModel(),
            WireApi = original.WireApi,
            KeyPreview = original.KeyPreview,
            Status = item.HasSecret ? ApiProviderProfileStatus.Active : ApiProviderProfileStatus.CredentialMissing,
            CreatedAt = _clock.UtcNow,
            ModelOverrides = original.ModelOverrides,
            TransportOverrides = original.TransportOverrides,
            EndpointId = endpointId,
            ProviderPresetId = original.ProviderPresetId,
            RoutePoolLabel = original.RoutePoolLabel,
            DiscoveredModels = original.DiscoveredModels != null ? new List<string>(original.DiscoveredModels) : null,
            ModelInventory = CloneModelInventory(original.ModelInventory),
            CompatibilityLevel = original.CompatibilityLevel,
            LastProbeReport = original.LastProbeReport,
        };

        var result = await _ui.PromptEditApiProviderAsync(candidate, item.Descriptor);
        if (result is null)
        {
            return;
        }

        candidate.Nickname = result.Nickname;
        candidate.BaseUrl = result.BaseUrl;
        candidate.SelectedRouteId = result.SelectedRouteId;
        candidate.ModelOverrides = result.ModelOverrides;
        candidate.TransportOverrides = result.TransportOverrides;
        candidate.RoutePoolLabel = result.RoutePoolLabel;
        if (result.ModelInventory is not null) candidate.ModelInventory = result.ModelInventory;
        candidate.SetSelectedModel(result.ModelInventory is not null
            ? result.ModelInventory.SelectedModel
            : result.SelectedModel);
        if (result.DiscoveredModels != null) candidate.DiscoveredModels = result.DiscoveredModels;
        if (result.CompatibilityLevel != CodexCompatibilityLevel.Unknown) candidate.CompatibilityLevel = result.CompatibilityLevel;
        if (result.LastProbeReport != null) candidate.LastProbeReport = result.LastProbeReport;

        _apiProviderStore.Save(candidate);
        TargetStateChanged?.Invoke(this, EventArgs.Empty);
        ShowInfo("Model Added", $"Added '{candidate.GetEffectiveSelectedModel()}' under '{candidate.Nickname}'.", InfoBarSeverity.Success);
    }

    [RelayCommand]
    public async Task RetestCompatibilityAsync(ApiProviderItemViewModel? item)
    {
        if (item is null) return;
        if (!item.HasSecret)
        {
            ShowInfo("Retest Error", "Cannot retest compatibility: API key is missing.", InfoBarSeverity.Warning);
            return;
        }

        await RunBusyAsync($"Testing compatibility for {item.DisplayName}...", async () =>
        {
            try
            {
                var secretOwnerId = item.Profile.EndpointId ?? item.Profile.Id;
                var key = _secretStore.GetApiKey(secretOwnerId);
                if (string.IsNullOrWhiteSpace(key))
                {
                    ShowInfo("Retest Error", "Could not retrieve API key for probe.", InfoBarSeverity.Warning);
                    return;
                }

                if (_probeService != null)
                {
                    var report = await _probeService.ProbeCompatibilityAsync(
                        item.Profile.BaseUrl,
                        key,
                        item.Profile.GetEffectiveSelectedModel() ?? "gpt-5.6-sol");

                    item.Profile.LastProbeReport = report;
                    item.Profile.CompatibilityLevel = report.CompatibilityLevel;
                    if (report.DiscoveredModelIds != null && report.DiscoveredModelIds.Count > 0)
                    {
                        item.Profile.DiscoveredModels = report.DiscoveredModelIds;
                    }

                    _apiProviderStore.Save(item.Profile);
                    item.UpdateProfile(item.Profile, item.Descriptor, item.HasSecret, item.IsTargetActive, GetCredentialRevision(item.Profile));

                    var severity = report.CompatibilityLevel switch
                    {
                        CodexCompatibilityLevel.CodexCompatible => InfoBarSeverity.Success,
                        CodexCompatibilityLevel.PartiallyCompatible => InfoBarSeverity.Warning,
                        _ => InfoBarSeverity.Error
                    };
                    ShowInfo("Compatibility Result", $"{item.DisplayName}: {report.CompatibilityLevel}. {report.DiagnosticSummary}", severity);
                }
            }
            catch (Exception ex)
            {
                ShowInfo("Compatibility Test Failed", ex.Message, InfoBarSeverity.Error);
            }
        });
    }

    [RelayCommand]
    public void ExportDiagnostics(ApiProviderItemViewModel? item)
    {
        if (item is null) return;

        if (item.Profile.LastProbeReport is null)
        {
            ShowInfo("Diagnostic Export", "No compatibility report available. Please run a compatibility test first.", InfoBarSeverity.Informational);
            return;
        }

        var json = item.Profile.LastProbeReport.GenerateSanitizedExport(item.DisplayName, item.Profile.RoutePoolLabel);
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(json);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);

        ShowInfo("Export Complete", "Sanitized diagnostic report copied to clipboard. Raw secrets excluded.", InfoBarSeverity.Success);
    }
}
