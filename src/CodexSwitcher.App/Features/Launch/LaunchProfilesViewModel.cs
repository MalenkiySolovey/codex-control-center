using Codex.RuntimeKit.Lifecycle;
using System.Collections.ObjectModel;
using CodexSwitcher.App.Dialogs;
using CodexSwitcher.App.Localization;
using CodexSwitcher.App.Shell.State;
using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Settings.Contracts;
using CodexSwitcher.Core.Settings.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace CodexSwitcher.App.Features.Launch;

public sealed record LaunchTargetChoice(Guid Id, string Name, string Detail);

/// <summary>Presentation and editing flow for isolated Codex CLI launch recipes.</summary>
public sealed partial class LaunchProfilesViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly ISettingsStore _settingsStore;
    private readonly AccountRegistry _accountRegistry;
    private readonly IAccountReadSnapshotProvider _accountReadSnapshotProvider;
    private readonly IApiProviderStore _providerStore;
    private readonly ICodexLaunchService _launchService;
    private readonly IAppNotificationService _notifications;
    private readonly IUiDispatcher _dispatcher;
    private readonly ICommonDialogService _dialogs;
    private Guid? _editingId;
    private static Strings Loc => Strings.Current;

    public ObservableCollection<CodexLaunchProfileItemViewModel> Profiles { get; } = [];
    public ObservableCollection<CodexLaunchProfileItemViewModel> FilteredProfiles { get; } = [];
    public ObservableCollection<CodexLaunchSession> RunningSessions { get; } = [];
    public ObservableCollection<LaunchTargetChoice> TargetChoices { get; } = [];

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEditorOpen { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedTargetKindIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedRuntimeKindIndex { get; set; }

    [ObservableProperty]
    // ComboBox.SelectedValue is null while the target-choice collection is rebuilt.
    public partial Guid? SelectedCredentialProfileId { get; set; }

    [ObservableProperty]
    public partial string Model { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool UseManagedWorkspace { get; set; }

    [ObservableProperty]
    public partial bool UseMultipleProviders { get; set; }

    [ObservableProperty]
    public partial string WorkingDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [ObservableProperty]
    public partial string Arguments { get; set; } = string.Empty;

    public bool ShowApiModel => SelectedTargetKindIndex == 1;
    public bool ShowDesktopRuntimeWarning => SelectedRuntimeKindIndex == 1;
    public bool ShowManagedWorkspace => SelectedRuntimeKindIndex == 1;
    public bool HasProfiles => Profiles.Count > 0;
    public bool ShowNoSearchResults => HasProfiles && FilteredProfiles.Count == 0;
    public bool HasRunningSessions => RunningSessions.Count > 0;
    public bool HasRunningMultiplexer => RunningSessions.Any(session => session.UseMultipleProviders);
    public string EditorTitle => _editingId.HasValue ? "Edit Launch Profile" : "New Launch Profile";

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    public LaunchProfilesViewModel(
        AppSettings settings,
        ISettingsStore settingsStore,
        AccountRegistry accountRegistry,
        IAccountReadSnapshotProvider accountReadSnapshotProvider,
        IApiProviderStore providerStore,
        ICodexLaunchService launchService,
        IAppNotificationService notifications,
        IUiDispatcher dispatcher,
        ICommonDialogService dialogs)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.CodexLaunchProfiles ??= [];
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _accountRegistry = accountRegistry ?? throw new ArgumentNullException(nameof(accountRegistry));
        _accountReadSnapshotProvider = accountReadSnapshotProvider ?? throw new ArgumentNullException(nameof(accountReadSnapshotProvider));
        _providerStore = providerStore ?? throw new ArgumentNullException(nameof(providerStore));
        _launchService = launchService ?? throw new ArgumentNullException(nameof(launchService));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));

        _launchService.SessionsChanged += OnSessionsChanged;
        _launchService.WarningRaised += OnWarningRaised;
    }

    partial void OnSelectedTargetKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowApiModel));
        if (value != 1)
        {
            Model = string.Empty;
        }
        RefreshTargetChoices();
    }

    partial void OnSelectedRuntimeKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowDesktopRuntimeWarning));
        OnPropertyChanged(nameof(ShowManagedWorkspace));
    }

    partial void OnSelectedCredentialProfileIdChanged(Guid? value)
    {
        if (SelectedTargetKindIndex == 1 && !_editingId.HasValue)
        {
            try
            {
                Model = value is { } profileId
                    ? _providerStore.GetById(profileId)?.GetEffectiveSelectedModel() ?? string.Empty
                    : string.Empty;
            }
            catch (CorruptApiProviderIndexException)
            {
                Model = string.Empty;
                ApiProviderIndexRecoveryNotice.Show(_notifications);
            }
        }
    }

    public void Load() => Refresh();

    public void RefreshTargets() => RefreshTargetChoices();

    public void Refresh()
    {
        var sessions = _launchService.GetRunningSessions();
        RunningSessions.Clear();
        foreach (var session in sessions)
        {
            RunningSessions.Add(session);
        }

        var accountNames = _accountReadSnapshotProvider.Read().Accounts
            .Select(account => (Account: account, Parsed: Guid.TryParse(account.AccountId, out var id) ? id : (Guid?)null))
            .Where(item => item.Parsed.HasValue)
            .ToDictionary(item => item.Parsed!.Value, item => item.Account.DisplayName);
        IReadOnlyList<ApiProviderProfile> providerProfiles;
        var providerIndexUnavailable = false;
        try
        {
            providerProfiles = _providerStore.GetAll();
            ApiProviderIndexRecoveryNotice.Clear(_notifications);
        }
        catch (CorruptApiProviderIndexException)
        {
            providerProfiles = Array.Empty<ApiProviderProfile>();
            providerIndexUnavailable = true;
            ApiProviderIndexRecoveryNotice.Show(_notifications);
        }

        var providerNames = providerProfiles.ToDictionary(profile => profile.Id, profile => profile.DisplayName);
        Profiles.Clear();
        // Preserve legacy primary entries for rollback, but never offer them as additional profiles.
        foreach (var profile in _settings.CodexLaunchProfiles.Where(profile => !profile.UseMainDesktop)
                     .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var targetLabel = profile.TargetKind switch
            {
                CodexLaunchTargetKind.ChatGptAccount when accountNames.TryGetValue(profile.CredentialProfileId, out var accountName) => accountName,
                CodexLaunchTargetKind.ApiProvider when providerNames.TryGetValue(profile.CredentialProfileId, out var providerName) => providerName,
                CodexLaunchTargetKind.ApiProvider when providerIndexUnavailable => Loc.ApiProviderIndexUnavailableLabel,
                _ => "Missing credential profile",
            };
            Profiles.Add(new CodexLaunchProfileItemViewModel(
                profile,
                targetLabel,
                sessions.FirstOrDefault(session => session.LaunchProfileId == profile.Id)));
        }

        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(HasRunningSessions));
        OnPropertyChanged(nameof(HasRunningMultiplexer));
        ApplyFilter();
        RefreshTargetChoices(providerProfiles, providerIndexUnavailable);
    }

    private void ApplyFilter()
    {
        var query = SearchText?.Trim();
        var matches = string.IsNullOrEmpty(query)
            ? Profiles.ToList()
            : Profiles.Where(profile =>
                    ContainsSearchText(profile.Name, query)
                    || ContainsSearchText(profile.TargetLabel, query)
                    || ContainsSearchText(profile.RuntimeLabel, query)
                    || ContainsSearchText(profile.ModelLabel, query)
                    || ContainsSearchText(profile.WorkingDirectoryLabel, query))
                .ToList();

        SyncCollection(FilteredProfiles, matches);
        OnPropertyChanged(nameof(ShowNoSearchResults));
    }

    private static bool ContainsSearchText(string? value, string query) =>
        !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static void SyncCollection(
        ObservableCollection<CodexLaunchProfileItemViewModel> collection,
        List<CodexLaunchProfileItemViewModel> target)
    {
        if (collection.SequenceEqual(target))
        {
            return;
        }

        for (var i = collection.Count - 1; i >= 0; i--)
        {
            if (!target.Contains(collection[i]))
            {
                collection.RemoveAt(i);
            }
        }

        for (var i = 0; i < target.Count; i++)
        {
            var currentIndex = collection.IndexOf(target[i]);
            if (currentIndex < 0)
            {
                collection.Insert(i, target[i]);
            }
            else if (currentIndex != i)
            {
                collection.Move(currentIndex, i);
            }
        }
    }

    [RelayCommand]
    private void OpenEditor()
    {
        _editingId = null;
        Name = string.Empty;
        SelectedTargetKindIndex = 0;
        SelectedRuntimeKindIndex = 0;
        SelectedCredentialProfileId = null;
        Model = string.Empty;
        UseManagedWorkspace = false;
        UseMultipleProviders = false;
        WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Arguments = string.Empty;
        OnPropertyChanged(nameof(EditorTitle));
        IsEditorOpen = true;
        RefreshTargetChoices();
    }

    [RelayCommand]
    private void CancelEditor() => IsEditorOpen = false;

    [RelayCommand]
    private void Edit(CodexLaunchProfileItemViewModel? item)
    {
        if (item is null || item.Profile.UseMainDesktop)
        {
            return;
        }

        if (item.IsRunning)
        {
            _notifications.ShowWarning("Launch profile is running", "Stop this Codex session before changing its launch profile.");
            return;
        }

        var profile = item.Profile;
        _editingId = profile.Id;
        Name = profile.Name;
        SelectedTargetKindIndex = profile.TargetKind == CodexLaunchTargetKind.ApiProvider ? 1 : 0;
        SelectedRuntimeKindIndex = profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop ? 1 : 0;
        SelectedCredentialProfileId = profile.CredentialProfileId;
        Model = profile.Model ?? string.Empty;
        UseManagedWorkspace = profile.UseManagedWorkspace;
        UseMultipleProviders = profile.UseMultipleProviders;
        WorkingDirectory = profile.WorkingDirectory;
        Arguments = profile.Arguments;
        OnPropertyChanged(nameof(EditorTitle));
        IsEditorOpen = true;
        RefreshTargetChoices();
    }

    [RelayCommand]
    private void SaveProfile()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            _notifications.ShowWarning("Name required", "Enter a name for this launch profile.");
            return;
        }

        if (SelectedCredentialProfileId is not { } selectedCredentialProfileId ||
            !TargetChoices.Any(choice => choice.Id == selectedCredentialProfileId))
        {
            _notifications.ShowWarning("Credential required", "Choose an existing ChatGPT account or API provider.");
            return;
        }

        var targetKind = SelectedTargetKindIndex == 1
            ? CodexLaunchTargetKind.ApiProvider
            : CodexLaunchTargetKind.ChatGptAccount;
        var exactModel = targetKind == CodexLaunchTargetKind.ApiProvider ? Model : null;
        if (targetKind == CodexLaunchTargetKind.ApiProvider)
        {
            if (string.IsNullOrWhiteSpace(exactModel) || !string.Equals(exactModel, exactModel.Trim(), StringComparison.Ordinal))
            {
                _notifications.ShowWarning("Exact model required", "Enter the exact API model slug without leading or trailing spaces.");
                return;
            }

            var provider = _providerStore.GetById(selectedCredentialProfileId);
            var modelItem = provider?.ModelInventory?.Models.FirstOrDefault(entry =>
                string.Equals(entry.Slug, exactModel, StringComparison.Ordinal));
            if (provider is null ||
                (provider.ModelInventory is not null && (modelItem is null || !modelItem.Enabled)) ||
                (provider.ModelInventory is null && !string.Equals(provider.GetEffectiveSelectedModel(), exactModel, StringComparison.Ordinal)))
            {
                _notifications.ShowWarning("Model not available", "Choose an enabled exact model from this API provider's inventory, or use its current selected model until inventory is refreshed.");
                return;
            }
        }

        var existing = _editingId.HasValue
            ? _settings.CodexLaunchProfiles.FirstOrDefault(profile => profile.Id == _editingId.Value)
            : null;
        if (existing?.UseMainDesktop == true) return;

        var existingIndex = existing is null
            ? -1
            : _settings.CodexLaunchProfiles.FindIndex(profile => profile.Id == existing.Id);
        var saved = existing is null
            ? new CodexLaunchProfile()
            : new CodexLaunchProfile { Id = existing.Id, CreatedAt = existing.CreatedAt };
        saved.Name = Name.Trim();
        saved.TargetKind = targetKind;
        saved.RuntimeKind = SelectedRuntimeKindIndex == 1
            ? CodexLaunchRuntimeKind.Desktop
            : CodexLaunchRuntimeKind.Cli;
        saved.CredentialProfileId = selectedCredentialProfileId;
        saved.Model = exactModel;
        // Keep the legacy field only for migration; never create a new live
        // multi-writer launch against the primary Codex storage.
        saved.ShareChatsWithMainCodex = existing?.ShareChatsWithMainCodex == true;
        saved.UseManagedWorkspace = ShowManagedWorkspace && UseManagedWorkspace;
        saved.UseMultipleProviders = saved.UseManagedWorkspace && UseMultipleProviders;
        saved.WorkingDirectory = WorkingDirectory?.Trim() ?? string.Empty;
        saved.Arguments = Arguments ?? string.Empty;
        if (existingIndex >= 0)
        {
            _settings.CodexLaunchProfiles[existingIndex] = saved;
        }
        else
        {
            _settings.CodexLaunchProfiles.Add(saved);
        }

        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            if (existingIndex >= 0 && existing is not null)
            {
                _settings.CodexLaunchProfiles[existingIndex] = existing;
            }
            else
            {
                _settings.CodexLaunchProfiles.RemoveAll(profile => profile.Id == saved.Id);
            }

            _notifications.ShowError(Strings.Current.LaunchProfileSaveFailedTitle, ex.Message);
            return;
        }

        IsEditorOpen = false;
        Refresh();
        _notifications.ShowSuccess("Launch profile saved", $"'{saved.Name}' is ready to launch.");
    }

    public CodexLaunchProfileItemViewModel[] CopyDestinations(CodexLaunchProfileItemViewModel source) =>
        !source.CanCopyWorkspace ? [] : Profiles.Where(item => item.CanCopyWorkspace &&
            _launchService.CanReceiveWorkspaceCopy(source.Profile, item.Profile)).ToArray();

    public async Task CopyWorkspaceAsync(CodexLaunchProfileItemViewModel source, CodexLaunchProfileItemViewModel destination)
    {
        try
        {
            if (!CopyDestinations(source).Any(item => ReferenceEquals(item.Profile, destination.Profile)))
                throw new InvalidOperationException();
            await _launchService.CopyWorkspaceAsync(source.Profile, destination.Profile);
            _notifications.ShowSuccess(Loc.CopyWorkspaceDone, Loc.CopyWorkspaceOpen(destination.Name));
        }
        catch (Exception ex)
        {
            // SQLite, filesystem and JSON errors can contain private paths or thread data.
            _notifications.ShowError(Loc.CopyWorkspaceFailed, ex switch
            {
                NotSupportedException => Loc.CopyWorkspaceVersion,
                InvalidDataException => Loc.CopyWorkspaceUnsupported,
                IOException or UnauthorizedAccessException => Loc.CopyWorkspaceStorage,
                _ => Loc.CopyWorkspaceStop,
            });
        }
        finally { Refresh(); }
    }

    [RelayCommand]
    private async Task ToggleProfileAsync(CodexLaunchProfileItemViewModel? item)
    {
        if (item is null || item.Profile.UseMainDesktop)
        {
            return;
        }

        if (item.RunningSession is { } session)
        {
            await StopSessionAsync(session);
            return;
        }

        try
        {
            if (item.Profile.ShareChatsWithMainCodex)
            {
                _notifications.ShowError(Loc.LaunchProfileStartFailedTitle, Loc.LaunchProfileShareChatsDisabled);
                return;
            }

            await _launchService.LaunchAsync(item.Profile);
            _notifications.ShowSuccess("Codex launched", $"Started '{item.Name}' ({item.RuntimeLabel}) in its isolated profile.");
        }
        catch (CodexLaunchProfileSharingException ex)
        {
            var message = ex.Reason switch
            {
                CodexLaunchProfileSharingFailureReason.ExistingProfileData => Loc.LaunchProfileShareChatsExistingData,
                CodexLaunchProfileSharingFailureReason.WindowsLinkPermission => Loc.LaunchProfileShareChatsRequiresWindowsLinks,
                CodexLaunchProfileSharingFailureReason.MainStoragePathUnresolved => Loc.LaunchProfileShareChatsStoragePathUnknown,
                _ => ex.Message,
            };
            _notifications.ShowError(Loc.LaunchProfileStartFailedTitle, message);
        }
        catch (Exception ex)
        {
            _notifications.ShowError(Loc.LaunchProfileStartFailedTitle, ex.Message);
        }
        finally
        {
            Refresh();
        }
    }

    [RelayCommand]
    private void UseSelectedForNewChats()
    {
        var session = RunningSessions.FirstOrDefault(item => item.UseMultipleProviders);
        if (session is null || SelectedCredentialProfileId is not { } profileId ||
            _launchService is not ICodexManagedDefaultSelection selection) return;
        try
        {
            selection.SetManagedDefaultProfile(session.Id, profileId);
            _notifications.ShowInformation(Loc.LaunchProfileDefaultChanged, string.Empty);
        }
        catch (InvalidOperationException exception)
        {
            _notifications.ShowError(Loc.LaunchProfileDefaultChangeFailed, exception.Message);
        }
    }

    [RelayCommand]
    private async Task StopSessionAsync(CodexLaunchSession? session)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            if (!await ConfirmStopAsync(session.ProfileName, session.RuntimeKind))
            {
                return;
            }

            await _launchService.StopSessionAsync(session.Id);
            _notifications.ShowInformation("Codex stopped", $"Managed session '{session.ProfileName}' has stopped.");
        }
        catch (Exception ex)
        {
            _notifications.ShowError(Loc.LaunchProfileStopFailedTitle, ex.Message);
        }
        finally
        {
            Refresh();
        }
    }

    private Task<bool> ConfirmStopAsync(string profileName, CodexLaunchRuntimeKind runtimeKind)
    {
        var loc = Strings.Current;
        return _dialogs.ConfirmAsync(
            loc.LaunchStopConfirmTitle,
            loc.LaunchStopConfirmMessage(profileName, runtimeKind == CodexLaunchRuntimeKind.Cli),
            loc.LaunchStopConfirmButton,
            destructive: true);
    }

    [RelayCommand]
    private void Delete(CodexLaunchProfileItemViewModel? item)
    {
        if (item is null || item.Profile.UseMainDesktop)
        {
            return;
        }

        if (item.IsRunning)
        {
            _notifications.ShowWarning("Launch profile is running", "Stop this Codex session before removing its profile.");
            return;
        }

        var index = _settings.CodexLaunchProfiles.FindIndex(profile => profile.Id == item.Profile.Id);
        if (index < 0)
        {
            Refresh();
            return;
        }

        var removed = _settings.CodexLaunchProfiles[index];
        _settings.CodexLaunchProfiles.RemoveAt(index);
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _settings.CodexLaunchProfiles.Insert(index, removed);
            _notifications.ShowError(Strings.Current.LaunchProfileDeleteFailedTitle, ex.Message);
            return;
        }

        Refresh();
        _notifications.ShowInformation("Launch profile removed", "Its isolated Codex home and conversation history were kept on disk.");
    }

    private void RefreshTargetChoices() => RefreshTargetChoices(providerProfiles: null, providerIndexUnavailable: false);

    private void RefreshTargetChoices(
        IReadOnlyList<ApiProviderProfile>? providerProfiles,
        bool providerIndexUnavailable)
    {
        if (TargetChoices is null)
        {
            return;
        }

        var selectedId = SelectedCredentialProfileId;
        TargetChoices.Clear();
        if (SelectedTargetKindIndex == 1)
        {
            if (!providerIndexUnavailable && providerProfiles is null)
            {
                try
                {
                    providerProfiles = _providerStore.GetAll();
                    ApiProviderIndexRecoveryNotice.Clear(_notifications);
                }
                catch (CorruptApiProviderIndexException)
                {
                    providerIndexUnavailable = true;
                    ApiProviderIndexRecoveryNotice.Show(_notifications);
                }
            }

            if (providerIndexUnavailable)
            {
                ApiProviderIndexRecoveryNotice.Show(_notifications);
            }
            else
            {
                foreach (var provider in providerProfiles!.Where(provider => provider.Status == ApiProviderProfileStatus.Active))
                {
                    TargetChoices.Add(new LaunchTargetChoice(provider.Id, provider.DisplayName,
                        provider.GetEffectiveSelectedModel() ?? "No selected model"));
                }
            }
        }
        else
        {
            foreach (var account in _accountRegistry.Profiles
                         .Where(account => !string.Equals(account.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(account => account.SortOrder)
                         .ThenByDescending(account => account.CreatedAt))
            {
                TargetChoices.Add(new LaunchTargetChoice(
                    account.Id,
                    account.DisplayName,
                    account.IsActive ? "Currently active · switch away before launch" : account.AccountEmail ?? "ChatGPT account"));
            }
        }

        if (selectedId is { } existingId && TargetChoices.Any(choice => choice.Id == existingId))
        {
            SelectedCredentialProfileId = existingId;
        }
        else
        {
            SelectedCredentialProfileId = TargetChoices.FirstOrDefault()?.Id;
        }
    }

    private void OnSessionsChanged(object? sender, EventArgs e) => _dispatcher.Enqueue(Refresh);

    private void OnWarningRaised(string message) => _dispatcher.Enqueue(() =>
        _notifications.ShowWarning("Codex session warning", message));

    public void Dispose()
    {
        _launchService.SessionsChanged -= OnSessionsChanged;
        _launchService.WarningRaised -= OnWarningRaised;
    }
}
