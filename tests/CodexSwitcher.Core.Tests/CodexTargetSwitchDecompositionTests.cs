using CodexSwitcher.Infra.Codex.Routing;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using System.Security.Cryptography;
using System.Text.Json;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Routing.Services;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Codex.Runtime;
using Xunit;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexTargetSwitchDecompositionTests
{
    private sealed class DecompositionTestEnv : IDisposable
    {
        public TempDir Dir { get; } = new();
        public FaultInjectingFileSystem Fs { get; }
        public VaultService Vault { get; }
        public ProfileStore ProfileStore { get; }
        public AccountRegistry Registry { get; }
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
        public SwitchPlanBuilder PlanBuilder { get; }
        public SwitchTransactionExecutor Executor { get; }
        public CodexTargetSwitchService Facade { get; }
        public List<ProfileMetadata> ChatGptProfiles => Registry.Profiles.ToList();

        public DecompositionTestEnv(bool allowGlobalProcessControl = false,
            Func<ActiveTarget, bool, CancellationToken, ValueTask<IMainDesktopSwitchTransition>>? acquireMainDesktopTransition = null)
        {
            Fs = new FaultInjectingFileSystem(new PhysicalFileSystem());
            var brokerExe = TestKeyBrokerLocator.FindKeyBrokerBinary();
            Paths = new AppPaths(Dir.Root, Path.Combine(Dir.Root, ".codex"));
            Paths.EnsureDirectories();
            Directory.CreateDirectory(Paths.Codex.CodexHome);

            var protector = new DpapiSecretProtector();
            Vault = new VaultService(protector, Fs, Paths.VaultDir);
            ProfileStore = new ProfileStore(Fs, Paths.ProfilesPath);
            Registry = new AccountRegistry(ProfileStore, Clock, Audit);
            SecretStore = new ApiKeySecretStore(protector, Fs, Paths.ApiKeysDir);
            ApiStore = new ApiProviderStore(Fs, Paths.ApiProvidersPath, SecretStore);
            RoutingStore = ControlCenterRoutingConfig.Create(Fs, Paths);
            BrokerInstaller = new KeyBrokerInstaller(Paths, Fs, brokerExe);
            CatalogService = new CodexModelCatalogService(Fs, Paths);

            ChatGptSwitch = new SwitchService(Vault, Registry, Fs, Proc, Config, Clock, Audit, Paths.Codex, Paths.BackupsDir);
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
                allowGlobalProcessControlOverride: allowGlobalProcessControl,
                acquireMainDesktopTransition: acquireMainDesktopTransition);
            Facade = new CodexTargetSwitchService(PlanBuilder, Executor);
        }

        public ProfileMetadata AddChatGptProfile(string nick, byte[] authBytes, bool active)
        {
            var p = new ProfileMetadata
            {
                Id = Guid.NewGuid(),
                Nickname = nick,
                AccountEmail = $"{nick.ToLowerInvariant()}@example.com",
                CreatedAt = Clock.UtcNow,
                IsActive = active,
                HealthStatus = HealthStatus.Valid,
            };
            p.BlobFingerprint = Vault.SaveBlob(p.Id, authBytes);
            return Registry.Add(p);
        }

        public void SetActiveSlot(byte[] bytes) => Fs.WriteAllBytesAtomic(Paths.Codex.ActiveAuthPath, bytes);
        public byte[] ReadActiveSlot() => Fs.ReadAllBytes(Paths.Codex.ActiveAuthPath);

        public void Dispose() => Dir.Dispose();
    }

    private static SwitchExecutionOptions AutoOpts =>
        new(CloseReopenMode.Automatic, TimeSpan.FromSeconds(1), BackupsToKeep: 10);

    private static SwitchExecutionOptions DoNothingOpts =>
        new(CloseReopenMode.DoNothing, TimeSpan.FromSeconds(1), BackupsToKeep: 10);

    [Fact]
    public void SwitchPlanBuilder_BuildApiProviderPlan_ValidProfile_ContainsZeroSecrets()
    {
        using var env = new DecompositionTestEnv();
        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            CatalogProviderId = "test-prov",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "Test Prov",
            BaseUrl = "https://api.test/v1",
            SelectedModel = "gpt-5.6-sol"
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(id, "super-secret-key-12345");

        var plan = env.PlanBuilder.BuildApiProviderPlan(id, DoNothingOpts);

        Assert.IsType<ApiProviderSwitchPlan>(plan);
        var apiPlan = (ApiProviderSwitchPlan)plan;
        Assert.Equal(id, apiPlan.TargetProfile.Id);
        Assert.Equal("gpt-5.6-sol", apiPlan.TargetProfile.SelectedModel);
        Assert.NotNull(apiPlan.BrokerPath);

        // Assert plan record type does not define any secret properties or fields
        var properties = typeof(ApiProviderSwitchPlan).GetProperties();
        Assert.DoesNotContain(properties, p => p.Name.Contains("Key", StringComparison.OrdinalIgnoreCase) && p.PropertyType == typeof(string));
        Assert.DoesNotContain(properties, p => p.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, p => p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SwitchPlanBuilder_BuildApiProviderPlan_MissingKey_ReturnsInvalidPlanAndMarksCredentialMissing()
    {
        using var env = new DecompositionTestEnv();
        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            CatalogProviderId = "test-prov",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "No Key Prov"
        };
        env.ApiStore.Save(profile);
        // Do not save secret

        var plan = env.PlanBuilder.BuildApiProviderPlan(id, DoNothingOpts);

        Assert.IsType<InvalidSwitchPlan>(plan);
        var invalid = (InvalidSwitchPlan)plan;
        Assert.Equal(ErrorCategory.DecryptionFailed, invalid.Category);
        Assert.Contains("missing", invalid.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var savedProfile = env.ApiStore.GetById(id);
        Assert.Equal(ApiProviderProfileStatus.CredentialMissing, savedProfile!.Status);
    }

    [Fact]
    public void SwitchPlanBuilder_BuildChatGptPlan_DistinguishesModesCorrectly()
    {
        using var env = new DecompositionTestEnv();
        var aBytes = Sample.AuthJson(accountId: "acct_A");
        var bBytes = Sample.AuthJson(accountId: "acct_B");
        var a = env.AddChatGptProfile("A", aBytes, active: true);
        var b = env.AddChatGptProfile("B", bBytes, active: false);

        // Case 1: Account switch (A -> B)
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, "model_provider = \"openai\"\n");
        var plan1 = env.PlanBuilder.BuildChatGptPlan(b.Id, env.ChatGptProfiles, AutoOpts);
        Assert.IsType<ChatGptAccountSwitchPlan>(plan1);

        // Case 2: Same account, but API routing active -> ReturnRouting
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, "model_provider = \"switchboard_custom\"\n");
        var plan2 = env.PlanBuilder.BuildChatGptPlan(a.Id, env.ChatGptProfiles, AutoOpts);
        Assert.IsType<ChatGptReturnRoutingSwitchPlan>(plan2);

        // Case 3: Same account, OpenAI already active -> NoOp
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, "model_provider = \"openai\"\n");
        var plan3 = env.PlanBuilder.BuildChatGptPlan(a.Id, env.ChatGptProfiles, AutoOpts);
        Assert.IsType<ChatGptNoOpSwitchPlan>(plan3);
    }

    [Fact]
    public async Task SwitchCompensationCoordinator_CompensatesConfigAndProcessesInReverseOrder()
    {
        using var env = new DecompositionTestEnv();
        var originalToml = "model_provider = \"original\"\n";
        var modifiedToml = "model_provider = \"mutated\"\n";
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, modifiedToml);

        var coordinator = new SwitchCompensationCoordinator(env.RoutingStore, env.Proc, env.Audit, env.Paths.Codex);
        coordinator.RegisterConfigBackup(System.Text.Encoding.UTF8.GetBytes(originalToml));

        var procInfo = new CodexProcessInfo(555, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        coordinator.RegisterCapturedProcesses([procInfo]);

        await coordinator.CompensateAsync("test-action", "forced failure");

        // config restored
        Assert.Equal(originalToml, File.ReadAllText(env.Paths.Codex.ConfigTomlPath));
        // desktop relaunched
        Assert.Contains(env.Proc.Relaunched, p => p.Pid == 555);
        // audit recorded
        Assert.Contains(env.Audit.Entries, r => r.Action == "test-action" && r.Outcome == "rolled-back");
    }

    [Fact]
    public async Task SwitchTransactionExecutor_TamperedAuthJsonDuringApiSwitch_TriggersRollback()
    {
        using var env = new DecompositionTestEnv();
        var initialAuth = "{\"auth_mode\":\"original\"}"u8.ToArray();
        env.SetActiveSlot(initialAuth);

        var originalConfig = "model_provider = \"openai\"\n";
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, originalConfig);

        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            CatalogProviderId = "test-prov",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "Test Prov",
            BaseUrl = "https://api.test/v1",
            SelectedModel = "test-model"
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(id, "secret-key");

        // Tamper auth.json right when config is written by configuring Fs hook
        // We'll simulate tampering by changing auth.json before switch if we hook write
        var plan = (ApiProviderSwitchPlan)env.PlanBuilder.BuildApiProviderPlan(id, DoNothingOpts);

        // Mutate auth.json right before verification by using a fault in FileSystem:
        // When ActiveAuthPath is read the second time (post bytes), return tampered bytes
        var readCount = 0;
        env.Fs.OnReadAllBytes = path =>
        {
            if (path == env.Paths.Codex.ActiveAuthPath)
            {
                readCount++;
                if (readCount >= 2)
                {
                    return "{\"auth_mode\":\"TAMPERED\"}"u8.ToArray();
                }
            }
            return null;
        };

        var result = await env.Executor.ExecuteAsync(plan);

        Assert.Equal(TargetSwitchOutcome.RolledBack, result.Outcome);
        Assert.Contains("CRITICAL: auth.json bytes modified", result.Message);
        // Config.toml restored to original
        Assert.Equal(originalConfig, File.ReadAllText(env.Paths.Codex.ConfigTomlPath));
    }

    [Fact]
    public async Task CodexTargetSwitchService_SerializesConcurrentSwitchesViaSingleLock()
    {
        using var env = new DecompositionTestEnv();
        var initialAuth = "{\"auth_mode\":\"chatgpt\"}"u8.ToArray();
        env.SetActiveSlot(initialAuth);
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, "model_provider = \"openai\"\n");

        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var profA = new ApiProviderProfile { Id = idA, StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(idA), Nickname = "A", BaseUrl = "https://a.test/v1", SelectedModel = "model-a" };
        var profB = new ApiProviderProfile { Id = idB, StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(idB), Nickname = "B", BaseUrl = "https://b.test/v1", SelectedModel = "model-b" };

        env.ApiStore.Save(profA);
        env.ApiStore.Save(profB);
        env.SecretStore.SaveApiKey(idA, "key-a");
        env.SecretStore.SaveApiKey(idB, "key-b");

        // Launch concurrent switches to A and B
        var taskA = env.Facade.SwitchToApiProviderAsync(idA, DoNothingOpts);
        var taskB = env.Facade.SwitchToApiProviderAsync(idB, DoNothingOpts);

        var results = await Task.WhenAll(taskA, taskB);

        Assert.All(results, r => Assert.Equal(TargetSwitchOutcome.Success, r.Outcome));

        // Final state in config.toml is deterministically one of the two, not corrupt
        var finalState = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.True(finalState.ModelProvider == profA.StableCodexProviderId || finalState.ModelProvider == profB.StableCodexProviderId);
    }

    [Fact]
    public async Task SwitchToApiProvider_WhenCatalogIntroducedWithIsolatedHome_LeavesGlobalCodexProcessesRunning()
    {
        using var env = new DecompositionTestEnv();
        var auth = "{\"auth_mode\":\"chatgpt\"}"u8.ToArray();
        env.SetActiveSlot(auth);
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, "model_provider = \"openai\"\n");

        var runningApp = new CodexProcessInfo(101, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running.Add(runningApp);

        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "xAI Grok",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(id, "xai-key-123");

        // Execute with CloseReopenMode.DoNothing
        var result = await env.Facade.SwitchToApiProviderAsync(id, DoNothingOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.False(env.Proc.CloseCalled, "An isolated Codex home must not close processes discovered globally in the Windows session.");
        Assert.Contains(runningApp, env.Proc.Running);
        Assert.Empty(env.Proc.Relaunched);

        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.NotNull(finalRouting.ModelCatalogJson);
        Assert.True(File.Exists(finalRouting.ModelCatalogJson));

        var catalogJson = File.ReadAllText(finalRouting.ModelCatalogJson);
        using var doc = JsonDocument.Parse(catalogJson);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal(500000L, model.GetProperty("context_window").GetInt64());
        Assert.False(model.TryGetProperty("max_context_window", out _));
    }

    [Fact]
    public async Task SwitchToApiProvider_WhenCatalogChangedBetweenModelsWithIsolatedHome_LeavesGlobalCodexProcessesRunning()
    {
        using var env = new DecompositionTestEnv();
        var auth = "{\"auth_mode\":\"chatgpt\"}"u8.ToArray();
        env.SetActiveSlot(auth);

        var id46 = Guid.NewGuid();
        var prof46 = new ApiProviderProfile
        {
            Id = id46,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id46),
            Nickname = "Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };
        env.ApiStore.Save(prof46);
        env.SecretStore.SaveApiKey(id46, "key-46");

        var id420 = Guid.NewGuid();
        var prof420 = new ApiProviderProfile
        {
            Id = id420,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id420),
            Nickname = "Grok 4.20",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.20",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 1000000 }
        };
        env.ApiStore.Save(prof420);
        env.SecretStore.SaveApiKey(id420, "key-420");

        // First switch to 4.6
        await env.Facade.SwitchToApiProviderAsync(id46, DoNothingOpts);

        // Reset process manager tracking and add running app
        env.Proc.Reset();
        var runningApp = new CodexProcessInfo(202, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running = [runningApp];

        // Second switch: 4.6 -> 4.20 with DoNothingOpts
        var result = await env.Facade.SwitchToApiProviderAsync(id420, DoNothingOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.False(env.Proc.CloseCalled, "An isolated Codex home must not close processes discovered globally in the Windows session.");
        Assert.Contains(runningApp, env.Proc.Running);
        Assert.Empty(env.Proc.Relaunched);

        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.NotNull(finalRouting.ModelCatalogJson);
        var catalogJson = File.ReadAllText(finalRouting.ModelCatalogJson);
        using var doc = JsonDocument.Parse(catalogJson);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal("grok-4.20", model.GetProperty("slug").GetString());
        Assert.Equal(1000000L, model.GetProperty("context_window").GetInt64());
        Assert.False(model.TryGetProperty("max_context_window", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchToChatGpt_WhenReturningFromCatalogProvider_RequiresRestartConfirmation(bool confirmed)
    {
        using var env = new DecompositionTestEnv(allowGlobalProcessControl: true);
        var aBytes = Sample.AuthJson(accountId: "acct_chatgpt");
        var chatGptProfile = env.AddChatGptProfile("ChatGPT Main", aBytes, active: true);
        env.SetActiveSlot(aBytes);

        var apiId = Guid.NewGuid();
        var apiProf = new ApiProviderProfile
        {
            Id = apiId,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(apiId),
            Nickname = "Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };
        env.ApiStore.Save(apiProf);
        env.SecretStore.SaveApiKey(apiId, "xai-key");

        // Switch to Grok 4.6 with catalog
        await env.Facade.SwitchToApiProviderAsync(apiId, DoNothingOpts);

        var routingWithCatalog = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.NotNull(routingWithCatalog.ModelCatalogJson);

        // Reset process manager and set running process
        env.Proc.Reset();
        var runningApp = new CodexProcessInfo(303, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running = [runningApp];

        // Return to ChatGPT
        var result = await env.Facade.SwitchToChatGptAsync(chatGptProfile.Id, env.ChatGptProfiles,
            DoNothingOpts with { PrimaryRestartConfirmed = confirmed });

        if (!confirmed)
        {
            Assert.Equal(TargetSwitchOutcome.AbortedProcessRemnant, result.Outcome);
            Assert.False(env.Proc.CloseCalled);
            Assert.Empty(env.Proc.Relaunched);
            Assert.Equal(routingWithCatalog.Fingerprint, env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).Fingerprint);
            return;
        }

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.True(env.Proc.CloseCalled, "Running process must be closed when returning from catalog provider to ChatGPT.");
        Assert.Contains(env.Proc.Relaunched, p => p.Pid == 303);

        var finalRouting = env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath);
        Assert.Equal("openai", finalRouting.ModelProvider);
        Assert.Null(finalRouting.ModelCatalogJson);
    }

    [Fact]
    public async Task SwitchRoute_WhenSameProviderAndCatalogUnchanged_DoesNotRestartProcesses()
    {
        using var env = new DecompositionTestEnv();
        var auth = "{\"auth_mode\":\"chatgpt\"}"u8.ToArray();
        env.SetActiveSlot(auth);

        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            CatalogProviderId = "custom-router",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "Custom Router",
            BaseUrl = "https://router.primary/v1",
            SelectedRouteId = "primary",
            SelectedModel = "gpt-5.6-sol"
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(id, "router-key");

        await env.Facade.SwitchToApiProviderAsync(id, DoNothingOpts);

        // Setup running process
        env.Proc.Reset();
        var runningApp = new CodexProcessInfo(404, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running = [runningApp];

        // Route switch (same provider/model, no catalog change)
        var plan = new ApiRouteSwitchPlan(profile, "fallback", "https://router.fallback/v1", IsCurrentlyActiveInToml: true, DoNothingOpts);
        var result = await env.Executor.ExecuteAsync(plan);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.Empty(env.Proc.Relaunched);
        Assert.False(env.Proc.CloseCalled, "Route-only switch with unchanged catalog must not restart running processes.");
    }

    [Fact]
    public async Task PrimarySwitchRefusalLeavesActiveAuthAndConfigUntouched()
    {
        using var env = new DecompositionTestEnv(allowGlobalProcessControl: true,
            acquireMainDesktopTransition: (_, _, _) => throw new InvalidOperationException("Main is busy or unknown."));
        var original = "model_provider = \"openai\"\n";
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, original);
        var auth = "{\"auth_mode\":\"chatgpt\"}"u8.ToArray();
        env.SetActiveSlot(auth);
        var target = new ApiProviderProfile { Id = Guid.NewGuid(), SelectedModel = "test-model" };

        var result = await env.Executor.ExecuteAsync(new ApiProviderSwitchPlan(target, "unused", DoNothingOpts));

        Assert.Equal(TargetSwitchOutcome.AbortedProcessRemnant, result.Outcome);
        Assert.Equal(original, File.ReadAllText(env.Paths.Codex.ConfigTomlPath));
        Assert.Equal(auth, env.ReadActiveSlot());
        Assert.False(env.Proc.CloseCalled);
        Assert.Empty(env.Proc.Relaunched);
    }

    private sealed class DesktopTransition(bool managed, Func<Task>? onReopen = null) : IMainDesktopSwitchTransition
    {
        public bool StoppedManagedDesktop => managed;
        public bool Disposed { get; private set; }
        public int Reopens { get; private set; }

        public Task ReopenManagedAsync(CancellationToken cancellationToken)
        {
            Assert.True(managed);
            Assert.False(Disposed);
            Assert.Equal(0, Reopens++);
            return onReopen?.Invoke() ?? Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private static ApiProviderProfile AddSwitchApi(DecompositionTestEnv env)
    {
        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "Switch API",
            BaseUrl = "https://switch.test/v1",
            SelectedModel = "test-model",
            MultiplexerEnabled = true,
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(id, "synthetic-key");
        return profile;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GlobalApiSwitchReopensOnlyStoppedManagedAfterCommit(bool managed, bool failReopen)
    {
        DecompositionTestEnv? context = null;
        ApiProviderProfile? target = null;
        var transition = new DesktopTransition(managed, () =>
        {
            Assert.Equal(target!.StableCodexProviderId, context!.RoutingStore.ReadRoutingState(context.Paths.Codex.ConfigTomlPath).ModelProvider);
            return failReopen ? Task.FromException(new IOException("synthetic reopen failure")) : Task.CompletedTask;
        });
        using var env = context = new DecompositionTestEnv(allowGlobalProcessControl: true,
            acquireMainDesktopTransition: (requested, confirmed, _) =>
            {
                Assert.True(confirmed);
                Assert.Equal(target!.Id, Assert.IsType<ActiveTarget.Api>(requested).Profile.Id);
                Assert.Equal("openai", context!.RoutingStore.ReadRoutingState(context.Paths.Codex.ConfigTomlPath).ModelProvider);
                return ValueTask.FromResult<IMainDesktopSwitchTransition>(transition);
            });
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, "model_provider = \"openai\"\n");
        var auth = Sample.AuthJson(accountId: "test-original-account");
        env.SetActiveSlot(auth);
        target = AddSwitchApi(env);
        var bindings = new CodexThreadBindings(new CodexManagedWorkspace(env.Dir.Combine("main-workspace")));
        var original = bindings.BindNativeThread(Guid.NewGuid(), Guid.NewGuid());

        var result = await env.Facade.SwitchToApiProviderAsync(target.Id, DoNothingOpts with { ManagedRestartConfirmed = true });

        Assert.Equal(failReopen ? TargetSwitchOutcome.SuccessWithReopenWarning : TargetSwitchOutcome.Success, result.Outcome);
        Assert.Equal(target.StableCodexProviderId, env.RoutingStore.ReadRoutingState(env.Paths.Codex.ConfigTomlPath).ModelProvider);
        Assert.Equal(auth, env.ReadActiveSlot());
        Assert.Equal(original, bindings.Find(original.ThreadId));
        Assert.True(transition.Disposed);
        Assert.Equal(managed ? 1 : 0, transition.Reopens);
        Assert.False(env.Proc.CloseCalled);
        Assert.Empty(env.Proc.Relaunched);
    }

    [Fact]
    public async Task GlobalAccountSwitchReopensAfterNewAuthAndAccountLocksAreReleased()
    {
        DecompositionTestEnv? context = null;
        var nextAuth = Sample.AuthJson(accountId: "next-account");
        ProfileMetadata? target = null;
        var transition = new DesktopTransition(true, async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var account = await context!.ChatGptSwitch.Coordinator.LockAsync(target!.Id, deadline.Token);
            Assert.Equal(nextAuth, context.ReadActiveSlot());
            Assert.True(context.Registry.Find(target.Id)?.IsActive);
        });
        using var env = context = new DecompositionTestEnv(allowGlobalProcessControl: true,
            acquireMainDesktopTransition: (requested, confirmed, _) =>
            {
                Assert.True(confirmed);
                Assert.Equal(target!.Id, Assert.IsType<ActiveTarget.ChatGpt>(requested).ProfileId);
                return ValueTask.FromResult<IMainDesktopSwitchTransition>(transition);
            });
        var originalAuth = Sample.AuthJson(accountId: "original-account");
        env.AddChatGptProfile("Original", originalAuth, active: true);
        target = env.AddChatGptProfile("Next", nextAuth, active: false);
        env.SetActiveSlot(originalAuth);

        var result = await env.Facade.SwitchToChatGptAsync(target.Id, env.ChatGptProfiles,
            DoNothingOpts with { ManagedRestartConfirmed = true });

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.True(transition.Disposed);
        Assert.Equal(1, transition.Reopens);
        Assert.False(env.Proc.CloseCalled);
        Assert.Empty(env.Proc.Relaunched);
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("route-only")]
    [InlineData("model-only")]
    [InlineData("opt-out")]
    public async Task ManagedRestartConsentDoesNotLeakToOtherOperations(string operation)
    {
        using var env = new DecompositionTestEnv(allowGlobalProcessControl: true,
            acquireMainDesktopTransition: (_, consent, _) =>
            {
                Assert.False(consent);
                throw new MainDesktopSwitchRefusedException("Restart consent was not given.");
            });
        var target = AddSwitchApi(env);
        var confirmed = DoNothingOpts with { ManagedRestartConfirmed = true };
        var nested = new ApiProviderSwitchPlan(target, "unused", confirmed);
        CodexSwitchPlan plan = operation switch
        {
            "route-only" => new ApiRouteSwitchPlan(target, "next", "https://next.test/v1", true, confirmed),
            "model-only" => new ApiProviderModelSelectionPlan(target, "new", "old", true, false, nested),
            "opt-out" => nested with { Options = confirmed with { ReopenDesktopAfterSwitch = false } },
            _ => nested with { Options = DoNothingOpts with { PrimaryRestartConfirmed = true } },
        };

        var result = await env.Executor.ExecuteAsync(plan);

        Assert.Equal(TargetSwitchOutcome.AbortedProcessRemnant, result.Outcome);
        Assert.Equal("Restart consent was not given.", result.Message);
        Assert.False(File.Exists(env.Paths.Codex.ConfigTomlPath));
        Assert.False(env.Proc.CloseCalled);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("rollback")]
    [InlineData("external-race")]
    public async Task StoppedManagedDoesNotReopenOnUnverifiedSwitch(string scenario)
    {
        using var cancel = new CancellationTokenSource();
        var transition = new DesktopTransition(true);
        using var env = new DecompositionTestEnv(allowGlobalProcessControl: true,
            acquireMainDesktopTransition: (_, _, _) =>
            {
                if (scenario == "cancelled") cancel.Cancel();
                return ValueTask.FromResult<IMainDesktopSwitchTransition>(transition);
            });
        var target = AddSwitchApi(env);
        const string original = "model_provider = \"openai\"\n";
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, original);
        env.SetActiveSlot(Sample.AuthJson(accountId: "test-original-account"));
        if (scenario == "rollback") env.Fs.FailAtomicWriteForPath = env.Paths.Codex.ConfigTomlPath;
        if (scenario == "external-race") env.Proc.Running = [new(707, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp)];

        var result = await env.Facade.SwitchToApiProviderAsync(target.Id,
            DoNothingOpts with { ManagedRestartConfirmed = true }, cancel.Token);

        Assert.Equal(scenario == "rollback" ? TargetSwitchOutcome.RolledBack : TargetSwitchOutcome.AbortedProcessRemnant, result.Outcome);
        Assert.Contains("was not reopened", result.Message);
        Assert.Equal(original, File.ReadAllText(env.Paths.Codex.ConfigTomlPath));
        Assert.True(transition.Disposed);
        Assert.Equal(0, transition.Reopens);
        Assert.False(env.Proc.CloseCalled);
        Assert.Empty(env.Proc.Relaunched);
    }

    [Fact]
    public async Task SwitchToApiProvider_WithIsolatedHome_DoesNotInspectOrCloseGlobalProcessRemnants()
    {
        using var env = new DecompositionTestEnv();
        var auth = "{\"auth_mode\":\"chatgpt\"}"u8.ToArray();
        env.SetActiveSlot(auth);
        var originalConfig = "model_provider = \"openai\"\n";
        File.WriteAllText(env.Paths.Codex.ConfigTomlPath, originalConfig);

        var runningApp = new CodexProcessInfo(505, "Codex", @"C:\Apps\Codex\Codex.exe", null, CodexProcessKind.DesktopApp);
        env.Proc.Running = [runningApp];
        env.Proc.RemnantAfterClose = true; // Would be relevant only if this transaction owned the process scope.

        var id = Guid.NewGuid();
        var profile = new ApiProviderProfile
        {
            Id = id,
            CatalogProviderId = "xai",
            StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
            Nickname = "Grok 4.6",
            BaseUrl = "https://api.x.ai/v1",
            SelectedModel = "grok-4.6",
            ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 500000 }
        };
        env.ApiStore.Save(profile);
        env.SecretStore.SaveApiKey(id, "key-505");

        var result = await env.Facade.SwitchToApiProviderAsync(id, DoNothingOpts);

        Assert.Equal(TargetSwitchOutcome.Success, result.Outcome);
        Assert.NotEqual(originalConfig, File.ReadAllText(env.Paths.Codex.ConfigTomlPath));
        Assert.False(env.Proc.CloseCalled);
        Assert.Contains(runningApp, env.Proc.Running);
        Assert.Empty(env.Proc.Relaunched);
    }
}
