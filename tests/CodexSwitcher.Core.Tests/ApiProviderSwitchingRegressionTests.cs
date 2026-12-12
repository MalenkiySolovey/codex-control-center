using CodexSwitcher.Infra.Codex.Routing;
using Codex.RuntimeKit.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Routing.Services;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Codex.Runtime;
using Xunit;

namespace CodexSwitcher.Core.Tests;

/// <summary>
/// Comprehensive regression test suite proving the fix for the v0.2.1-preview.8
/// silent switching failure on newly created API providers/models.
/// Covers:
/// 1. Endpoint/Model secret ownership decoupling
/// 2. Positive postcondition verification and transactional rollback
/// 3. Legacy profile backward-compatibility
/// 4. Modern schema catalog generation without deadlocks
/// </summary>
public sealed class ApiProviderSwitchingRegressionTests
{
    private sealed class TestEnvironment : IDisposable
    {
        public TempDir Dir { get; } = new();
        public FaultInjectingFileSystem Fs { get; }
        public VaultService Vault { get; }
        public ProfileStore ProfileStore { get; }
        public FakeProcessManager Proc { get; } = new();
        public FakeConfigStore Config { get; } = new();
        public FakeClock Clock { get; } = new();
        public FakeAudit Audit { get; } = new();
        public AppPaths Paths { get; }
        public CodexRoutingConfigStore RoutingStore { get; }
        public ApiKeySecretStore SecretStore { get; }
        public ApiProviderStore ApiStore { get; }
        public KeyBrokerInstaller BrokerInstaller { get; }
        public CodexModelCatalogService CatalogService { get; }
        public SwitchService ChatGptSwitch { get; }
        public RecordingRuntimeModelCatalogVerifier RuntimeVerifier { get; } = new();
        public SwitchPlanBuilder PlanBuilder { get; }
        public SwitchTransactionExecutor Executor { get; }
        public CodexTargetSwitchService Facade { get; }

        public TestEnvironment(bool includeRuntimeVerifier = true, bool? allowGlobalProcessControl = null,
            bool useProfileRoutingProjection = false)
        {
            Fs = new FaultInjectingFileSystem(new PhysicalFileSystem());
            var brokerExe = TestKeyBrokerLocator.FindKeyBrokerBinary();
            Paths = new AppPaths(Dir.Root, Path.Combine(Dir.Root, ".codex"));
            Paths.EnsureDirectories();
            Directory.CreateDirectory(Paths.Codex.CodexHome);

            var protector = new DpapiSecretProtector();
            Vault = new VaultService(protector, Fs, Paths.VaultDir);
            ProfileStore = new ProfileStore(Fs, Paths.ProfilesPath);
            SecretStore = new ApiKeySecretStore(protector, Fs, Paths.ApiKeysDir);
            ApiStore = new ApiProviderStore(Fs, Paths.ApiProvidersPath, SecretStore);
            RoutingStore = ControlCenterRoutingConfig.Create(Fs, Paths);
            BrokerInstaller = new KeyBrokerInstaller(Paths, Fs, brokerExe);
            CatalogService = new CodexModelCatalogService(Fs, Paths);

            ChatGptSwitch = new SwitchService(Vault, TestAccountRegistry.CreateLoaded(ProfileStore, Clock, Audit), Fs, Proc, Config, Clock, Audit, Paths.Codex, Paths.BackupsDir);
            PlanBuilder = new SwitchPlanBuilder(ApiStore, SecretStore, BrokerInstaller, RoutingStore, Paths.Codex);
            Executor = new SwitchTransactionExecutor(
                ChatGptSwitch,
                RoutingStore,
                ApiStore,
                Proc,
                Fs,
                Clock,
                Audit,
                Paths.Codex,
                modelCatalogService: CatalogService,
                runtimeModelCatalogVerifier: includeRuntimeVerifier ? RuntimeVerifier : null,
                allowGlobalProcessControlOverride: allowGlobalProcessControl,
                profileRoutingProjection: useProfileRoutingProjection ? new ApiProfileRoutingProjection(Paths, Fs, SecretStore) : null);
            Facade = new CodexTargetSwitchService(PlanBuilder, Executor);
        }

        public void SetInitialConfig(string modelProvider = "openai", string model = "gpt-5.6-sol")
        {
            var content = $"model_provider = \"{modelProvider}\"\nmodel = \"{model}\"\n";
            Fs.WriteAllTextAtomic(Paths.Codex.ConfigTomlPath, content);
        }

        public void Dispose() => Dir.Dispose();
    }

    private static SwitchExecutionOptions DefaultOpts =>
        new(CloseReopenMode.DoNothing, TimeSpan.FromSeconds(1), BackupsToKeep: 10);

    private sealed class RecordingRuntimeModelCatalogVerifier : ICodexRuntimeModelCatalogVerifier
    {
        public int VerificationCalls { get; private set; }
        public bool Succeed { get; set; } = true;
        public string? LastExpectedProvider { get; private set; }
        public string? LastExpectedModel { get; private set; }
        public IReadOnlyCollection<string> LastExpectedModels { get; private set; } = [];
        public TaskCompletionSource<bool>? VerificationEntered { get; set; }
        public TaskCompletionSource<bool>? ContinueVerification { get; set; }

