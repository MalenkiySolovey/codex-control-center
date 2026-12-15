using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Environment;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Common.Layout;
using CodexSwitcher.Core.Common.Logging;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Common.Time;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Routing.Services;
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
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CodexSwitcher.App.Dialogs.Common;
using CodexSwitcher.App.Dialogs.Shared;
using CodexSwitcher.App.Localization;
using CodexSwitcher.App.Support;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CodexSwitcher.App.Dialogs.Providers;

/// <summary>
/// Implementation of dialogs specific to API Provider creation, editing, key rotation, thread handoff, and route switching.
/// </summary>
public sealed class ProviderDialogService : CommonDialogService, IProviderDialogService
{
    private readonly AppPaths _paths;
    private readonly CodexSwitcher.Core.Providers.Contracts.ICodexModelMetadataResolver _metadataResolver;
    private readonly IProviderCompatibilityProbeService? _probeService;
    private readonly IApiKeySecretStore? _secretStore;
    private readonly IApiModelInventoryRefreshService? _modelRefreshService;
    private readonly IApiProviderStore? _providerStore;
    private readonly AppSettings? _settings;
    private readonly ApiUsageAnalyticsDialog? _analytics;

    public ProviderDialogService(
        IDialogHost host,
        AppPaths paths,
        CodexSwitcher.Core.Providers.Contracts.ICodexModelMetadataResolver? metadataResolver = null,
        IProviderCompatibilityProbeService? probeService = null,
        IApiKeySecretStore? secretStore = null,
        IApiModelInventoryRefreshService? modelRefreshService = null,
        IApiProviderStore? providerStore = null,
        AppSettings? settings = null,
        ApiUsageAnalyticsDialog? analytics = null) : base(host)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _metadataResolver = metadataResolver ?? new CodexSwitcher.Core.Providers.Services.CodexModelMetadataResolver();
        _probeService = probeService;
        _secretStore = secretStore;
        _modelRefreshService = modelRefreshService;
        _providerStore = providerStore;
        _settings = settings;
        _analytics = analytics;
    }

    public Task ShowApiUsageAsync(Guid profileId) => _analytics?.ShowAsync(profileId) ?? Task.CompletedTask;

    public async Task<AddApiProviderResult?> PromptAddApiProviderAsync(IReadOnlyList<ProviderDescriptor> descriptors)
    {
        var panel = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };

        var providerCombo = new ComboBox
        {
            Header = _loc.ProviderLabel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var customItem = new ComboBoxItem { Content = "(Custom Responses Provider)", Tag = "custom" };
        providerCombo.Items.Add(customItem);

        foreach (var desc in descriptors)
        {
            var item = new ComboBoxItem
            {
                Content = $"{desc.DisplayName} ({desc.Id})",
                Tag = desc.Id
            };
            providerCombo.Items.Add(item);
        }

        var nicknameBox = new TextBox
        {
            Header = _loc.NameLabel,
            PlaceholderText = "Router.Cheap",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var routePoolLabelBox = new TextBox
        {
            Header = "Route Pool Label (Optional)",
            PlaceholderText = "e.g. grok-award 0.01x, grok-stable 0.11x",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var routeCombo = new ComboBox
        {
            Header = _loc.RouteLabel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };

        var baseUrlBox = new TextBox
        {
            Header = _loc.BaseUrlLabel,
            PlaceholderText = "https://api.example.com/v1",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var passwordBox = new PasswordBox
        {
            Header = _loc.ApiKeyLabel,
            PlaceholderText = "sk-...",
            IsPasswordRevealButtonEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var compatibilityInfoBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = true,
            Margin = new Thickness(0, 2, 0, 2),
        };

        var actionsPanel = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            },
            ColumnSpacing = 8,
            Margin = new Thickness(0, 2, 0, 2)
        };

        var refreshProgress = new ProgressRing
        {
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var refreshButtonText = new TextBlock
        {
            Text = _loc.RefreshModels,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        var refreshButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { refreshProgress, refreshButtonText }
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ToolTipService.SetToolTip(refreshButton, _loc.ReadOnlyDiscoveryNote);
        Grid.SetColumn(refreshButton, 0);

        var probeProgress = new ProgressRing
        {
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var probeButtonText = new TextBlock
        {
            Text = _loc.CheckCodexCompatibility,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        var probeButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { probeProgress, probeButtonText }
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ToolTipService.SetToolTip(probeButton, _loc.InferenceProbeNote);
        Grid.SetColumn(probeButton, 1);

        actionsPanel.Children.Add(refreshButton);
        actionsPanel.Children.Add(probeButton);

        var modelCombo = new ComboBox
        {
            Header = _loc.ModelLabel,
            PlaceholderText = "e.g. grok-4.6, deepseek-reasoner, gpt-5.6-sol",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEditable = true,
        };

        var errorBar = new InfoBar
        {
            IsOpen = false,
            Severity = InfoBarSeverity.Error,
            IsClosable = true,
        };

        void UpdateForSelectedDescriptor(ProviderDescriptor? desc)
        {
            routeCombo.Items.Clear();
            if (desc is not null && desc.Routes.Count > 0)
            {
                routeCombo.Visibility = desc.Routes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                foreach (var r in desc.Routes)
                {
                    routeCombo.Items.Add(new ComboBoxItem
                    {
                        Content = !string.IsNullOrWhiteSpace(r.Region) ? $"{r.DisplayName} ({r.Region})" : $"{r.DisplayName} ({r.Id})",
                        Tag = r.Id
                    });
                }
                routeCombo.SelectedIndex = 0;

                var defaultRoute = desc.Routes.FirstOrDefault(r => r.Id.Equals("primary", StringComparison.OrdinalIgnoreCase)) ?? desc.Routes[0];
                baseUrlBox.Text = defaultRoute.BaseUrl;
                nicknameBox.Text = desc.DisplayName;
                modelCombo.Text = desc.Codex.DefaultModel ?? string.Empty;
            }
            else
            {
                routeCombo.Visibility = Visibility.Collapsed;
                if (string.IsNullOrWhiteSpace(nicknameBox.Text) || descriptors.Any(d => d.DisplayName == nicknameBox.Text))
                {
                    nicknameBox.Text = string.Empty;
                }
                baseUrlBox.Text = string.Empty;
                modelCombo.Text = string.Empty;
            }
        }

        routeCombo.SelectionChanged += (_, _) =>
        {
            if (providerCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is string id)
            {
                var desc = descriptors.FirstOrDefault(d => d.Id == id);
                if (desc is not null && routeCombo.SelectedItem is ComboBoxItem rcbi && rcbi.Tag is string routeId)
                {
                    var route = desc.Routes.FirstOrDefault(r => r.Id == routeId);
                    if (route is not null)
                    {
                        baseUrlBox.Text = route.BaseUrl;
                    }
                }
            }
        };

        providerCombo.SelectionChanged += (_, _) =>
        {
            if (providerCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is string id)
            {
                var desc = descriptors.FirstOrDefault(d => d.Id == id);
                UpdateForSelectedDescriptor(desc);
            }
        };

        if (descriptors.Count > 0)
        {
            providerCombo.SelectedIndex = 1;
        }
        else
        {
            providerCombo.SelectedIndex = 0;
        }

        string GetSelectedModelString()
        {
            var txt = modelCombo.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(txt)) return txt;
            if (modelCombo.SelectedItem is ComboBoxItem cbi && cbi.Content is string s) return s.Trim();
            return string.Empty;
        }

        CodexCompatibilityLevel probedCompatibilityLevel = CodexCompatibilityLevel.Unknown;
        ProviderProbeReport? probedReport = null;
        List<string>? discoveredModelsList = null;

        refreshButton.Click += (_, _) =>
        {
            // A draft has no persisted profile ID or secure-key owner yet.
            // Its first real refresh therefore must occur after Save, through
            // the same persisted use case used by the card and Edit dialog.
            compatibilityInfoBar.Severity = InfoBarSeverity.Informational;
            compatibilityInfoBar.Title = "Save before refreshing models";
            compatibilityInfoBar.Message = "Save this API profile first, then use Refresh models. Refresh always uses the persisted profile and secure credential through one shared GET /models operation.";
            compatibilityInfoBar.IsOpen = true;
        };

        probeButton.Click += async (_, _) =>
        {
            var url = baseUrlBox.Text?.Trim();
            var key = passwordBox.Password?.Trim();
            var currentModel = GetSelectedModelString();
            if (string.IsNullOrWhiteSpace(currentModel)) currentModel = "gpt-5.6-sol";

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                compatibilityInfoBar.Title = "Base URL Required";
                compatibilityInfoBar.Message = "Please specify a valid absolute Base URL before probing.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Warning;
                compatibilityInfoBar.Title = "API Key Required";
                compatibilityInfoBar.Message = "Please enter an API Key to run compatibility qualification.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            probeButton.IsEnabled = false;
            probeProgress.Visibility = Visibility.Visible;
            probeProgress.IsActive = true;
            probeButtonText.Text = _loc.CheckingCompatibility;
            compatibilityInfoBar.IsOpen = false;

            try
            {
                if (_probeService != null)
                {
                    var report = await _probeService.ProbeCompatibilityAsync(url, key, currentModel);
                    probedReport = report;
                    probedCompatibilityLevel = report.CompatibilityLevel;

                    if (report.DiscoveredModelIds != null && report.DiscoveredModelIds.Count > 0)
                    {
                        discoveredModelsList = report.DiscoveredModelIds;
                        var prevModel = GetSelectedModelString();
                        modelCombo.Items.Clear();
                        foreach (var model in report.DiscoveredModelIds)
                        {
                            modelCombo.Items.Add(new ComboBoxItem { Content = model });
                        }
                        if (!string.IsNullOrWhiteSpace(prevModel))
                        {
                            modelCombo.Text = prevModel;
                        }
                        else
                        {
                            modelCombo.SelectedIndex = 0;
                        }
                    }

                    switch (report.CompatibilityLevel)
                    {
                        case CodexCompatibilityLevel.CodexCompatible:
                            compatibilityInfoBar.Severity = InfoBarSeverity.Success;
                            compatibilityInfoBar.Title = "Codex Compatible";
                            var searchNote = report.HostedSearchSupport.State == CapabilityEvidenceState.ProbeFailed
                                ? " (Provider-hosted web_search unsupported; standard function calling active)"
                                : "";
                            compatibilityInfoBar.Message = "Endpoint verified compatible with OpenAI Codex (/responses passed)." +
                                searchNote +
                                (!string.IsNullOrWhiteSpace(report.DiagnosticSummary) ? $" {report.DiagnosticSummary}" : "");
                            break;
                        case CodexCompatibilityLevel.PartiallyCompatible:
                            compatibilityInfoBar.Severity = InfoBarSeverity.Warning;
                            compatibilityInfoBar.Title = "Partially Compatible";
                            compatibilityInfoBar.Message = "Responses endpoint responded, but CLI smoke test or proprietary namespace tools had issues." +
                                (!string.IsNullOrWhiteSpace(report.DiagnosticSummary) ? $" {report.DiagnosticSummary}" : "");
                            break;
                        case CodexCompatibilityLevel.NotCompatible:
                            compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                            compatibilityInfoBar.Title = "Not Compatible with Codex";
                            compatibilityInfoBar.Message = "Not compatible with Codex: /responses is not supported. Codex Switchboard requires wire_api = 'responses'." +
                                (!string.IsNullOrWhiteSpace(report.DiagnosticSummary) ? $" {report.DiagnosticSummary}" : "");
                            break;
                        default:
                            compatibilityInfoBar.Severity = InfoBarSeverity.Informational;
                            compatibilityInfoBar.Title = "Qualification Incomplete";
                            compatibilityInfoBar.Message = report.DiagnosticSummary ?? "Probe completed.";
                            break;
                    }
                    compatibilityInfoBar.IsOpen = true;
                }
            }
            catch (Exception ex)
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                compatibilityInfoBar.Title = "Probe Failed";
                compatibilityInfoBar.Message = ex.Message;
                compatibilityInfoBar.IsOpen = true;
            }
            finally
            {
                probeButton.IsEnabled = true;
                probeProgress.Visibility = Visibility.Collapsed;
                probeProgress.IsActive = false;
                probeButtonText.Text = _loc.CheckCodexCompatibility;
            }
        };

        panel.Children.Add(errorBar);
        panel.Children.Add(providerCombo);
        panel.Children.Add(nicknameBox);
        panel.Children.Add(routePoolLabelBox);
        panel.Children.Add(routeCombo);
        panel.Children.Add(baseUrlBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(actionsPanel);
        panel.Children.Add(compatibilityInfoBar);
        panel.Children.Add(modelCombo);

        var advanced = new ApiProviderAdvancedSettingsControlGroup(null, null, _loc, _metadataResolver);
        advanced.AttachTo(panel, editModelDefaults: false);

        modelCombo.SelectionChanged += (_, _) => advanced.UpdateModelContextHint(GetSelectedModelString());
        modelCombo.TextSubmitted += (_, _) => advanced.UpdateModelContextHint(GetSelectedModelString());
        advanced.UpdateModelContextHint(GetSelectedModelString());

        var editor = new ProviderEditorDialog(
            Host.OwnerWindow,
            _loc.ProviderDialogTitle,
            panel,
            GlobalSwitchUi.IsEnabled ? _loc.SaveAndSwitch : _loc.Save,
            _loc.Cancel,
            GlobalSwitchUi.IsEnabled ? _loc.SaveOnly : null);

        bool isPrimary = false;
        CodexModelOverrides? extractedModel = null;
        ApiProviderTransportOverrides? extractedTransport = null;

        void ShowGeneralValidation(string message)
        {
            errorBar.Title = message;
            errorBar.IsOpen = true;
            errorBar.StartBringIntoView();
        }

        bool ValidateAndExtract(ProviderEditorAction action)
        {
            var key = passwordBox.Password?.Trim();
            var name = nicknameBox.Text?.Trim();
            var url = baseUrlBox.Text?.Trim();
            var selModel = GetSelectedModelString();

            if (string.IsNullOrWhiteSpace(key))
            {
                ShowGeneralValidation(_loc.ApiKeyRequired);
                return false;
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                ShowGeneralValidation("Name is required.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                ShowGeneralValidation("Valid Base URL is required.");
                return false;
            }

            var (m, t, err) = advanced.ValidateAndExtract(_loc, selModel);
            if (err != null)
            {
                ShowGeneralValidation(err);
                return false;
            }

            errorBar.IsOpen = false;
            extractedModel = m;
            extractedTransport = t;
            isPrimary = action == ProviderEditorAction.Primary;
            return true;
        }

        try
        {
            var result = await editor.ShowAsync(ValidateAndExtract);
            if (result is ProviderEditorAction.Primary or ProviderEditorAction.Secondary)
            {
                var key = passwordBox.Password?.Trim() ?? string.Empty;
                var selectedTag = (providerCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom";
                var selectedRouteTag = (routeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "primary";

                return new AddApiProviderResult
                {
                    CatalogProviderId = selectedTag,
                    Nickname = nicknameBox.Text.Trim(),
                    ApiKey = key,
                    BaseUrl = baseUrlBox.Text.Trim(),
                    SelectedRouteId = selectedRouteTag,
                    SelectedModel = GetSelectedModelString(),
                    ModelOverrides = extractedModel,
                    TransportOverrides = extractedTransport,
                    RoutePoolLabel = string.IsNullOrWhiteSpace(routePoolLabelBox.Text) ? null : routePoolLabelBox.Text.Trim(),
                    ProviderPresetId = selectedTag != "custom" ? selectedTag : null,
                    DiscoveredModels = discoveredModelsList,
                    CompatibilityLevel = probedCompatibilityLevel,
                    LastProbeReport = probedReport,
                    SaveAndSwitch = GlobalSwitchUi.IsEnabled && isPrimary,
                };
            }
            return null;
        }
        finally
        {
            passwordBox.Password = string.Empty;
        }
    }

    public async Task<EditApiProviderResult?> PromptEditApiProviderAsync(ApiProviderProfile profile, ProviderDescriptor? descriptor)
    {
        var panel = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };

        var nicknameBox = new TextBox
        {
            Header = _loc.NameLabel,
            Text = profile.Nickname,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var routePoolLabelBox = new TextBox
        {
            Header = _loc.RoutePoolLabelOptional,
            PlaceholderText = _loc.RoutePoolLabelPlaceholder,
            Text = profile.RoutePoolLabel ?? string.Empty,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var routeCombo = new ComboBox
        {
            Header = _loc.RouteLabel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };

        var baseUrlBox = new TextBox
        {
            Header = _loc.BaseUrlLabel,
            Text = profile.BaseUrl,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        if (descriptor is not null && descriptor.Routes.Count > 0)
        {
            routeCombo.Visibility = descriptor.Routes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var r in descriptor.Routes)
            {
                routeCombo.Items.Add(new ComboBoxItem
                {
                    Content = !string.IsNullOrWhiteSpace(r.Region) ? $"{r.DisplayName} ({r.Region})" : $"{r.DisplayName} ({r.Id})",
                    Tag = r.Id,
                    IsSelected = r.Id.Equals(profile.SelectedRouteId, StringComparison.OrdinalIgnoreCase)
                });
            }
            if (routeCombo.SelectedIndex < 0) routeCombo.SelectedIndex = 0;

            routeCombo.SelectionChanged += (_, _) =>
            {
                if (routeCombo.SelectedItem is ComboBoxItem rcbi && rcbi.Tag is string routeId)
                {
                    var route = descriptor.Routes.FirstOrDefault(r => r.Id == routeId);
                    if (route is not null)
                    {
                        baseUrlBox.Text = route.BaseUrl;
                    }
                }
            };
        }

        var passwordBox = new PasswordBox
        {
            Header = _loc.ApiKeyLabel,
            PlaceholderText = profile.KeyPreview,
            IsPasswordRevealButtonEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var passwordHint = new TextBlock
        {
            Text = _loc.ApiKeyKeepCurrentHint,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.72,
        };

        var compatibilityInfoBar = new InfoBar
        {
            IsOpen = profile.CompatibilityLevel != CodexCompatibilityLevel.Unknown,
            IsClosable = true,
            Margin = new Thickness(0, 2, 0, 2),
        };

        if (profile.CompatibilityLevel != CodexCompatibilityLevel.Unknown)
        {
            compatibilityInfoBar.Severity = profile.CompatibilityLevel switch
            {
                CodexCompatibilityLevel.CodexCompatible => InfoBarSeverity.Success,
                CodexCompatibilityLevel.PartiallyCompatible => InfoBarSeverity.Warning,
                _ => InfoBarSeverity.Error
            };
            compatibilityInfoBar.Title = profile.CompatibilityLevel switch
            {
                CodexCompatibilityLevel.CodexCompatible => "Codex Compatible",
                CodexCompatibilityLevel.PartiallyCompatible => "Partially Compatible",
                _ => "Not Compatible with Codex"
            };
            compatibilityInfoBar.Message = profile.LastProbeReport?.DiagnosticSummary ?? "Previously qualified";
        }

        var compatibilityConsentInfoBar = new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Title = "Full compatibility check",
            Message = "This check may send requests beyond GET /models, including inference, streaming, tool, and Codex smoke-test requests. It can consume provider quota. Nothing is sent until you choose Run compatibility check.",
        };
        var consentProgress = new ProgressRing
        {
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var consentRunButtonText = new TextBlock { Text = "Run compatibility check" };
        var consentRunButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { consentProgress, consentRunButtonText }
            },
        };
        var consentCancelButton = new Button { Content = _loc.Cancel };
        var consentActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        consentActions.Children.Add(consentCancelButton);
        consentActions.Children.Add(consentRunButton);
        var compatibilityConsentPanel = new StackPanel
        {
            Spacing = 8,
            Visibility = Visibility.Collapsed,
        };
        compatibilityConsentPanel.Children.Add(compatibilityConsentInfoBar);
        compatibilityConsentPanel.Children.Add(consentActions);
        var isCompatibilityProbeRunning = false;

        var actionsPanel = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
            },
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
            },
            RowSpacing = 8,
            Margin = new Thickness(0, 2, 0, 2)
        };

        var refreshProgress = new ProgressRing
        {
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var refreshButtonText = new TextBlock
        {
            Text = _loc.RefreshModels,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
        };
        var refreshButtonContent = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
            },
            ColumnSpacing = 6,
        };
        Grid.SetColumn(refreshProgress, 0);
        Grid.SetColumn(refreshButtonText, 1);
        refreshButtonContent.Children.Add(refreshProgress);
        refreshButtonContent.Children.Add(refreshButtonText);
        var refreshButton = new Button
        {
            Content = refreshButtonContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0,
        };
        ToolTipService.SetToolTip(refreshButton, _loc.ReadOnlyDiscoveryNote);
        Grid.SetColumn(refreshButton, 0);

        var probeProgress = new ProgressRing
        {
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var probeButtonText = new TextBlock
        {
            Text = _loc.CheckCodexCompatibility,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
        };
        var probeButtonContent = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
            },
            ColumnSpacing = 6,
        };
        Grid.SetColumn(probeProgress, 0);
        Grid.SetColumn(probeButtonText, 1);
        probeButtonContent.Children.Add(probeProgress);
        probeButtonContent.Children.Add(probeButtonText);
        var probeButton = new Button
        {
            Content = probeButtonContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0,
        };
        ToolTipService.SetToolTip(probeButton, _loc.InferenceProbeNote);
        Grid.SetRow(probeButton, 1);

        actionsPanel.Children.Add(refreshButton);
        actionsPanel.Children.Add(probeButton);

        profile.NormalizeSelectedModel();
        var workingInventory = CloneInventory(profile.ModelInventory);
        if (workingInventory.Models.Count == 0 && profile.DiscoveredModels is { Count: > 0 })
        {
            workingInventory.MergeDiscoveredModels(profile.DiscoveredModels);
        }
        var inventoryBaseline = CloneInventory(workingInventory);

        var errorBar = new InfoBar
        {
            IsOpen = false,
            Severity = InfoBarSeverity.Error,
            IsClosable = true,
        };

        string GetSelectedModelString()
        {
            return workingInventory.SelectedModel ?? string.Empty;
        }

        CodexCompatibilityLevel probedCompatibilityLevel = profile.CompatibilityLevel;
        ProviderProbeReport? probedReport = profile.LastProbeReport;
        List<string>? discoveredModelsList = profile.DiscoveredModels;

        // Manage Models is the only owner of SelectedModel/default selection.
        // Its stable row controls stay in the ListView while search and edits
        // only change row visibility/state, preserving the current viewport.
        var inventoryFilterBox = new TextBox
        {
            PlaceholderText = _loc.SearchModels,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var invertVisibleButton = new Button
        {
            Content = _loc.InvertFilteredModels,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        ToolTipService.SetToolTip(invertVisibleButton, _loc.InvertFilteredModelsTooltip);
        var manualModelBox = new TextBox
        {
            PlaceholderText = _loc.ExactModelSlugPlaceholder,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var addManualButton = new Button
        {
            Content = new TextBlock
            {
                Text = _loc.AddManualModel,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 196,
            Width = 196,
        };
        var inventoryCountText = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
        };
        var defaultValidationBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Severity = InfoBarSeverity.Error,
            Message = "Select an enabled default model before saving.",
        };
        var inventoryList = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            MaxHeight = 250,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        var inventoryRows = new Dictionary<string, (ListViewItem Item, CheckBox EnabledCheck, TextBlock NameText, TextBlock DetailsText, Button DefaultButton)>(StringComparer.Ordinal);
        ApiProviderAdvancedSettingsControlGroup? advancedSettings = null;
        var reasoningTitle = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var imageCapability = new ComboBox { Header = _loc.ModelImageCapability };
        imageCapability.Items.Add(_loc.ModelImageAuto);
        imageCapability.Items.Add(_loc.ModelImageSupported);
        imageCapability.Items.Add(_loc.ModelImageUnsupported);
        var effortList = new TextBox { Header = _loc.ModelReasoningSupported, MaxLength = 512 };
        var effortDefault = new TextBox { Header = _loc.ModelReasoningDefault, MaxLength = 48 };
        var ultraWireEffort = new TextBox { Header = _loc.ModelReasoningUltraWireEffort, MaxLength = 48 };
        var effortNotice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var saveEfforts = new Button { Content = _loc.ModelReasoningApply };
        var resetEfforts = new Button { Content = _loc.ModelReasoningReset };
        var effortActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        effortActions.Children.Add(saveEfforts);
        effortActions.Children.Add(resetEfforts);
        var reasoningEditor = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        reasoningEditor.Children.Add(reasoningTitle);
        reasoningEditor.Children.Add(imageCapability);
        reasoningEditor.Children.Add(effortList);
        reasoningEditor.Children.Add(effortDefault);
        reasoningEditor.Children.Add(ultraWireEffort);
        reasoningEditor.Children.Add(effortNotice);
        reasoningEditor.Children.Add(effortActions);
        string? reasoningEditorSlug = null;
        var applyingImageSelection = false;
        imageCapability.SelectionChanged += (_, _) =>
        {
            if (applyingImageSelection || imageCapability.SelectedIndex < 0) return;
            var entry = workingInventory.Models.FirstOrDefault(model => model.Slug == reasoningEditorSlug);
            if (entry is null) return;
            entry.UserVision = imageCapability.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        };

        void EditReasoning(string slug)
        {
            var entry = workingInventory.Models.FirstOrDefault(model => model.Slug == slug);
            if (entry is null) return;
            reasoningEditorSlug = slug;
            applyingImageSelection = true;
            imageCapability.SelectedIndex = entry.UserVision switch { true => 1, false => 2, _ => 0 };
            applyingImageSelection = false;
            var choice = entry.UserReasoning ?? entry.ObservedReasoning;
            reasoningTitle.Text = entry.DisplayName ?? slug;
            effortList.Text = choice is null ? string.Empty : string.Join(", ", choice.SupportedEfforts);
            effortDefault.Text = choice?.DefaultEffort ?? string.Empty;
            ultraWireEffort.Text = entry.NativeUltraReasoning?.WireEffort ?? string.Empty;
            effortNotice.Text = entry.UserReasoning is null
                ? choice?.Evidence.Source ?? _loc.ModelReasoningUnknown : _loc.ModelReasoningUser;
            resetEfforts.IsEnabled = entry.UserReasoning is not null || entry.NativeUltraReasoning is not null;
            reasoningEditor.Visibility = Visibility.Visible;
            reasoningEditor.StartBringIntoView();
            effortList.Focus(FocusState.Programmatic);
        }

        resetEfforts.Click += (_, _) =>
        {
            var entry = workingInventory.Models.FirstOrDefault(model => model.Slug == reasoningEditorSlug);
            if (entry is null) return;
            entry.UserReasoning = null;
            entry.NativeUltraReasoning = null;
            reasoningEditor.Visibility = Visibility.Collapsed;
            RenderInventory();
        };

        saveEfforts.Click += (_, _) =>
        {
            var entry = workingInventory.Models.FirstOrDefault(model => model.Slug == reasoningEditorSlug);
            if (entry is null) return;
            var listed = effortList.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var requestedDefault = effortDefault.Text.Trim();
            var choice = Llm.ProviderKit.Models.ModelReasoningCapabilities.FromObservation(listed, requestedDefault,
                new(Llm.ProviderKit.Models.ModelCapabilityEvidenceState.Declared, "user", DateTimeOffset.UtcNow));
            if ((listed.Length > 0 && choice is null) ||
                (requestedDefault.Length > 0 && choice?.DefaultEffort is null))
            {
                effortNotice.Text = _loc.ModelReasoningInvalid;
                return;
            }

            var listsUltra = choice?.SupportedEfforts.Contains("ultra", StringComparer.Ordinal) == true;
            var wireEffort = ultraWireEffort.Text.Trim();
            if (listsUltra && (wireEffort is "ultra" or "persistent" ||
                    choice?.SupportedEfforts.Contains(wireEffort, StringComparer.Ordinal) != true) ||
                entry.ObservedReasoning is { } observed && choice is not null && choice.SupportedEfforts.Any(effort =>
                    effort != "ultra" && !observed.SupportedEfforts.Contains(effort, StringComparer.Ordinal)))
            {
                effortNotice.Text = _loc.ModelReasoningConflict;
                return;
            }

            entry.UserReasoning = choice;
            entry.NativeUltraReasoning = listsUltra ? new(entry.NativeUltraReasoning?.MultiAgentVersion ?? "v2", wireEffort) : null;
            reasoningEditor.Visibility = Visibility.Collapsed;
            RenderInventory();
        };

        List<ApiProviderModelItem> GetFilteredModels()
        {
            var filter = inventoryFilterBox.Text?.Trim() ?? string.Empty;
            return workingInventory.Models
                .Where(entry => string.IsNullOrWhiteSpace(filter) ||
                    entry.Slug.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    (entry.DisplayName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                .DistinctBy(entry => entry.Slug, StringComparer.Ordinal)
                .ToList();
        }

        void SetModelEnabled(string slug, bool enabled)
        {
            var entry = workingInventory.Models.FirstOrDefault(model =>
                string.Equals(model.Slug, slug, StringComparison.Ordinal));
            if (entry is null || entry.Enabled == enabled) return;

            entry.Enabled = enabled;
            if (!enabled && string.Equals(workingInventory.SelectedModel, slug, StringComparison.Ordinal))
            {
                // Never silently replace a disabled default. The user must
                // explicitly choose another enabled row before saving.
                workingInventory.SelectedModel = null;
            }

            RenderInventory();
            advancedSettings?.UpdateModelContextHint(GetSelectedModelString());
        }

        void AddInventoryRow(string slug)
        {
            var row = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto },
                },
                ColumnSpacing = 8,
                Padding = new Thickness(4, 5, 4, 5),
            };

            var enabledCheck = new CheckBox
            {
                Content = "Enabled",
                VerticalAlignment = VerticalAlignment.Center,
            };
            enabledCheck.Checked += (_, _) => SetModelEnabled(slug, true);
            enabledCheck.Unchecked += (_, _) => SetModelEnabled(slug, false);
            Grid.SetColumn(enabledCheck, 0);
            row.Children.Add(enabledCheck);

            var details = new StackPanel { Spacing = 1 };
            var nameText = new TextBlock
            {
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            var detailsText = new TextBlock
            {
                FontSize = 11,
                Opacity = 0.68,
                TextWrapping = TextWrapping.Wrap,
            };
            details.Children.Add(nameText);
            details.Children.Add(detailsText);
            Grid.SetColumn(details, 1);
            row.Children.Add(details);

            var setDefault = new Button
            {
                Padding = new Thickness(8, 3, 8, 3),
                MinWidth = 128,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(setDefault, "Set this model as the default.");
            setDefault.Click += (_, _) =>
            {
                var entry = workingInventory.Models.FirstOrDefault(model =>
                    string.Equals(model.Slug, slug, StringComparison.Ordinal));
                if (entry is null || !entry.Enabled) return;

                workingInventory.SelectedModel = slug;
                RenderInventory();
                advancedSettings?.UpdateModelContextHint(GetSelectedModelString());
            };
            var editReasoning = new Button { Content = _loc.ModelReasoningEdit, VerticalAlignment = VerticalAlignment.Center };
            editReasoning.Click += (_, _) => EditReasoning(slug);
            var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            commands.Children.Add(editReasoning);
            commands.Children.Add(setDefault);
            Grid.SetColumn(commands, 2);
            row.Children.Add(commands);

            var item = new ListViewItem
            {
                Content = row,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            inventoryList.Items.Add(item);
            inventoryRows[slug] = (item, enabledCheck, nameText, detailsText, setDefault);
        }

        void RenderInventory()
        {
            foreach (var entry in workingInventory.Models.DistinctBy(model => model.Slug, StringComparer.Ordinal))
            {
                if (!inventoryRows.ContainsKey(entry.Slug)) AddInventoryRow(entry.Slug);
            }

            var visibleSlugs = GetFilteredModels()
                .Select(entry => entry.Slug)
                .ToHashSet(StringComparer.Ordinal);
            invertVisibleButton.IsEnabled = visibleSlugs.Count > 0;

            var reported = workingInventory.Models.Count(entry => entry.Availability == ModelAvailability.Reported);
            var enabled = workingInventory.Models.Count(entry => entry.Enabled);
            var selectedModel = GetSelectedModelString();
            var defaultText = string.IsNullOrWhiteSpace(selectedModel) ? "Default: not selected" : $"Default: {selectedModel}";
            inventoryCountText.Text = $"{reported} reported · {enabled} enabled · {workingInventory.Models.Count} inventory entries · {defaultText}";
            if (!string.IsNullOrWhiteSpace(selectedModel) && workingInventory.Models.Any(entry =>
                    entry.Enabled && string.Equals(entry.Slug, selectedModel, StringComparison.Ordinal)))
            {
                defaultValidationBar.IsOpen = false;
            }

            foreach (var (slug, controls) in inventoryRows)
            {
                var entry = workingInventory.Models.FirstOrDefault(model =>
                    string.Equals(model.Slug, slug, StringComparison.Ordinal));
                controls.Item.Visibility = entry is not null && visibleSlugs.Contains(slug)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                if (entry is null) continue;

                controls.EnabledCheck.IsChecked = entry.Enabled;
                controls.NameText.Text = entry.DisplayName ?? entry.Slug;
                controls.DetailsText.Text = $"{entry.Slug} · {entry.DiscoverySource} · {entry.Availability}";
                var reasoning = entry.UserReasoning ?? entry.ObservedReasoning;
                controls.DetailsText.Text += reasoning is null
                    ? $"\n{_loc.ModelReasoningUnknown}"
                    : $"\n{string.Join(", ", reasoning.SupportedEfforts)} · {reasoning.DefaultEffort ?? "—"} · " +
                        (entry.UserReasoning is null ? reasoning.Evidence.Source : _loc.ModelReasoningUser);
                var isSelected = string.Equals(entry.Slug, workingInventory.SelectedModel, StringComparison.Ordinal);
                controls.DefaultButton.Content = isSelected ? "Default" : "Set default";
                controls.DefaultButton.IsEnabled = entry.Enabled && !isSelected;
            }

            var current = workingInventory.Models.FirstOrDefault(model => model.Slug == selectedModel);
            advancedSettings?.SetModelReasoningChoices(current?.UserReasoning?.SupportedEfforts ??
                current?.ObservedReasoning?.SupportedEfforts ?? []);
        }

        inventoryFilterBox.TextChanged += (_, _) => RenderInventory();
        invertVisibleButton.Click += (_, _) =>
        {
            // GetFilteredModels covers the entire matching inventory, not just
            // the realized/on-screen ListView rows; non-matching rows stay as-is.
            foreach (var entry in GetFilteredModels()) entry.Enabled = !entry.Enabled;
            if (!string.IsNullOrWhiteSpace(workingInventory.SelectedModel) &&
                !workingInventory.Models.Any(entry =>
                    entry.Enabled && string.Equals(entry.Slug, workingInventory.SelectedModel, StringComparison.Ordinal)))
            {
                workingInventory.SelectedModel = null;
            }

            RenderInventory();
            advancedSettings?.UpdateModelContextHint(GetSelectedModelString());
        };
        addManualButton.Click += (_, _) =>
        {
            var manualSlug = manualModelBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(manualSlug))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Warning;
                compatibilityInfoBar.Title = "Model slug required";
                compatibilityInfoBar.Message = "Enter the exact model slug to add it manually.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            var existing = workingInventory.Models.FirstOrDefault(entry =>
                string.Equals(entry.Slug, manualSlug, StringComparison.Ordinal));
            if (existing is null)
            {
                workingInventory.Models.Add(new ApiProviderModelItem
                {
                    Slug = manualSlug,
                    DisplayName = ModelDisplayName.FromSlug(manualSlug),
                    Enabled = true,
                    DiscoverySource = ModelDiscoverySource.Manual,
                    Availability = ModelAvailability.Unknown,
                });
            }
            else
            {
                existing.Enabled = true;
                if (existing.DiscoverySource != ModelDiscoverySource.Manual)
                {
                    existing.DiscoverySource = ModelDiscoverySource.Mixed;
                }
            }

            manualModelBox.Text = string.Empty;
            RenderInventory();
        };

        var manualModelPanel = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto },
            },
            ColumnSpacing = 8,
        };
        Grid.SetColumn(manualModelBox, 0);
        Grid.SetColumn(addManualButton, 1);
        manualModelPanel.Children.Add(manualModelBox);
        manualModelPanel.Children.Add(addManualButton);

        var inventoryDescription = new TextBlock
        {
            Text = _loc.ManageModelsDescription,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.74,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var inventoryPanel = new StackPanel { Spacing = 8, Padding = new Thickness(2) };
        inventoryPanel.Children.Add(inventoryDescription);
        inventoryPanel.Children.Add(inventoryFilterBox);
        inventoryPanel.Children.Add(invertVisibleButton);
        inventoryPanel.Children.Add(manualModelPanel);
        inventoryPanel.Children.Add(inventoryCountText);
        inventoryPanel.Children.Add(defaultValidationBar);
        inventoryPanel.Children.Add(inventoryList);
        inventoryPanel.Children.Add(reasoningEditor);
        var inventoryExpander = new Expander
        {
            Header = _loc.ManageModels,
            Content = inventoryPanel,
            IsExpanded = workingInventory.Models.Count > 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };

        void ShowGeneralValidation(string message)
        {
            errorBar.Title = message;
            errorBar.IsOpen = true;
            errorBar.StartBringIntoView();
        }

        void ShowDefaultValidation()
        {
            defaultValidationBar.IsOpen = true;
            inventoryExpander.IsExpanded = true;
            defaultValidationBar.StartBringIntoView();
            inventoryFilterBox.Focus(FocusState.Programmatic);
        }

        RenderInventory();

        refreshButton.Click += async (_, _) =>
        {
            var enteredKey = passwordBox.Password?.Trim();
            if (!string.IsNullOrWhiteSpace(enteredKey) ||
                !string.Equals(baseUrlBox.Text?.Trim(), profile.BaseUrl, StringComparison.Ordinal))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Informational;
                compatibilityInfoBar.Title = "Save configuration changes first";
                compatibilityInfoBar.Message = "Refresh models deliberately uses the persisted profile and secure credential. Save the edited endpoint or key, then refresh from this dialog or the provider card.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            if (_modelRefreshService is null || _providerStore is null)
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                compatibilityInfoBar.Title = "Refresh unavailable";
                compatibilityInfoBar.Message = "The shared model-refresh service is not available.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            refreshButton.IsEnabled = false;
            refreshProgress.Visibility = Visibility.Visible;
            refreshProgress.IsActive = true;
            refreshButtonText.Text = _loc.RefreshingModels;
            compatibilityInfoBar.IsOpen = false;

            long requestGeneration = 0;
            try
            {
                var progress = new Progress<string>(message =>
                {
                    var latest = _modelRefreshService.GetLatestResult(profile.Id);
                    if (requestGeneration > 0 && latest?.RequestGeneration == requestGeneration &&
                        latest.Outcome == ModelInventoryRefreshOutcome.Refreshing)
                    {
                        refreshButtonText.Text = message;
                    }
                });
                var options = _settings is null
                    ? new RefreshModelsOptions(
                        Progress: progress,
                        RequestStarted: generation => requestGeneration = generation)
                    : new RefreshModelsOptions(
                        SwitchExecutionOptions.From(_settings),
                        progress,
                        generation => requestGeneration = generation);
                var refreshTask = _modelRefreshService.RefreshAsync(profile.Id, options);
                var result = await refreshTask;
                var latestResult = _modelRefreshService.GetLatestResult(profile.Id);
                if (requestGeneration > 0 &&
                    (result.RequestGeneration != requestGeneration ||
                     latestResult is null ||
                     latestResult.RequestGeneration != requestGeneration ||
                     latestResult.Outcome == ModelInventoryRefreshOutcome.Refreshing))
                {
                    return;
                }

                if (result.Succeeded && _providerStore.GetById(profile.Id) is { } persisted)
                {
                    persisted.NormalizeSelectedModel();
                    ApplyPersistedInventory(persisted);

                    compatibilityInfoBar.Severity = InfoBarSeverity.Success;
                    compatibilityInfoBar.Title = _loc.ModelsRefreshed;
                    compatibilityInfoBar.Message = _loc.ModelsRefreshedMessage(result.ModelsReportedCount);
                    compatibilityInfoBar.IsOpen = true;
                    errorBar.IsOpen = false;
                }
                else
                {
                    compatibilityInfoBar.Severity = InfoBarSeverity.Warning;
                    compatibilityInfoBar.Title = _loc.ModelRefreshIncompleteTitle;
                    compatibilityInfoBar.Message = result.ErrorMessageSanitized ?? _loc.ModelRefreshIncompleteMessage;
                    compatibilityInfoBar.IsOpen = true;
                }
            }
            catch (Exception)
            {
                var latestResult = _modelRefreshService.GetLatestResult(profile.Id);
                if (requestGeneration <= 0 || latestResult is null || latestResult.RequestGeneration <= requestGeneration)
                {
                    compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                    compatibilityInfoBar.Title = _loc.ModelRefreshFailedTitle;
                    compatibilityInfoBar.Message = _loc.ModelRefreshFailedMessage;
                    compatibilityInfoBar.IsOpen = true;
                }
            }
            finally
            {
                refreshButton.IsEnabled = true;
                refreshProgress.Visibility = Visibility.Collapsed;
                refreshProgress.IsActive = false;
                refreshButtonText.Text = _loc.RefreshModels;
            }
        };

        probeButton.Click += (_, _) =>
        {
            if (isCompatibilityProbeRunning) return;
            compatibilityInfoBar.IsOpen = false;
            consentRunButton.IsEnabled = true;
            consentCancelButton.IsEnabled = true;
            consentProgress.IsActive = false;
            consentProgress.Visibility = Visibility.Collapsed;
            consentRunButtonText.Text = "Run compatibility check";
            compatibilityConsentPanel.Visibility = Visibility.Visible;
        };

        consentCancelButton.Click += (_, _) =>
        {
            if (isCompatibilityProbeRunning) return;
            compatibilityConsentPanel.Visibility = Visibility.Collapsed;
        };

        consentRunButton.Click += async (_, _) =>
        {
            if (isCompatibilityProbeRunning) return;

            var url = baseUrlBox.Text?.Trim();
            var enteredKey = passwordBox.Password?.Trim();
            var key = !string.IsNullOrWhiteSpace(enteredKey) ? enteredKey : (_secretStore != null ? _secretStore.GetApiKey(profile.EndpointId ?? profile.Id) : null);
            var currentModel = GetSelectedModelString();
            if (string.IsNullOrWhiteSpace(currentModel)) currentModel = "gpt-5.6-sol";

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                compatibilityInfoBar.Title = "Base URL Required";
                compatibilityInfoBar.Message = "Please specify a valid absolute Base URL before probing.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Warning;
                compatibilityInfoBar.Title = "API Key Required";
                compatibilityInfoBar.Message = "Please enter an API Key to run compatibility qualification.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            if (_probeService is null)
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                compatibilityInfoBar.Title = "Compatibility check unavailable";
                compatibilityInfoBar.Message = "The compatibility probe service is not available.";
                compatibilityInfoBar.IsOpen = true;
                return;
            }

            isCompatibilityProbeRunning = true;
            probeButton.IsEnabled = false;
            consentRunButton.IsEnabled = false;
            consentCancelButton.IsEnabled = false;
            consentProgress.Visibility = Visibility.Visible;
            consentProgress.IsActive = true;
            consentRunButtonText.Text = _loc.CheckingCompatibility;
            compatibilityInfoBar.IsOpen = false;

            try
            {
                var report = await _probeService.ProbeCompatibilityAsync(url, key, currentModel);
                probedReport = report;
                probedCompatibilityLevel = report.CompatibilityLevel;

                if (report.DiscoveredModelIds != null && report.DiscoveredModelIds.Count > 0)
                {
                    discoveredModelsList = report.DiscoveredModelIds;
                    // Compatibility is explicitly separate from Refresh,
                    // but discovered hints still use the same working
                    // inventory that the dialog persists on Save.
                    workingInventory.MergeDiscoveredModels(report.DiscoveredModelIds);
                    RenderInventory();
                }

                switch (report.CompatibilityLevel)
                {
                    case CodexCompatibilityLevel.CodexCompatible:
                        compatibilityInfoBar.Severity = InfoBarSeverity.Success;
                        compatibilityInfoBar.Title = "Codex Compatible";
                        var searchNote = report.HostedSearchSupport.State == CapabilityEvidenceState.ProbeFailed
                            ? " (Provider-hosted web_search unsupported; standard function calling active)"
                            : "";
                        compatibilityInfoBar.Message = "Endpoint verified compatible with OpenAI Codex (/responses passed)." +
                            searchNote +
                            (!string.IsNullOrWhiteSpace(report.DiagnosticSummary) ? $" {report.DiagnosticSummary}" : "");
                        break;
                    case CodexCompatibilityLevel.PartiallyCompatible:
                        compatibilityInfoBar.Severity = InfoBarSeverity.Warning;
                        compatibilityInfoBar.Title = "Partially Compatible";
                        compatibilityInfoBar.Message = "Responses endpoint responded, but CLI smoke test or proprietary namespace tools had issues." +
                            (!string.IsNullOrWhiteSpace(report.DiagnosticSummary) ? $" {report.DiagnosticSummary}" : "");
                        break;
                    case CodexCompatibilityLevel.NotCompatible:
                        compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                        compatibilityInfoBar.Title = "Not Compatible with Codex";
                        compatibilityInfoBar.Message = "Not compatible with Codex: /responses is not supported. Codex Switchboard requires wire_api = 'responses'." +
                            (!string.IsNullOrWhiteSpace(report.DiagnosticSummary) ? $" {report.DiagnosticSummary}" : "");
                        break;
                    default:
                        compatibilityInfoBar.Severity = InfoBarSeverity.Informational;
                        compatibilityInfoBar.Title = "Qualification Incomplete";
                        compatibilityInfoBar.Message = report.DiagnosticSummary ?? "Probe completed.";
                        break;
                }
                compatibilityInfoBar.IsOpen = true;
            }
            catch (Exception ex)
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Error;
                compatibilityInfoBar.Title = "Probe Failed";
                compatibilityInfoBar.Message = ex.Message;
                compatibilityInfoBar.IsOpen = true;
            }
            finally
            {
                isCompatibilityProbeRunning = false;
                probeButton.IsEnabled = true;
                consentProgress.Visibility = Visibility.Collapsed;
                consentProgress.IsActive = false;
                consentRunButtonText.Text = "Run compatibility check";
                consentRunButton.IsEnabled = true;
                consentCancelButton.IsEnabled = true;
                compatibilityConsentPanel.Visibility = Visibility.Collapsed;
            }
        };

        panel.Children.Add(errorBar);
        panel.Children.Add(nicknameBox);
        panel.Children.Add(routePoolLabelBox);
        panel.Children.Add(routeCombo);
        panel.Children.Add(baseUrlBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(passwordHint);
        panel.Children.Add(actionsPanel);
        panel.Children.Add(compatibilityConsentPanel);
        panel.Children.Add(compatibilityInfoBar);
        panel.Children.Add(inventoryExpander);

        {
            var openConfig = new Button { Content = _loc.ProfileOpenConfig, HorizontalAlignment = HorizontalAlignment.Left };
            openConfig.Click += (_, _) =>
            {
                try
                {
                    var files = _paths.GetCodexProfileFiles(profile.Id, api: true);
                    files.EnsureConfiguration(profile.StableCodexProviderId);
                    CodexProfileFiles.ValidateLocalPath(files.ConfigurationPath);
                    using var editorProcess = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(files.ConfigurationPath)
                    {
                        UseShellExecute = true,
                    });
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                    System.ComponentModel.Win32Exception)
                {
                    errorBar.Title = _loc.ProfileFilesFailed;
                    errorBar.IsOpen = true;
                }
            };
            panel.Children.Add(openConfig);
        }
        advancedSettings = new ApiProviderAdvancedSettingsControlGroup(null,
            profile.TransportOverrides, _loc, _metadataResolver);
        RenderInventory();
        advancedSettings.AttachTo(panel, editModelDefaults: false);
        advancedSettings.UpdateModelContextHint(GetSelectedModelString());

        var editor = new ProviderEditorDialog(
            Host.OwnerWindow,
            _loc.EditProviderDialogTitle,
            panel,
            _loc.Save,
            _loc.Cancel);

        void ConstrainEditorContentWidth()
        {
            // ProviderEditorDialog already constrains the body to the inner
            // viewport width. Reusing the viewport calculation here would
            // subtract its padding twice and make nested controls overflow.
            var availableWidth = panel.Width;
            if (double.IsFinite(availableWidth) && availableWidth > 0)
            {
                panel.Width = availableWidth;
                actionsPanel.Width = availableWidth;
                compatibilityConsentPanel.Width = availableWidth;
                compatibilityInfoBar.MaxWidth = availableWidth;
                errorBar.MaxWidth = availableWidth;
                inventoryPanel.Width = availableWidth;
                var inventoryContentWidth = Math.Max(1, availableWidth - inventoryPanel.Padding.Left - inventoryPanel.Padding.Right);
                inventoryDescription.Width = inventoryContentWidth;
                inventoryFilterBox.Width = inventoryContentWidth;
                invertVisibleButton.MaxWidth = inventoryContentWidth;
                manualModelPanel.Width = inventoryContentWidth;
                inventoryCountText.Width = inventoryContentWidth;
                defaultValidationBar.MaxWidth = inventoryContentWidth;
                inventoryList.Width = inventoryContentWidth;
                inventoryExpander.Width = availableWidth;
            }
        }
        editor.BodyScrollViewer.SizeChanged += (_, _) => ConstrainEditorContentWidth();

        CodexModelOverrides? extractedModel = null;
        ApiProviderTransportOverrides? extractedTransport = null;
        var isSaved = false;

        bool ApplyPersistedInventory(ApiProviderProfile persisted)
        {
            if (persisted.ModelInventory is null ||
                InventoriesEquivalent(inventoryBaseline, persisted.ModelInventory))
            {
                return false;
            }

            var latestInventory = CloneInventory(persisted.ModelInventory);
            workingInventory = RebaseInventoryEdits(inventoryBaseline, workingInventory, latestInventory);
            inventoryBaseline = latestInventory;
            discoveredModelsList = persisted.DiscoveredModels is null
                ? null
                : new List<string>(persisted.DiscoveredModels);
            RenderInventory();
            advancedSettings?.UpdateModelContextHint(GetSelectedModelString());
            return true;
        }

        bool SynchronizeLatestInventoryBeforeSave()
        {
            var latestRefresh = _modelRefreshService?.GetLatestResult(profile.Id);
            if (latestRefresh?.Outcome == ModelInventoryRefreshOutcome.Refreshing)
            {
                ShowGeneralValidation(_loc.ModelRefreshInProgressSaveWarning);
                return false;
            }

            if (_providerStore?.GetById(profile.Id) is { } persisted && ApplyPersistedInventory(persisted))
            {
                compatibilityInfoBar.Severity = InfoBarSeverity.Success;
                compatibilityInfoBar.Title = _loc.ModelsRefreshed;
                var reportedCount = persisted.DiscoveredModels?.Count ?? 0;
                compatibilityInfoBar.Message = _loc.ModelsRefreshedMessage(reportedCount);
                compatibilityInfoBar.IsOpen = true;
                errorBar.IsOpen = false;
            }

            return true;
        }

        bool ValidateAndSave(ProviderEditorAction action)
        {
            if (!SynchronizeLatestInventoryBeforeSave())
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(nicknameBox.Text))
            {
                ShowGeneralValidation("Name is required.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(baseUrlBox.Text) || !Uri.TryCreate(baseUrlBox.Text.Trim(), UriKind.Absolute, out _))
            {
                ShowGeneralValidation("Valid Base URL is required.");
                return false;
            }

            var selModel = GetSelectedModelString();
            if (string.IsNullOrWhiteSpace(selModel))
            {
                ShowDefaultValidation();
                return false;
            }

            var selectedInventoryItem = workingInventory.Models.FirstOrDefault(entry =>
                string.Equals(entry.Slug, selModel, StringComparison.Ordinal));
            if (selectedInventoryItem is null)
            {
                ShowDefaultValidation();
                return false;
            }
            if (!selectedInventoryItem.Enabled)
            {
                workingInventory.SelectedModel = null;
                ShowDefaultValidation();
                return false;
            }
            workingInventory.SelectedModel = selModel;

            var (m, t, err) = advancedSettings!.ValidateAndExtract(_loc, selModel);
            if (err != null)
            {
                ShowGeneralValidation(err);
                return false;
            }

            extractedModel = profile.ModelOverrides;
            extractedTransport = t;

            // If a new key was entered in the passwordBox, rotate it
            var newKey = passwordBox.Password?.Trim();
            if (!string.IsNullOrWhiteSpace(newKey) && _secretStore != null)
            {
                var secretOwnerId = profile.EndpointId ?? profile.Id;
                _secretStore.SaveApiKey(secretOwnerId, newKey);
                profile.KeyPreview = ApiProviderProfile.ComputeKeyPreview(newKey);
                profile.Status = ApiProviderProfileStatus.Active;
            }

            isSaved = true;
            return true;
        }

        var refreshService = _modelRefreshService;
        var providerStore = _providerStore;
        var isEditorOpen = true;
        EventHandler<ModelInventoryRefreshResult>? refreshStateChanged = null;
        if (refreshService is not null && providerStore is not null)
        {
            refreshStateChanged = (_, refreshResult) =>
            {
                if (refreshResult.ProfileId != profile.Id ||
                    refreshResult.Outcome != ModelInventoryRefreshOutcome.Succeeded)
                {
                    return;
                }

                _ = refreshButton.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!isEditorOpen)
                    {
                        return;
                    }

                    if (providerStore.GetById(profile.Id) is not { } persisted ||
                        !ApplyPersistedInventory(persisted))
                    {
                        return;
                    }

                    compatibilityInfoBar.Severity = InfoBarSeverity.Success;
                    compatibilityInfoBar.Title = _loc.ModelsRefreshed;
                    compatibilityInfoBar.Message = _loc.ModelsRefreshedMessage(persisted.DiscoveredModels?.Count ?? 0);
                    compatibilityInfoBar.IsOpen = true;
                    errorBar.IsOpen = false;
                });
            };
            refreshService.RefreshStateChanged += refreshStateChanged;
        }

        ProviderEditorAction result;
        try
        {
            result = await editor.ShowAsync(ValidateAndSave);
        }
        finally
        {
            isEditorOpen = false;
            if (refreshStateChanged is not null && refreshService is not null)
            {
                refreshService.RefreshStateChanged -= refreshStateChanged;
            }
        }

        if (result == ProviderEditorAction.Primary && isSaved)
        {
            var routeTag = (routeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? profile.SelectedRouteId ?? string.Empty;
            return new EditApiProviderResult
            {
                Nickname = nicknameBox.Text.Trim(),
                BaseUrl = baseUrlBox.Text.Trim(),
                SelectedRouteId = routeTag,
                SelectedModel = GetSelectedModelString(),
                ModelOverrides = extractedModel,
                TransportOverrides = extractedTransport,
                RoutePoolLabel = string.IsNullOrWhiteSpace(routePoolLabelBox.Text) ? null : routePoolLabelBox.Text.Trim(),
                ProviderPresetId = profile.ProviderPresetId,
                DiscoveredModels = discoveredModelsList ?? profile.DiscoveredModels,
                ModelInventory = CloneInventory(workingInventory),
                CompatibilityLevel = probedCompatibilityLevel,
                LastProbeReport = probedReport,
            };
        }
        return null;
    }

    public async Task<string?> PromptRotateApiKeyAsync(string providerDisplayName)
    {
        var panel = new StackPanel { Spacing = 10, Width = 380 };

        panel.Children.Add(new TextBlock
        {
            Text = _loc.RotateKeyDialogTitle + ": " + providerDisplayName,
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
        });

        var passwordBox = new PasswordBox
        {
            Header = _loc.ApiKeyLabel,
            PlaceholderText = "sk-...",
            IsPasswordRevealButtonEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var errorBar = new InfoBar
        {
            IsOpen = false,
            Severity = InfoBarSeverity.Error,
            IsClosable = true,
        };

        panel.Children.Add(passwordBox);
        panel.Children.Add(errorBar);

        var dialog = new ContentDialog
        {
            Title = _loc.RotateKeyDialogTitle,
            Content = panel,
            PrimaryButtonText = _loc.Save,
            CloseButtonText = _loc.Cancel,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dialog.PrimaryButtonClick += (s, args) =>
        {
            if (string.IsNullOrWhiteSpace(passwordBox.Password?.Trim()))
            {
                errorBar.Title = _loc.ApiKeyRequired;
                errorBar.IsOpen = true;
                args.Cancel = true;
            }
        };

        try
        {
            var res = await dialog.ShowAsync();
            if (res == ContentDialogResult.Primary)
            {
                return passwordBox.Password?.Trim();
            }
            return null;
        }
        finally
        {
            passwordBox.Password = string.Empty;
        }
    }


    public async Task<CodexThreadSummary?> PromptContinueOnThreadAsync(IReadOnlyList<CodexThreadSummary> threads, string targetProviderName, string targetModel)
    {
        var panel = new StackPanel { Spacing = 10, Width = 440, MaxHeight = 420 };

        panel.Children.Add(new TextBlock
        {
            Text = $"{_loc.TargetProvider}: {targetProviderName} ({targetModel})",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(new TextBlock
        {
            Text = _loc.ThreadPickerSubtitle,
            Opacity = 0.8,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });

        var listView = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 280,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        foreach (var t in threads)
        {
            var title = !string.IsNullOrWhiteSpace(t.Name) ? t.Name : t.Id;
            var prov = !string.IsNullOrWhiteSpace(t.ModelProvider) ? t.ModelProvider : "ChatGPT";
            var model = !string.IsNullOrWhiteSpace(t.Model) ? t.Model : "-";
            var dateStr = t.UpdatedAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);

            var itemStack = new StackPanel { Spacing = 2, Padding = new Thickness(0, 4, 0, 4) };
            itemStack.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
            itemStack.Children.Add(new TextBlock
            {
                Text = $"{prov} · {model} · {dateStr}",
                FontSize = 11,
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var itemNode = new ListViewItem
            {
                Content = itemStack,
                Tag = t,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            listView.Items.Add(itemNode);
        }

        var comparisonBorder = new Border
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(20, 128, 128, 128)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 4, 0, 0)
        };
        var comparisonStack = new StackPanel { Spacing = 4 };
        var sourceComparisonText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.9
        };
        var targetComparisonText = new TextBlock
        {
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        comparisonStack.Children.Add(sourceComparisonText);
        comparisonStack.Children.Add(targetComparisonText);
        comparisonBorder.Child = comparisonStack;

        void UpdateComparison(CodexThreadSummary? t)
        {
            if (t is null)
            {
                sourceComparisonText.Text = "Source: None selected";
                targetComparisonText.Text = $"Continue on: {targetProviderName} · {targetModel}";
                return;
            }
            var sName = !string.IsNullOrWhiteSpace(t.Name) ? t.Name : t.Id;
            var sProv = !string.IsNullOrWhiteSpace(t.ModelProvider) ? t.ModelProvider : "ChatGPT";
            var sModel = !string.IsNullOrWhiteSpace(t.Model) ? t.Model : "-";

            sourceComparisonText.Text = $"Source: {sName} ({sProv} · {sModel})";
            targetComparisonText.Text = $"Continue on: {targetProviderName} · {targetModel}";
        }

        listView.SelectionChanged += (s, e) =>
        {
            if (listView.SelectedItem is ListViewItem selItem && selItem.Tag is CodexThreadSummary selThread)
            {
                UpdateComparison(selThread);
            }
        };

        if (listView.Items.Count > 0)
        {
            listView.SelectedIndex = 0;
            if (listView.SelectedItem is ListViewItem firstItem && firstItem.Tag is CodexThreadSummary firstThread)
            {
                UpdateComparison(firstThread);
            }
        }
        else
        {
            UpdateComparison(null);
        }

        panel.Children.Add(listView);
        panel.Children.Add(comparisonBorder);

        var dialog = new ContentDialog
        {
            Title = _loc.ThreadPickerTitle,
            Content = panel,
            PrimaryButtonText = _loc.ThreadReplacementConfirm,
            CloseButtonText = _loc.Cancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        var res = await dialog.ShowAsync();
        if (res == ContentDialogResult.Primary && listView.SelectedItem is ListViewItem selectedItem && selectedItem.Tag is CodexThreadSummary selected)
        {
            return selected;
        }
        return null;
    }

    public async Task<bool> PromptFreshThreadChoiceAsync(
        string threadTitle,
        IReadOnlyList<string> incompatibleFeatures,
        string targetProviderName,
        string targetModel)
    {
        var panel = new StackPanel { Spacing = 10, Width = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = "Incompatible Conversation History",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 14
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"The selected thread '{threadTitle}' contains tool history not supported by {targetProviderName}:",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        });

        var featureList = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 0, 0) };
        foreach (var feat in incompatibleFeatures)
        {
            featureList.Children.Add(new TextBlock
            {
                Text = $"• {feat}",
                FontSize = 11,
                Opacity = 0.8
            });
        }
        panel.Children.Add(featureList);

        panel.Children.Add(new TextBlock
        {
            Text = $"Would you like to start a fresh chat on {targetProviderName} ({targetModel}) instead?",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium
        });

        var dialog = new ContentDialog
        {
            Title = "Fresh Chat Required",
            Content = panel,
            PrimaryButtonText = "Start Fresh Chat",
            CloseButtonText = _loc.Cancel,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary;
    }


    public async Task<bool> ConfirmSwitchToApiAsync(string providerName, string model, string route)
    {
        var panel = new StackPanel { Spacing = 8, Width = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = _loc.ConfirmSwitchTitle(providerName),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(new TextBlock
        {
            Text = _loc.ApiSwitchDetails(model, route),
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap,
        });

        panel.Children.Add(new TextBlock
        {
            Text = _loc.ApiSwitchPrimaryRestartNotice,
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });

        var dialog = new ContentDialog
        {
            Title = _loc.SwitchToProvider,
            Content = panel,
            PrimaryButtonText = _loc.Confirm,
            CloseButtonText = _loc.Cancel,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static bool InventoriesEquivalent(ApiProviderModelInventory? first, ApiProviderModelInventory? second)
    {
        var left = first ?? new ApiProviderModelInventory();
        var right = second ?? new ApiProviderModelInventory();
        if (!string.Equals(left.SelectedModel, right.SelectedModel, StringComparison.Ordinal) ||
            left.DiscoveryStatus != right.DiscoveryStatus ||
            left.LastDiscoveryAt != right.LastDiscoveryAt ||
            left.ObservationScope != right.ObservationScope ||
            left.Models.Count != right.Models.Count)
        {
            return false;
        }

        var rightBySlug = right.Models
            .Where(model => !string.IsNullOrWhiteSpace(model.Slug))
            .GroupBy(model => model.Slug, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        foreach (var model in left.Models)
        {
            if (!rightBySlug.TryGetValue(model.Slug, out var matching) ||
                !string.Equals(model.DisplayName, matching.DisplayName, StringComparison.Ordinal) ||
                model.Enabled != matching.Enabled ||
                model.DiscoverySource != matching.DiscoverySource ||
                model.Availability != matching.Availability ||
                model.LastSeenAt != matching.LastSeenAt ||
                model.ContextWindow != matching.ContextWindow ||
                !string.Equals(model.ContextEvidence, matching.ContextEvidence, StringComparison.Ordinal) ||
                model.Capabilities != matching.Capabilities ||
                model.ObservedVision != matching.ObservedVision ||
                model.UserVision != matching.UserVision ||
                model.NativeUltraReasoning != matching.NativeUltraReasoning ||
                !ReasoningEquivalent(model.ObservedReasoning, matching.ObservedReasoning) ||
                !ReasoningEquivalent(model.UserReasoning, matching.UserReasoning) ||
                !ModelOverridesEquivalent(model.UserOverrides, matching.UserOverrides))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ModelOverridesEquivalent(CodexModelOverrides? first, CodexModelOverrides? second) =>
        first is null
            ? second is null
            : second is not null &&
              first.ContextWindowTokens == second.ContextWindowTokens &&
              first.AutoCompactTokenLimit == second.AutoCompactTokenLimit &&
              first.AutoCompactTokenLimitScope == second.AutoCompactTokenLimitScope &&
              first.ReasoningEffort == second.ReasoningEffort &&
              first.ReasoningSummary == second.ReasoningSummary &&
              first.Verbosity == second.Verbosity &&
              first.ToolOutputTokenLimit == second.ToolOutputTokenLimit;

    internal static ApiProviderModelInventory RebaseInventoryEdits(
        ApiProviderModelInventory baseline,
        ApiProviderModelInventory local,
        ApiProviderModelInventory latest)
    {
        var rebased = CloneInventory(latest);
        var baselineBySlug = baseline.Models
            .Where(model => !string.IsNullOrWhiteSpace(model.Slug))
            .GroupBy(model => model.Slug, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var rebasedBySlug = rebased.Models
            .Where(model => !string.IsNullOrWhiteSpace(model.Slug))
            .GroupBy(model => model.Slug, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var sameObservationScope = local.ObservationScope is { } scope &&
            string.Equals(scope, latest.ObservationScope, StringComparison.Ordinal);

        foreach (var localModel in local.Models.Where(model => !string.IsNullOrWhiteSpace(model.Slug)))
        {
            baselineBySlug.TryGetValue(localModel.Slug, out var baselineModel);
            rebasedBySlug.TryGetValue(localModel.Slug, out var latestModel);

            if (latestModel is null)
            {
                latestModel = CloneInventoryModel(localModel);
                if (!sameObservationScope)
                {
                    // A copied row must not inherit the newest inventory's provenance.
                    latestModel.ObservedVision = null;
                    latestModel.ObservedReasoning = null;
                    latestModel.Availability = ModelAvailability.Unknown;
                    latestModel.LastSeenAt = null;
                    if (latestModel.ContextEvidence is not null)
                    {
                        latestModel.ContextEvidence = null;
                        latestModel.ContextWindow = null;
                    }
                }
                rebased.Models.Add(latestModel);
                rebasedBySlug[localModel.Slug] = latestModel;
                continue;
            }

            if (baselineModel is null)
            {
                // Discovery reported a row which was manually added in the open dialog.
                latestModel.Enabled = localModel.Enabled;
                latestModel.UserVision = localModel.UserVision ?? latestModel.UserVision;
                if (localModel.UserReasoning is not null)
                {
                    latestModel.UserReasoning = localModel.UserReasoning;
                    latestModel.NativeUltraReasoning = localModel.NativeUltraReasoning;
                }
                if ((localModel.DiscoverySource is ModelDiscoverySource.Manual or ModelDiscoverySource.Mixed) &&
                    latestModel.DiscoverySource != ModelDiscoverySource.Manual)
                {
                    latestModel.DiscoverySource = ModelDiscoverySource.Mixed;
                }
                continue;
            }

            if (localModel.Enabled != baselineModel.Enabled)
            {
                latestModel.Enabled = localModel.Enabled;
            }

            if (localModel.DiscoverySource != baselineModel.DiscoverySource)
            {
                latestModel.DiscoverySource = localModel.DiscoverySource;
            }

            if (!ReasoningEquivalent(localModel.UserReasoning, baselineModel.UserReasoning))
            {
                latestModel.UserReasoning = localModel.UserReasoning;
            }
            if (localModel.UserVision != baselineModel.UserVision)
            {
                latestModel.UserVision = localModel.UserVision;
            }
            if (localModel.NativeUltraReasoning != baselineModel.NativeUltraReasoning)
            {
                latestModel.NativeUltraReasoning = localModel.NativeUltraReasoning;
            }
        }

        if (!string.Equals(local.SelectedModel, baseline.SelectedModel, StringComparison.Ordinal))
        {
            rebased.SelectedModel = local.SelectedModel;
        }

        return rebased;
    }

    private static ApiProviderModelInventory CloneInventory(ApiProviderModelInventory? source)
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
            Models = source.Models.Select(CloneInventoryModel).ToList(),
        };
    }

    private static ApiProviderModelItem CloneInventoryModel(ApiProviderModelItem entry) => new()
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
    };

    private static bool ReasoningEquivalent(Llm.ProviderKit.Models.ModelReasoningCapabilities? left,
        Llm.ProviderKit.Models.ModelReasoningCapabilities? right) =>
        left is null ? right is null : right is not null && left.DefaultEffort == right.DefaultEffort &&
            left.Evidence == right.Evidence && left.SupportedEfforts.SequenceEqual(right.SupportedEfforts);

    private sealed class ApiProviderAdvancedSettingsControlGroup
    {
        private readonly CodexSwitcher.Core.Providers.Contracts.ICodexModelMetadataResolver _metadataResolver;
        private string? _currentModelSlug;
        private CodexReasoningEffort[] _availableEfforts = [];

        public ComboBox ContextPresetCombo { get; }
        public TextBox CustomContextBox { get; }
        public TextBlock UnverifiedContextWarning { get; }
        public TextBox AutoCompactBox { get; }
        public ComboBox CompactScopeCombo { get; }
        public ComboBox ReasoningEffortCombo { get; }
        public ComboBox ReasoningSummaryCombo { get; }
        public ComboBox VerbosityCombo { get; }
        public TextBox ToolOutputLimitBox { get; }
        public TextBox RequestRetriesBox { get; }
        public TextBox StreamRetriesBox { get; }
        public TextBox StreamTimeoutBox { get; }
        public TextBox WsTimeoutBox { get; }
        public CheckBox WebSocketsCheck { get; }
        public CheckBox StandaloneWebSearchCheck { get; }
        public TextBox HeadersBox { get; }
        public TextBox QueryParamsBox { get; }
        public Expander Expander { get; }

        public ApiProviderAdvancedSettingsControlGroup(
            CodexModelOverrides? initialModel,
            ApiProviderTransportOverrides? initialTransport,
            Strings loc,
            CodexSwitcher.Core.Providers.Contracts.ICodexModelMetadataResolver? metadataResolver = null)
        {
            _metadataResolver = metadataResolver ?? new CodexSwitcher.Core.Providers.Services.CodexModelMetadataResolver();

            // Context Window Presets
            ContextPresetCombo = new ComboBox
            {
                Header = loc.ContextWindowLabel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            ContextPresetCombo.Items.Add(new ComboBoxItem { Content = "Auto (Codex / Catalog default)", Tag = "auto" });
            ContextPresetCombo.Items.Add(new ComboBoxItem { Content = "256k tokens (262,144)", Tag = "262144" });
            ContextPresetCombo.Items.Add(new ComboBoxItem { Content = "500k tokens (500,000)", Tag = "500000" });
            ContextPresetCombo.Items.Add(new ComboBoxItem { Content = "1M tokens (1,000,000)", Tag = "1000000" });
            ContextPresetCombo.Items.Add(new ComboBoxItem { Content = "Custom...", Tag = "custom" });

            CustomContextBox = new TextBox
            {
                Header = "Custom Context Window (tokens)",
                PlaceholderText = "e.g. 500000",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = Visibility.Collapsed,
            };

            UnverifiedContextWarning = new TextBlock
            {
                Text = "Provider maximum is not verified for this model. Custom context will be applied as an unverified override.",
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 230, 149, 0)),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 2, 0, 4)
            };

            var initialTokens = initialModel?.ContextWindowTokens;
            if (initialTokens is null)
            {
                ContextPresetCombo.SelectedIndex = 0;
            }
            else if (initialTokens == 262144)
            {
                ContextPresetCombo.SelectedIndex = 1;
            }
            else if (initialTokens == 500000)
            {
                ContextPresetCombo.SelectedIndex = 2;
            }
            else if (initialTokens == 1000000)
            {
                ContextPresetCombo.SelectedIndex = 3;
            }
            else
            {
                ContextPresetCombo.SelectedIndex = 4;
                CustomContextBox.Text = initialTokens.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                CustomContextBox.Visibility = Visibility.Visible;
            }

            ContextPresetCombo.SelectionChanged += (_, _) =>
            {
                if (ContextPresetCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                {
                    CustomContextBox.Visibility = tag == "custom" ? Visibility.Visible : Visibility.Collapsed;
                    UpdateWarningVisibility();
                }
            };
            CustomContextBox.TextChanged += (_, _) => UpdateWarningVisibility();

            // Auto-compact Token Limit
            AutoCompactBox = new TextBox
            {
                Header = loc.AutoCompactLabel,
                PlaceholderText = "e.g. 200000 (empty = default)",
                Text = initialModel?.AutoCompactTokenLimit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            CompactScopeCombo = new ComboBox
            {
                Header = "Auto-compact Scope",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            CompactScopeCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = CompactLimitScope.Default });
            CompactScopeCombo.Items.Add(new ComboBoxItem { Content = "Total context (total)", Tag = CompactLimitScope.Total });
            CompactScopeCombo.Items.Add(new ComboBoxItem { Content = "Body after prefix (body_after_prefix)", Tag = CompactLimitScope.BodyAfterPrefix });
            CompactScopeCombo.SelectedIndex = initialModel?.AutoCompactTokenLimitScope switch
            {
                CompactLimitScope.Total => 1,
                CompactLimitScope.BodyAfterPrefix => 2,
                _ => 0
            };

            // Reasoning Effort
            ReasoningEffortCombo = new ComboBox
            {
                Header = "Reasoning Effort",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var initialEffort = initialModel?.ReasoningEffort ?? CodexReasoningEffort.Default;
            SetModelReasoningChoices(initialEffort.ToNativeName() is { } value ? [value] : []);
            ReasoningEffortCombo.SelectedIndex = initialEffort == CodexReasoningEffort.Default ? 0 : 1;

            // Reasoning Summary
            ReasoningSummaryCombo = new ComboBox
            {
                Header = "Reasoning Summary",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            ReasoningSummaryCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = CodexReasoningSummary.Default });
            ReasoningSummaryCombo.Items.Add(new ComboBoxItem { Content = "Auto", Tag = CodexReasoningSummary.Auto });
            ReasoningSummaryCombo.Items.Add(new ComboBoxItem { Content = "Concise", Tag = CodexReasoningSummary.Concise });
            ReasoningSummaryCombo.Items.Add(new ComboBoxItem { Content = "Detailed", Tag = CodexReasoningSummary.Detailed });
            ReasoningSummaryCombo.Items.Add(new ComboBoxItem { Content = "None", Tag = CodexReasoningSummary.None });
            ReasoningSummaryCombo.SelectedIndex = (int)(initialModel?.ReasoningSummary ?? CodexReasoningSummary.Default);

            // Verbosity
            VerbosityCombo = new ComboBox
            {
                Header = "Output Verbosity",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            VerbosityCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = CodexVerbosity.Default });
            VerbosityCombo.Items.Add(new ComboBoxItem { Content = "Low", Tag = CodexVerbosity.Low });
            VerbosityCombo.Items.Add(new ComboBoxItem { Content = "Medium", Tag = CodexVerbosity.Medium });
            VerbosityCombo.Items.Add(new ComboBoxItem { Content = "High", Tag = CodexVerbosity.High });
            VerbosityCombo.SelectedIndex = (int)(initialModel?.Verbosity ?? CodexVerbosity.Default);

            // Tool Output Limit
            ToolOutputLimitBox = new TextBox
            {
                Header = "Tool Output Token Limit",
                PlaceholderText = "e.g. 4000 (empty = default)",
                Text = initialModel?.ToolOutputTokenLimit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            // Retries & Timeouts
            RequestRetriesBox = new TextBox
            {
                Header = "Request Max Retries",
                PlaceholderText = "e.g. 3 (empty = default)",
                Text = initialTransport?.RequestMaxRetries?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            StreamRetriesBox = new TextBox
            {
                Header = "Stream Max Retries",
                PlaceholderText = "e.g. 5 (empty = default)",
                Text = initialTransport?.StreamMaxRetries?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            StreamTimeoutBox = new TextBox
            {
                Header = "Stream Idle Timeout (ms)",
                PlaceholderText = "e.g. 60000 (empty = default)",
                Text = initialTransport?.StreamIdleTimeoutMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            WsTimeoutBox = new TextBox
            {
                Header = "WebSocket Connect Timeout (ms)",
                PlaceholderText = "e.g. 15000 (empty = default)",
                Text = initialTransport?.WebSocketConnectTimeoutMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            // CheckBoxes
            WebSocketsCheck = new CheckBox
            {
                Content = "Supports WebSockets (wire_api = responses)",
                IsThreeState = true,
                IsChecked = initialTransport?.SupportsWebSockets,
            };

            StandaloneWebSearchCheck = new CheckBox
            {
                Content = "Supports Standalone Web Search",
                IsThreeState = true,
                IsChecked = initialTransport?.SupportsStandaloneWebSearch,
            };

            // Custom HTTP Headers
            var initialHeaders = initialTransport?.HttpHeaders != null
                ? string.Join(Environment.NewLine, initialTransport.HttpHeaders.Select(kv => $"{kv.Key}: {kv.Value}"))
                : string.Empty;
            HeadersBox = new TextBox
            {
                Header = "Custom HTTP Headers (Name: Value, one per line)",
                PlaceholderText = "OpenAI-Organization: org-123",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 60,
                Text = initialHeaders,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            // Custom Query Params
            var initialParams = initialTransport?.QueryParams != null
                ? string.Join(Environment.NewLine, initialTransport.QueryParams.Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty;
            QueryParamsBox = new TextBox
            {
                Header = "Custom Query Parameters (Key=Value, one per line)",
                PlaceholderText = "api-version=2024-02-01",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 60,
                Text = initialParams,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            var expanderPanel = new StackPanel { Spacing = 10, Padding = new Thickness(4) };
            expanderPanel.Children.Add(ReasoningEffortCombo);
            expanderPanel.Children.Add(ReasoningSummaryCombo);
            expanderPanel.Children.Add(VerbosityCombo);
            expanderPanel.Children.Add(ToolOutputLimitBox);
            expanderPanel.Children.Add(WebSocketsCheck);
            expanderPanel.Children.Add(StandaloneWebSearchCheck);
            expanderPanel.Children.Add(HeadersBox);
            expanderPanel.Children.Add(QueryParamsBox);

            Expander = new Expander
            {
                Header = loc.AdvancedSettingsLabel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false,
                Content = expanderPanel,
            };
        }

        public void SetModelReasoningChoices(IReadOnlyList<string> supported)
        {
            var requested = GetSelectedEffort();
            var available = Enum.GetValues<CodexReasoningEffort>()
                .Where(value => value != CodexReasoningEffort.Default && supported.Contains(value.ToNativeName()!, StringComparer.Ordinal))
                .ToArray();
            if (ReasoningEffortCombo.Items.Count != 0 && available.SequenceEqual(_availableEfforts))
            {
                return;
            }

            _availableEfforts = available;
            ReasoningEffortCombo.Items.Clear();
            ReasoningEffortCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = CodexReasoningEffort.Default });
            foreach (var effort in available)
            {
                ReasoningEffortCombo.Items.Add(new ComboBoxItem { Content = effort.ToNativeName(), Tag = effort });
            }

            ReasoningEffortCombo.SelectedIndex = Array.IndexOf(available, requested) + 1;
        }

        private CodexReasoningEffort GetSelectedEffort() =>
            ReasoningEffortCombo.SelectedItem is ComboBoxItem { Tag: CodexReasoningEffort effort }
                ? effort : CodexReasoningEffort.Default;

        public void UpdateModelContextHint(string? modelSlug)
        {
            _currentModelSlug = modelSlug;
            UpdateWarningVisibility();
        }

        private void UpdateWarningVisibility()
        {
            var fact = _metadataResolver.ResolveLimitFact(_currentModelSlug ?? string.Empty);
            if (!fact.IsKnown)
            {
                var isCustom = (ContextPresetCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag != "auto");
                UnverifiedContextWarning.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                UnverifiedContextWarning.Visibility = Visibility.Collapsed;
            }
        }

        public void AttachTo(Panel parent, bool editModelDefaults)
        {
            if (editModelDefaults)
            {
                parent.Children.Add(ContextPresetCombo);
                parent.Children.Add(CustomContextBox);
                parent.Children.Add(UnverifiedContextWarning);
                parent.Children.Add(AutoCompactBox);
                parent.Children.Add(CompactScopeCombo);
            }
            else if (Expander.Content is StackPanel transportPanel)
            {
                transportPanel.Children.Remove(ReasoningEffortCombo);
                transportPanel.Children.Remove(ReasoningSummaryCombo);
                transportPanel.Children.Remove(VerbosityCombo);
                transportPanel.Children.Remove(ToolOutputLimitBox);
            }
            parent.Children.Add(Expander);
        }

        public (CodexModelOverrides? Model, ApiProviderTransportOverrides? Transport, string? Error) ValidateAndExtract(Strings loc, string? selectedModel = null)
        {
            long? contextTokens = null;
            if (ContextPresetCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (tag == "auto")
                {
                    contextTokens = null;
                }
                else if (long.TryParse(tag, out var presetVal))
                {
                    contextTokens = presetVal;
                }
                else if (tag == "custom")
                {
                    var customText = CustomContextBox.Text?.Trim();
                    if (!string.IsNullOrWhiteSpace(customText))
                    {
                        if (!long.TryParse(customText, out var parsedCustom) || parsedCustom <= 0)
                        {
                            return (null, null, "Custom Context Window must be a positive integer.");
                        }
                        contextTokens = parsedCustom;
                    }
                }
            }

            var effectiveModelSlug = selectedModel ?? _currentModelSlug ?? string.Empty;
            var fact = _metadataResolver.ResolveLimitFact(effectiveModelSlug);
            if (fact.IsKnown && fact.DocumentedMaxContext.HasValue)
            {
                if (contextTokens.HasValue && contextTokens.Value > fact.DocumentedMaxContext.Value)
                {
                    return (null, null, $"Context window ({contextTokens.Value:N0} tokens) exceeds documented maximum of {fact.DocumentedMaxContext.Value:N0} for {fact.ModelSlug} ({fact.SourceDescription}).");
                }
            }

            long? compactTokens = null;
            var compactText = AutoCompactBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(compactText))
            {
                if (!long.TryParse(compactText, out var parsedCompact) || parsedCompact <= 0)
                {
                    return (null, null, "Auto-compact token limit must be a positive integer.");
                }
                if (contextTokens.HasValue && parsedCompact > contextTokens.Value)
                {
                    return (null, null, "Auto-compact token limit cannot exceed context window.");
                }
                if (fact.IsKnown && fact.DocumentedMaxContext.HasValue && parsedCompact > fact.DocumentedMaxContext.Value)
                {
                    return (null, null, $"Auto-compact token limit ({parsedCompact:N0} tokens) exceeds documented maximum of {fact.DocumentedMaxContext.Value:N0} for {fact.ModelSlug}.");
                }
                compactTokens = parsedCompact;
            }

            var compactScope = (CompactLimitScope)(CompactScopeCombo.SelectedIndex >= 0 ? CompactScopeCombo.SelectedIndex : 0);
            var reasoningEffort = GetSelectedEffort();
            var reasoningSummary = (CodexReasoningSummary)(ReasoningSummaryCombo.SelectedIndex >= 0 ? ReasoningSummaryCombo.SelectedIndex : 0);
            var verbosity = (CodexVerbosity)(VerbosityCombo.SelectedIndex >= 0 ? VerbosityCombo.SelectedIndex : 0);

            int? toolLimit = null;
            var toolLimitText = ToolOutputLimitBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(toolLimitText))
            {
                if (!int.TryParse(toolLimitText, out var parsedTool) || parsedTool <= 0)
                {
                    return (null, null, "Tool Output Token Limit must be a positive integer.");
                }
                toolLimit = parsedTool;
            }

            ulong? reqRetries = null;
            var reqRetriesText = RequestRetriesBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(reqRetriesText))
            {
                if (!ulong.TryParse(reqRetriesText, out var parsedReq))
                {
                    return (null, null, "Request Max Retries must be a non-negative integer.");
                }
                reqRetries = parsedReq;
            }

            ulong? streamRetries = null;
            var streamRetriesText = StreamRetriesBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(streamRetriesText))
            {
                if (!ulong.TryParse(streamRetriesText, out var parsedStream))
                {
                    return (null, null, "Stream Max Retries must be a non-negative integer.");
                }
                streamRetries = parsedStream;
            }

            ulong? streamTimeout = null;
            var streamTimeoutText = StreamTimeoutBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(streamTimeoutText))
            {
                if (!ulong.TryParse(streamTimeoutText, out var parsedTimeout))
                {
                    return (null, null, "Stream Idle Timeout must be a non-negative integer in milliseconds.");
                }
                streamTimeout = parsedTimeout;
            }

            ulong? wsTimeout = null;
            var wsTimeoutText = WsTimeoutBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(wsTimeoutText))
            {
                if (!ulong.TryParse(wsTimeoutText, out var parsedWs))
                {
                    return (null, null, "WebSocket Connect Timeout must be a non-negative integer in milliseconds.");
                }
                wsTimeout = parsedWs;
            }

            Dictionary<string, string>? headers = null;
            var rawHeaders = HeadersBox.Text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (rawHeaders != null && rawHeaders.Length > 0)
            {
                headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in rawHeaders)
                {
                    var colonIdx = line.IndexOf(':');
                    if (colonIdx <= 0) continue;
                    var hName = line[..colonIdx].Trim();
                    var hVal = line[(colonIdx + 1)..].Trim();
                    if (string.IsNullOrWhiteSpace(hName)) continue;

                    if (ApiProviderTransportOverrides.ForbiddenHeaders.Any(f => f.Equals(hName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return (null, null, loc.ForbiddenHeaderError);
                    }
                    headers[hName] = hVal;
                }
                if (headers.Count == 0) headers = null;
            }

            Dictionary<string, string>? queryParams = null;
            var rawParams = QueryParamsBox.Text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (rawParams != null && rawParams.Length > 0)
            {
                queryParams = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var line in rawParams)
                {
                    var eqIdx = line.IndexOf('=');
                    if (eqIdx <= 0) continue;
                    var qName = line[..eqIdx].Trim();
                    var qVal = line[(eqIdx + 1)..].Trim();
                    if (string.IsNullOrWhiteSpace(qName)) continue;
                    queryParams[qName] = qVal;
                }
                if (queryParams.Count == 0) queryParams = null;
            }

            CodexModelOverrides? modelOverrides = null;
            if (contextTokens.HasValue ||
                compactTokens.HasValue ||
                compactScope != CompactLimitScope.Default ||
                reasoningEffort != CodexReasoningEffort.Default ||
                reasoningSummary != CodexReasoningSummary.Default ||
                verbosity != CodexVerbosity.Default ||
                toolLimit.HasValue)
            {
                modelOverrides = new CodexModelOverrides
                {
                    ContextWindowTokens = contextTokens,
                    AutoCompactTokenLimit = compactTokens,
                    AutoCompactTokenLimitScope = compactScope,
                    ReasoningEffort = reasoningEffort,
                    ReasoningSummary = reasoningSummary,
                    Verbosity = verbosity,
                    ToolOutputTokenLimit = toolLimit,
                };
            }

            ApiProviderTransportOverrides? transportOverrides = null;
            if (reqRetries.HasValue ||
                streamRetries.HasValue ||
                streamTimeout.HasValue ||
                wsTimeout.HasValue ||
                WebSocketsCheck.IsChecked.HasValue ||
                StandaloneWebSearchCheck.IsChecked.HasValue ||
                headers != null ||
                queryParams != null)
            {
                transportOverrides = new ApiProviderTransportOverrides
                {
                    RequestMaxRetries = reqRetries,
                    StreamMaxRetries = streamRetries,
                    StreamIdleTimeoutMs = streamTimeout,
                    WebSocketConnectTimeoutMs = wsTimeout,
                    SupportsWebSockets = WebSocketsCheck.IsChecked,
                    SupportsStandaloneWebSearch = StandaloneWebSearchCheck.IsChecked,
                    HttpHeaders = headers,
                    QueryParams = queryParams,
                };
            }

            return (modelOverrides, transportOverrides, null);
        }
    }
}