        public async Task<CodexRuntimeModelCatalogVerification> VerifyAsync(
            string expectedProvider,
            string expectedSelectedModel,
            IReadOnlyCollection<string> expectedEnabledModels,
            CancellationToken cancellationToken = default)
        {
            VerificationCalls++;
            LastExpectedProvider = expectedProvider;
            LastExpectedModel = expectedSelectedModel;
            LastExpectedModels = expectedEnabledModels.ToArray();
            if (VerificationEntered is not null && ContinueVerification is not null)
            {
                VerificationEntered.TrySetResult(true);
                await ContinueVerification.Task.ConfigureAwait(false);
            }

            return new CodexRuntimeModelCatalogVerification(
                Succeed,
                expectedEnabledModels.ToArray(),
                Succeed ? null : "Injected model/list verification failure.");
        }

        public Task<CodexRuntimeModelCatalogVerification> VerifyAtHomeAsync(
            string codexHome,
            string expectedProvider,
            string expectedSelectedModel,
            IReadOnlyCollection<string> expectedEnabledModels,
            CancellationToken cancellationToken = default) =>
            VerifyAsync(expectedProvider, expectedSelectedModel, expectedEnabledModels, cancellationToken);
    }

    private static ApiProviderProfile CreateSelectableProfile()
    {
        var id = Guid.NewGuid();
        return new ApiProviderProfile
        {
            Id = id,
            EndpointId = Guid.NewGuid(),
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "Quick model test",
            BaseUrl = "https://api.example.test/v1",
            SelectedModel = "model-a",
            ModelInventory = new ApiProviderModelInventory
            {
                SelectedModel = "model-a",
                Models =
                [
                    new ApiProviderModelItem { Slug = "model-a", Enabled = true, Availability = ModelAvailability.Reported },
                    new ApiProviderModelItem { Slug = "model-b", Enabled = true, Availability = ModelAvailability.Reported },
                    new ApiProviderModelItem { Slug = "model-b:free", Enabled = true, Availability = ModelAvailability.Unknown, DiscoverySource = ModelDiscoverySource.Manual },
                    new ApiProviderModelItem { Slug = "model-disabled", Enabled = false, Availability = ModelAvailability.Reported },
                    new ApiProviderModelItem { Slug = "model-stale", Enabled = true, Availability = ModelAvailability.NotReported },
                ],
            },
        };
    }

    [Fact]
    public async Task SwitchProjectsModelAndTimingsFromTheProfileAndDoesNotRestoreRemovedLegacyValues()
    {
        using var env = new TestEnvironment(useProfileRoutingProjection: true);
        env.SetInitialConfig();
        var profile = CreateSelectableProfile();
        profile.ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 300000, AutoCompactTokenLimit = 244800 };
        profile.TransportOverrides = new ApiProviderTransportOverrides { RequestMaxRetries = 2, StreamIdleTimeoutMs = 12000 };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "fixture-key");
        var profileFiles = env.Paths.GetCodexProfileFiles(profile.Id, api: true);
        profileFiles.EnsureConfiguration();
        var template = File.ReadAllText(profileFiles.ConfigurationPath);
        var providerId = profile.StableCodexProviderId;
        File.WriteAllText(profileFiles.ConfigurationPath, template +
            $"\nmodel = 'model-b'\nmodel_context_window = 272000\n[model_providers.{providerId}]\nrequest_max_retries = 0\n");

        var first = await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, first.Outcome);
        Assert.Equal("model-b", env.RuntimeVerifier.LastExpectedModel);
        var firstConfig = File.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(new CodexProfileModelSettings("model-b", null, 272000, 244800), CodexProfileConfiguration.ReadModelSettings(firstConfig));
        var firstRoute = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).ManagedProviders[providerId];
        Assert.Equal(0UL, firstRoute.RequestMaxRetries);
        Assert.Equal(12000UL, firstRoute.StreamIdleTimeoutMs);
        Assert.Equal(profile.BaseUrl, firstRoute.BaseUrl);

        File.WriteAllText(profileFiles.ConfigurationPath, template +
            $"\nmodel_context_window = 260000\n[model_providers.{providerId}]\nstream_idle_timeout_ms = 16000\n");
        var second = await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, second.Outcome);
        var secondConfig = File.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(new CodexProfileModelSettings("model-a", null, 260000, null), CodexProfileConfiguration.ReadModelSettings(secondConfig));
        var secondRoute = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).ManagedProviders[providerId];
        Assert.Null(secondRoute.RequestMaxRetries);
        Assert.Equal(16000UL, secondRoute.StreamIdleTimeoutMs);
    }

    [Theory]
    [InlineData("model = [")]
    [InlineData("model = 'model-disabled'")]
    [InlineData("model_provider = 'other'")]
    public async Task SwitchRefusesInvalidProfileBeforeChangingTheActiveConfiguration(string invalid)
    {
        using var env = new TestEnvironment(useProfileRoutingProjection: true);
        env.SetInitialConfig();
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "fixture-key");
        var profileFiles = env.Paths.GetCodexProfileFiles(profile.Id, api: true);
        profileFiles.EnsureConfiguration();
        File.AppendAllText(profileFiles.ConfigurationPath, $"\n{invalid}\n");
        var before = File.ReadAllBytes(env.Paths.Codex.ConfigTomlPath);

        var result = await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Failed, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(env.Paths.Codex.ConfigTomlPath));
        Assert.Equal(0, env.RuntimeVerifier.VerificationCalls);
    }

    [Fact]
    public async Task QuickModelSelection_InactiveProviderPersistsExactSlugWithoutChangingActiveConfiguration()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        var originalConfig = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        var originalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);

        var result = await env.Facade.SelectApiProviderModelAsync(profile.Id, "model-b:free", DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.False(result.ModelSelectionWasActiveTarget);
        var persisted = env.ApiStore.GetById(profile.Id)!;
        Assert.Equal("model-b:free", persisted.ModelInventory!.SelectedModel);
        Assert.Equal("model-b:free", persisted.GetEffectiveSelectedModel());
        Assert.Equal(originalConfig, env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath));
        var routingAfter = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(originalRouting.ModelProvider, routingAfter.ModelProvider);
        Assert.Equal(originalRouting.Model, routingAfter.Model);
        Assert.Equal(0, env.RuntimeVerifier.VerificationCalls);
        Assert.Equal(profile.Id, env.ApiStore.GetAll().Single().Id);
    }

    [Fact]
    public async Task QuickModelSelection_ActiveProviderAppliesExactModelAndVerifiesRuntime()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "synthetic-test-key");
        var activated = await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, activated.Outcome);
        var endpointId = env.ApiStore.GetById(profile.Id)!.EndpointId;
        var verificationCountBeforeSelection = env.RuntimeVerifier.VerificationCalls;

        var result = await env.Facade.SelectApiProviderModelAsync(profile.Id, "model-b:free", DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.True(result.ModelSelectionWasActiveTarget);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.True(result.DiagnosticTrace!.ActiveModelListVerified);
        Assert.Equal(profile.StableCodexProviderId, env.RuntimeVerifier.LastExpectedProvider);
        Assert.Equal("model-b:free", env.RuntimeVerifier.LastExpectedModel);
        Assert.Collection(
            env.RuntimeVerifier.LastExpectedModels.OrderBy(model => model, StringComparer.Ordinal),
            model => Assert.Equal("model-a", model),
            model => Assert.Equal("model-b", model),
            model => Assert.Equal("model-b:free", model));
        Assert.True(env.RuntimeVerifier.VerificationCalls > verificationCountBeforeSelection);
        Assert.Contains("model = \"model-b:free\"", env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath), StringComparison.Ordinal);
        var activeRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(profile.StableCodexProviderId, activeRouting.ModelProvider);
        Assert.Equal("model-b:free", activeRouting.Model);
        Assert.False(string.IsNullOrWhiteSpace(activeRouting.ModelCatalogJson));
        using var catalog = JsonDocument.Parse(env.Fs.ReadAllText(activeRouting.ModelCatalogJson));
        var stale = Assert.Single(catalog.RootElement.GetProperty("models").EnumerateArray(),
            model => model.GetProperty("slug").GetString() == "model-stale");
        Assert.Equal("hide", stale.GetProperty("visibility").GetString());
        Assert.True(File.Exists(activeRouting.ModelCatalogJson));
        Assert.Contains("model-b:free", File.ReadAllText(activeRouting.ModelCatalogJson!), StringComparison.Ordinal);
        var persisted = env.ApiStore.GetById(profile.Id)!;
        Assert.Equal("model-b:free", persisted.ModelInventory!.SelectedModel);
        Assert.Equal("model-b:free", persisted.GetEffectiveSelectedModel());
        Assert.Equal(endpointId, persisted.EndpointId);
        Assert.True(env.SecretStore.HasApiKey(endpointId!.Value));
        Assert.Single(env.ApiStore.GetAll());
    }

    [Fact]
    public async Task QuickModelSelection_WithIsolatedCodexHomeLeavesUnrelatedCodexProcessesRunning()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "synthetic-test-key");
        var unrelatedCodex = new CodexProcessInfo(
            4242,
            "ChatGPT",
            @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0.0_x64__test\app\ChatGPT.exe",
            null,
            CodexProcessKind.DesktopApp);
        env.Proc.Running.Add(unrelatedCodex);

        Assert.Equal(TargetSwitchOutcome.Success, (await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts)).Outcome);

        var result = await env.Facade.SelectApiProviderModelAsync(profile.Id, "model-b", DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.True(result.ModelSelectionWasActiveTarget);
        Assert.Equal(0, env.Proc.FindRunningCalls);
        Assert.False(env.Proc.CloseCalled);
        Assert.Single(env.Proc.Running);
        Assert.Equal(unrelatedCodex, env.Proc.Running[0]);
        Assert.Equal("model-b", env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).Model);
        Assert.True(env.RuntimeVerifier.VerificationCalls > 0);
    }

    [Fact]
    public async Task QuickModelSelection_SameActiveModelIsNoOpWithoutRuntimeVerification()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "synthetic-test-key");
        Assert.Equal(TargetSwitchOutcome.Success, (await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts)).Outcome);
        var originalConfig = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        var verificationCalls = env.RuntimeVerifier.VerificationCalls;

        var result = await env.Facade.SelectApiProviderModelAsync(profile.Id, "model-a", DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.NoOp, result.Outcome);
        Assert.True(result.ModelSelectionWasActiveTarget);
        Assert.Equal(verificationCalls, env.RuntimeVerifier.VerificationCalls);
        Assert.Equal(originalConfig, env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath));
    }

    [Fact]
    public async Task QuickModelSelection_RuntimeVerificationFailureRestoresPersistedModelAndRouting()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "synthetic-test-key");
        Assert.Equal(TargetSwitchOutcome.Success, (await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts)).Outcome);
        var originalConfig = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        env.RuntimeVerifier.Succeed = false;

        var result = await env.Facade.SelectApiProviderModelAsync(profile.Id, "model-b", DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.RolledBack, result.Outcome);
        Assert.True(result.ModelSelectionWasActiveTarget);
        var persisted = env.ApiStore.GetById(profile.Id)!;
        Assert.Equal("model-a", persisted.ModelInventory!.SelectedModel);
        Assert.Equal("model-a", persisted.GetEffectiveSelectedModel());
        Assert.Equal(originalConfig, env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath));
        Assert.Equal("model-a", env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).Model);
    }

    [Fact]
    public async Task QuickModelSelection_WithoutRuntimeVerifierFailsBeforeMutatingActiveSelection()
    {
        using var env = new TestEnvironment(includeRuntimeVerifier: false);
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "synthetic-test-key");
        Assert.Equal(TargetSwitchOutcome.Success, (await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts)).Outcome);
        var originalConfig = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);

        var result = await env.Facade.SelectApiProviderModelAsync(profile.Id, "model-b", DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Failed, result.Outcome);
        Assert.True(result.ModelSelectionWasActiveTarget);
        Assert.Equal("model-a", env.ApiStore.GetById(profile.Id)!.GetEffectiveSelectedModel());
        Assert.Equal(originalConfig, env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath));
    }

    [Fact]
    public async Task QuickModelSelectionAndProviderSwitch_ShareTheRoutingTransactionLock()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profileA = CreateSelectableProfile();
        var profileB = CreateSelectableProfile();
        profileB.Nickname = "Second provider";
        env.ApiStore.Save(profileA);
        env.ApiStore.Save(profileB);
        env.SecretStore.SaveApiKey(profileA.EndpointId!.Value, "synthetic-key-a");
        env.SecretStore.SaveApiKey(profileB.EndpointId!.Value, "synthetic-key-b");
        Assert.Equal(TargetSwitchOutcome.Success, (await env.Facade.SwitchToApiProviderAsync(profileA.Id, DefaultOpts)).Outcome);

        env.RuntimeVerifier.VerificationEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        env.RuntimeVerifier.ContinueVerification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectionTask = env.Facade.SelectApiProviderModelAsync(profileA.Id, "model-b", DefaultOpts);
        await env.RuntimeVerifier.VerificationEntered.Task;
        var switchTask = env.Facade.SwitchToApiProviderAsync(profileB.Id, DefaultOpts);

        Assert.False(switchTask.IsCompleted);
        env.RuntimeVerifier.ContinueVerification.TrySetResult(true);
        var selectionResult = await selectionTask;
        var switchResult = await switchTask;

        Assert.Equal(TargetSwitchOutcome.Success, selectionResult.Outcome);
        Assert.True(selectionResult.ModelSelectionWasActiveTarget);
        Assert.Equal(TargetSwitchOutcome.Success, switchResult.Outcome);
        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(profileB.StableCodexProviderId, finalRouting.ModelProvider);
        Assert.Equal("model-a", finalRouting.Model);
        Assert.Equal("model-b", env.ApiStore.GetById(profileA.Id)!.GetEffectiveSelectedModel());
    }

    [Fact]
    public void QuickModelSelection_RejectsDisabledUnlistedAndStaleModels()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);

        foreach (var slug in new[] { "model-disabled", "model-stale", "unknown-model", "MODEL-A" })
        {
            var plan = env.PlanBuilder.BuildApiProviderModelSelectionPlan(profile.Id, slug, DefaultOpts);
            Assert.IsType<InvalidSwitchPlan>(plan);
        }
    }

    [Fact]
    public async Task NewlyCreatedEndpointModel_SwitchActuallyChangesActiveTarget()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var endpointId = Guid.NewGuid();
        var modelProfileId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelProfileId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelProfileId),
            Nickname = "xAI Grok",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };

        env.ApiStore.Save(profile);
        // Secret is saved strictly under EndpointId (as created by new API provider flow)
        env.SecretStore.SaveApiKey(endpointId, "xai-api-key-live");

        var result = await env.Facade.SwitchToApiProviderAsync(modelProfileId, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.True(result.DiagnosticTrace.FinalTargetMatchesRequested);
        Assert.Equal(endpointId, result.DiagnosticTrace.SecretOwnerResolved);
        Assert.Equal(profile.StableCodexProviderId, result.DiagnosticTrace.EffectiveModelProvider);
        Assert.Equal("grok-4.6", result.DiagnosticTrace.EffectiveModel);

        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(profile.StableCodexProviderId, finalRouting.ModelProvider);
        Assert.Equal("grok-4.6", finalRouting.Model);
        Assert.NotNull(finalRouting.ModelCatalogJson);
        Assert.True(File.Exists(finalRouting.ModelCatalogJson));
    }

    [Fact]
    public async Task LegacyProvider_SwitchStillWorks()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var legacyProfileId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = legacyProfileId,
            EndpointId = null, // Legacy: no endpoint separation
            CatalogProviderId = "deepseek",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(legacyProfileId),
            Nickname = "Legacy DeepSeek",
            BaseUrl = "https://api.deepseek.com/v1",
            SelectedModel = "deepseek-chat"
        };

        env.ApiStore.Save(profile);
        // Secret is stored under profile.Id for legacy profiles
        env.SecretStore.SaveApiKey(legacyProfileId, "legacy-deepseek-key");

        var result = await env.Facade.SwitchToApiProviderAsync(legacyProfileId, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.True(result.DiagnosticTrace.FinalTargetMatchesRequested);
        Assert.Equal(legacyProfileId, result.DiagnosticTrace.SecretOwnerResolved);

        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(profile.StableCodexProviderId, finalRouting.ModelProvider);
        Assert.Equal("deepseek-chat", finalRouting.Model);
    }

    [Fact]
    public async Task LegacyToNewProvider_SwitchWorks_AndBackToLegacy()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        // 1. Setup Legacy Provider
        var legacyId = Guid.NewGuid();
        var legacyProf = new ApiProviderProfile
        {
            Id = legacyId,
            EndpointId = null,
            CatalogProviderId = "openai-custom",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(legacyId),
            Nickname = "Legacy Custom",
            BaseUrl = "https://api.custom.com/v1",
            SelectedModel = "custom-v1"
        };
        env.ApiStore.Save(legacyProf);
        env.SecretStore.SaveApiKey(legacyId, "legacy-key");

        // 2. Setup New Endpoint + Model Provider
        var endpointId = Guid.NewGuid();
        var newModelId = Guid.NewGuid();
        var newProf = new ApiProviderProfile
        {
            Id = newModelId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(newModelId),
            Nickname = "New Grok",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6"
        };
        env.ApiStore.Save(newProf);
        env.SecretStore.SaveApiKey(endpointId, "endpoint-key");

        // Switch to legacy first
        var res1 = await env.Facade.SwitchToApiProviderAsync(legacyId, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, res1.Outcome);
        var routing1 = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(legacyProf.StableCodexProviderId, routing1.ModelProvider);
        Assert.Equal("custom-v1", routing1.Model);

        // Switch legacy -> new
        var res2 = await env.Facade.SwitchToApiProviderAsync(newModelId, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, res2.Outcome);
        var routing2 = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(newProf.StableCodexProviderId, routing2.ModelProvider);
        Assert.Equal("grok-4.6", routing2.Model);

        // Switch new -> legacy
        var res3 = await env.Facade.SwitchToApiProviderAsync(legacyId, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, res3.Outcome);
        var routing3 = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(legacyProf.StableCodexProviderId, routing3.ModelProvider);
        Assert.Equal("custom-v1", routing3.Model);
    }

    [Fact]
    public async Task SameEndpointDifferentModel_IsNotNoOp_AndUpdatesModelAndCatalog()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var endpointId = Guid.NewGuid();
        var model1Id = Guid.NewGuid();
        var model2Id = Guid.NewGuid();

        var prof1 = new ApiProviderProfile
        {
            Id = model1Id,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(model1Id),
            Nickname = "xAI Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };

        var prof2 = new ApiProviderProfile
        {
            Id = model2Id,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(model2Id),
            Nickname = "xAI Grok 4.20",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.20",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 1000000 }
        };

        env.ApiStore.Save(prof1);
        env.ApiStore.Save(prof2);
        env.SecretStore.SaveApiKey(endpointId, "shared-endpoint-key");

        // Switch to model 1
        var res1 = await env.Facade.SwitchToApiProviderAsync(model1Id, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, res1.Outcome);

        // Switch to model 2 on the same endpoint
        var res2 = await env.Facade.SwitchToApiProviderAsync(model2Id, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, res2.Outcome);
        Assert.NotEqual(TargetSwitchOutcome.NoOp, res2.Outcome);

        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(prof2.StableCodexProviderId, finalRouting.ModelProvider);
        Assert.Equal("grok-4.20", finalRouting.Model);

        Assert.NotNull(finalRouting.ModelCatalogJson);
        var catalogJson = File.ReadAllText(finalRouting.ModelCatalogJson);
        using var doc = JsonDocument.Parse(catalogJson);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal("grok-4.20", model.GetProperty("slug").GetString());
        Assert.Equal(1000000L, model.GetProperty("context_window").GetInt64());
    }

    [Fact]
    public void NewModelConfig_ResolvesEndpointSecretOwner_InPlanBuilder()
    {
        using var env = new TestEnvironment();

        var endpointId = Guid.NewGuid();
        var modelProfileId = Guid.NewGuid();

        var profile = new ApiProviderProfile
        {
            Id = modelProfileId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelProfileId),
            Nickname = "xAI Grok",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6"
        };
        env.ApiStore.Save(profile);
        // Secret saved under EndpointId, NOT modelProfileId
        env.SecretStore.SaveApiKey(endpointId, "secret-under-endpoint");

        var plan = env.PlanBuilder.BuildApiProviderPlan(modelProfileId, DefaultOpts);

        Assert.IsType<ApiProviderSwitchPlan>(plan);
        var apiPlan = (ApiProviderSwitchPlan)plan;
        Assert.Equal(modelProfileId, apiPlan.TargetProfile.Id);
        Assert.Equal(endpointId, apiPlan.TargetProfile.EndpointId);
    }

    [Fact]
    public async Task NewTarget_WritesBothModelAndModelProvider_InConfigToml()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "minimax",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "MiniMax M2",
            BaseUrl = "https://api.minimax.chat/v1",
            SelectedModel = "abab6.5s-chat"
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "minimax-key");

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);

        var toml = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        Assert.Contains($"model_provider = \"{profile.StableCodexProviderId}\"", toml, StringComparison.Ordinal);
        Assert.Contains("model = \"abab6.5s-chat\"", toml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InventorySelectedModel_WinsOverLegacyProjectionWhenActivatingProfile()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "router-cheap",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "Router.Cheap",
            BaseUrl = "https://router.cheap/v1",
            SelectedModel = "gpt-5.6-sol",
            ModelInventory = new ApiProviderModelInventory
            {
                SelectedModel = "gpt-6-luna",
                Models =
                [
                    new ApiProviderModelItem
                    {
                        Slug = "gpt-5.6-sol",
                        Enabled = true,
                        DiscoverySource = ModelDiscoverySource.Discovered,
                        Availability = ModelAvailability.Reported,
                    },
                    new ApiProviderModelItem
                    {
                        Slug = "gpt-6-luna",
                        Enabled = true,
                        DiscoverySource = ModelDiscoverySource.Discovered,
                        Availability = ModelAvailability.Reported,
                    },
                ],
            },
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "router-cheap-key");

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.Equal("gpt-6-luna", result.DiagnosticTrace.EffectiveModel);
        Assert.Equal("gpt-6-luna", env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).Model);

        var reloaded = env.ApiStore.GetById(modelId);
        Assert.NotNull(reloaded);
        Assert.Equal("gpt-6-luna", reloaded.ModelInventory!.SelectedModel);
        Assert.Equal("gpt-6-luna", reloaded.SelectedModel);
    }

    [Fact]
    public void CatalogService_UnknownModel_LeavesUnsupportedReasoningUnspecified()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(new PhysicalFileSystem(), paths);

        var catalogPath = service.EnsureModelCatalog("unknown-fallback-model", 500000);
        Assert.NotNull(catalogPath);
        Assert.True(File.Exists(catalogPath));

        var json = File.ReadAllText(catalogPath);
        using var doc = JsonDocument.Parse(json);
        var models = doc.RootElement.GetProperty("models");
        Assert.True(models.GetArrayLength() > 0);

        foreach (var m in models.EnumerateArray())
        {
            Assert.True(m.TryGetProperty("slug", out _));
            Assert.True(m.TryGetProperty("context_window", out _));
            Assert.True(m.TryGetProperty("max_context_window", out _));
            Assert.True(m.TryGetProperty("shell_type", out var shellType));
            Assert.Equal("unified_exec", shellType.GetString());

            Assert.True(m.TryGetProperty("supported_reasoning_levels", out var reasoningLevels));
            Assert.Equal(JsonValueKind.Array, reasoningLevels.ValueKind);
            Assert.Empty(reasoningLevels.EnumerateArray());
            Assert.False(m.TryGetProperty("default_reasoning_level", out _));
        }
    }

    [Fact]
    public async Task ApiProviderStore_GetAll_DetectsCredentialUnderEndpointId()
    {
        using var env = new TestEnvironment();

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "test",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "Test Model",
            BaseUrl = "https://api.test.com/v1",
            SelectedModel = "test-model",
            Status = ApiProviderProfileStatus.Active
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "valid-key-for-endpoint");

        var all = env.ApiStore.GetAll();
        var found = Assert.Single(all);
        // Must NOT be set to CredentialMissing because the secret is valid under EndpointId
        Assert.Equal(ApiProviderProfileStatus.Active, found.Status);
    }

    [Fact]
    public async Task FailedPostcondition_RollsBackPreviousTarget()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");
        var initialToml = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "test",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "Postcondition Test",
            BaseUrl = "https://api.test.com/v1",
            SelectedModel = "test-model"
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "valid-key");

        // Inject postcondition failure: simulate postRouting reading corrupted/tampered model_provider
        env.Fs.OnTextWrittenAtomically = (path, _) =>
        {
            if (path.Equals(env.Paths.Codex.ConfigTomlPath, StringComparison.OrdinalIgnoreCase))
            {
                env.Fs.OnReadAllBytes = readPath => readPath.Equals(path, StringComparison.OrdinalIgnoreCase)
                    ? "model_provider = \"tampered_provider\"\nmodel = \"test-model\"\n"u8.ToArray()
                    : null;
            }
        };

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.RolledBack, result.Outcome);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.False(result.DiagnosticTrace.FinalTargetMatchesRequested);
        Assert.Contains("Postcondition failed", result.DiagnosticTrace.PostconditionFailureReason, StringComparison.OrdinalIgnoreCase);

        // Turn off the fault injector to verify the rollback restored original file
        env.Fs.OnReadAllBytes = null;
        var restoredToml = env.Fs.ReadAllText(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(initialToml, restoredToml);
    }

    [Fact]
    public async Task ExternalEditBeforeGlobalProjectionCommitIsNotOverwrittenOrRolledBack()
    {
        using var env = new TestEnvironment(useProfileRoutingProjection: true);
        env.SetInitialConfig();
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "fixture-key");
        const string externalEdit = "model_provider = 'openai'\nmodel = 'external'\n# external edit\n";
        var activeConfig = env.Paths.Codex.ConfigTomlPath;
        var catalog = env.Paths.GetCodexProfileFiles(profile.Id, api: true).CatalogPath;
        env.Fs.OnTextWrittenAtomically = (path, _) =>
        {
            if (path.Equals(catalog, StringComparison.OrdinalIgnoreCase)) File.WriteAllText(activeConfig, externalEdit);
        };

        var result = await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Failed, result.Outcome);
        Assert.Contains("changed during the switch", result.Message);
        Assert.Equal(externalEdit, File.ReadAllText(activeConfig));
        Assert.Equal(0, env.RuntimeVerifier.VerificationCalls);
    }

    [Fact]
    public async Task CatalogHashChange_WithIsolatedHome_RequiresRuntimeReloadWithoutClosingUnrelatedProcesses()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var runningApp = new CodexProcessInfo(101, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running.Add(runningApp);

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "xai-key");

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.True(result.DiagnosticTrace.CatalogChanged);
        Assert.True(result.DiagnosticTrace.RuntimeRestartRequired);
        Assert.False(env.Proc.CloseCalled);
        Assert.Equal(0, env.Proc.FindRunningCalls);
        Assert.Contains(runningApp, env.Proc.Running);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApiSwitch_AbortsBeforeCatalogAndRoutingWithoutConfirmedExit(bool confirmed)
    {
        using var env = new TestEnvironment(allowGlobalProcessControl: true);
        env.SetInitialConfig();
        var profile = CreateSelectableProfile();
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(profile.EndpointId!.Value, "fixture-key");
        env.Proc.Running = [new(42, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp)];
        env.Proc.PrimaryGracefulCloseSucceeds = false;
        var configBefore = env.Fs.ReadAllBytes(env.Paths.Codex.ConfigTomlPath);

        var result = await env.Facade.SwitchToApiProviderAsync(profile.Id, DefaultOpts with { PrimaryRestartConfirmed = confirmed });

        Assert.Equal(TargetSwitchOutcome.AbortedProcessRemnant, result.Outcome);
        Assert.Equal(confirmed, env.Proc.CloseCalled);
        Assert.Empty(env.Proc.Relaunched);
        Assert.Equal(0, env.RuntimeVerifier.VerificationCalls);
        Assert.Equal(configBefore, env.Fs.ReadAllBytes(env.Paths.Codex.ConfigTomlPath));
    }

    [Fact]
    public async Task ReturnToChatGpt_WithIsolatedCodexHomeLeavesUnrelatedCodexProcessesRunning()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("synthetic-provider", "model-a");

        var unrelatedCodex = new CodexProcessInfo(
            4243,
            "ChatGPT",
            @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0.0_x64__test\app\ChatGPT.exe",
            null,
            CodexProcessKind.DesktopApp);
        env.Proc.Running.Add(unrelatedCodex);

        var result = await env.Facade.SwitchToChatGptAsync(
            targetChatGptProfileId: null,
            allChatGptProfiles: [],
            options: new SwitchExecutionOptions(CloseReopenMode.Automatic, TimeSpan.FromSeconds(1), BackupsToKeep: 10));

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.Equal("openai", env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).ModelProvider);
        Assert.Equal(0, env.Proc.FindRunningCalls);
        Assert.False(env.Proc.CloseCalled);
        Assert.Contains(unrelatedCodex, env.Proc.Running);
    }

    [Fact]
    public async Task UnchangedCatalog_DoesNotRestartUnnecessarily()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var runningApp = new CodexProcessInfo(102, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running.Add(runningApp);

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "deepseek",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "DeepSeek No Catalog",
            BaseUrl = "https://api.deepseek.com/v1",
            SelectedModel = "deepseek-chat",
            ModelInventory = new ApiProviderModelInventory
            {
                SelectedModel = "deepseek-chat",
                Models =
                [
                    new ApiProviderModelItem
                    {
                        Slug = "deepseek-chat",
                        DisplayName = "DeepSeek Chat",
                        Enabled = true,
                        DiscoverySource = ModelDiscoverySource.Discovered,
                        Availability = ModelAvailability.Reported,
                    }
                ]
            }
        };
        var existingCatalog = env.CatalogService.EnsureProfileModelCatalog(profile, "deepseek-chat");
        Assert.False(string.IsNullOrWhiteSpace(existingCatalog));
        var escapedCatalog = existingCatalog!.Replace("\\", "\\\\", StringComparison.Ordinal);
        env.Fs.WriteAllTextAtomic(
            env.Paths.Codex.ConfigTomlPath,
            $"model_provider = \"{profile.StableCodexProviderId}\"\nmodel = \"deepseek-chat\"\nmodel_catalog_json = \"{escapedCatalog}\"\n");
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "ds-key");

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.NotNull(result.DiagnosticTrace);
        Assert.False(result.DiagnosticTrace.CatalogChanged);
        Assert.False(result.DiagnosticTrace.RuntimeRestartRequired);
        Assert.False(env.Proc.CloseCalled);
        Assert.Equal(existingCatalog, env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).ModelCatalogJson);
    }

    [Fact]
    public async Task ConfirmedSwitch_CannotSilentlyLeaveOldTargetActive()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        // Profile with missing credential
        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "Missing Credential",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6"
        };
        env.ApiStore.Save(profile);
        // DO NOT save API key -> missing credential

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);

        // Must fail with a non-success outcome, error message, and NOT leave old target silently active as success
        Assert.NotEqual(TargetSwitchOutcome.Success, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.Contains("credential", result.Message, StringComparison.OrdinalIgnoreCase);

        // Effective config must remain untouched
        var routing = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal("openai", routing.ModelProvider);
        Assert.Equal("gpt-5.6-sol", routing.Model);
    }

    [Fact]
    public async Task Restart_RestoresNewEndpointAndModelTarget()
    {
        using var env = new TestEnvironment();
        env.SetInitialConfig("openai", "gpt-5.6-sol");

        var endpointId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = modelId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(modelId),
            Nickname = "xAI Grok",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6"
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(endpointId, "xai-key");

        var result = await env.Facade.SwitchToApiProviderAsync(modelId, DefaultOpts);
        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);

        // Simulate app restart: fresh store instances from disk
        var freshApiStore = new ApiProviderStore(env.Fs, env.Paths.ApiProvidersPath, env.SecretStore);
        var freshRoutingStore = ControlCenterRoutingConfig.Create(env.Fs, env.Paths);

        var restoredRouting = freshRoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal(profile.StableCodexProviderId, restoredRouting.ModelProvider);
        Assert.Equal("grok-4.6", restoredRouting.Model);

        var matchingProfile = freshApiStore.GetByStableCodexProviderId(restoredRouting.ModelProvider!);
        Assert.NotNull(matchingProfile);
        Assert.Equal(modelId, matchingProfile.Id);
        Assert.Equal(endpointId, matchingProfile.EndpointId);
        Assert.Equal("grok-4.6", matchingProfile.SelectedModel);
    }

    [Fact]
    public void AddModelFromThisEndpoint_PreservesEndpointSecretOwnership()
    {
        using var env = new TestEnvironment();

        var endpointId = Guid.NewGuid();
        var originalModelId = Guid.NewGuid();
        var originalProfile = new ApiProviderProfile
        {
            Id = originalModelId,
            EndpointId = endpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(originalModelId),
            Nickname = "xAI Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6"
        };
        env.ApiStore.Save(originalProfile);
        env.SecretStore.SaveApiKey(endpointId, "shared-secret-123");

        // Add second model under same endpoint
        var newModelId = Guid.NewGuid();
        var secondProfile = new ApiProviderProfile
        {
            Id = newModelId,
            EndpointId = originalProfile.EndpointId ?? originalProfile.Id,
            CatalogProviderId = originalProfile.CatalogProviderId,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(newModelId),
            Nickname = "xAI Grok 4.20",
            BaseUrl = originalProfile.BaseUrl,
            SelectedModel = "grok-4.20"
        };
        env.ApiStore.Save(secondProfile);

        // Both profiles must resolve valid credentials via endpointId
        var plan1 = env.PlanBuilder.BuildApiProviderPlan(originalModelId, DefaultOpts);
        var plan2 = env.PlanBuilder.BuildApiProviderPlan(newModelId, DefaultOpts);

        Assert.IsType<ApiProviderSwitchPlan>(plan1);
        Assert.IsType<ApiProviderSwitchPlan>(plan2);
    }

    [Fact]
    public void CloneWithNewKey_AssignsNewEndpointAndSecret()
    {
        using var env = new TestEnvironment();

        var originalEndpointId = Guid.NewGuid();
        var originalModelId = Guid.NewGuid();
        var originalProfile = new ApiProviderProfile
        {
            Id = originalModelId,
            EndpointId = originalEndpointId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(originalModelId),
            Nickname = "xAI Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6"
        };
        env.ApiStore.Save(originalProfile);
        env.SecretStore.SaveApiKey(originalEndpointId, "original-key");

        // Clone with new key: must create new endpoint ID and store new key
        var clonedModelId = Guid.NewGuid();
        var newEndpointId = Guid.NewGuid();
        var clonedProfile = new ApiProviderProfile
        {
            Id = clonedModelId,
            EndpointId = newEndpointId,
            CatalogProviderId = originalProfile.CatalogProviderId,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(clonedModelId),
            Nickname = "xAI Grok (New Key)",
            BaseUrl = originalProfile.BaseUrl,
            SelectedModel = "grok-4.6"
        };
        env.SecretStore.SaveApiKey(newEndpointId, "new-secret-456");
        env.ApiStore.Save(clonedProfile);

        var plan = env.PlanBuilder.BuildApiProviderPlan(clonedModelId, DefaultOpts);
        Assert.IsType<ApiProviderSwitchPlan>(plan);

        Assert.True(env.SecretStore.HasApiKey(newEndpointId));
        Assert.True(env.SecretStore.HasApiKey(originalEndpointId));
    }
}
