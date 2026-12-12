using Codex.RuntimeKit.Lifecycle;
using System.Diagnostics;
using System.Text.Json;
using CodexSwitcher.App.Composition;
using Codex.RuntimeKit.Configuration;
using Llm.ProviderKit.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodexSwitcher.Core.Tests;

public class SwitchboardCodexProcessRegistryTests
{
    [Fact]
    public void RegisterAndUnregister_TracksPidsCorrectly()
    {
        var registry = new SwitchboardCodexProcessRegistry();

        Assert.False(registry.IsOwnedProcess(12345));
        Assert.Empty(registry.GetOwnedProcessIds());

        registry.RegisterOwnedProcess(12345);
        Assert.True(registry.IsOwnedProcess(12345));
        Assert.Contains(12345, registry.GetOwnedProcessIds());

        registry.RegisterOwnedProcess(67890);
        Assert.Equal(2, registry.GetOwnedProcessIds().Count);

        registry.UnregisterOwnedProcess(12345);
        Assert.False(registry.IsOwnedProcess(12345));
        Assert.True(registry.IsOwnedProcess(67890));
        Assert.Single(registry.GetOwnedProcessIds());

        registry.UnregisterOwnedProcess(67890);
        Assert.Empty(registry.GetOwnedProcessIds());
    }

    [Fact]
    public void RegisterInvalidPid_Ignored()
    {
        var registry = new SwitchboardCodexProcessRegistry();
        registry.RegisterOwnedProcess(0);
        registry.RegisterOwnedProcess(-1);

        Assert.False(registry.IsOwnedProcess(0));
        Assert.False(registry.IsOwnedProcess(-1));
        Assert.Empty(registry.GetOwnedProcessIds());
    }

    [Fact]
    public async Task TerminateAllOwnedProcessesAsync_HandlesNonExistentOrExitedProcesses()
    {
        var registry = new SwitchboardCodexProcessRegistry();
        // 999999 is typically a non-existent PID
        registry.RegisterOwnedProcess(999999);

        await registry.TerminateAllOwnedProcessesAsync(TimeSpan.FromMilliseconds(200));

        // After attempted termination of dead PID, it should be unregistered
        Assert.False(registry.IsOwnedProcess(999999));
        Assert.Empty(registry.GetOwnedProcessIds());
    }

    [Fact]
    public async Task TerminateAllOwnedProcessesAsync_PreservesRecoveredDesktopAndRejectsMismatchedIdentity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex-home"), temp.Combine("legacy"));
        using var services = new ServiceCollection().AddSwitchboardServices(paths).BuildServiceProvider();
        using var owned = StartLongRunningLocalProcess();
        using var desktop = StartLongRunningLocalProcess();
        using var unrelated = StartLongRunningLocalProcess();

        try
        {
            var desktopManifest = SaveDesktopManifest(paths, desktop.Id, desktop.StartTime.ToUniversalTime());
            var unrelatedStart = unrelated.StartTime.ToUniversalTime();
            var mismatchedManifest = SaveDesktopManifest(paths, unrelated.Id, unrelatedStart.AddMilliseconds(250));
            var reusedPidManifest = SaveDesktopManifest(paths, unrelated.Id, unrelatedStart.AddMilliseconds(-250));
            var registry = services.GetRequiredService<ISwitchboardCodexProcessRegistry>();
            var launchService = services.GetRequiredService<ICodexLaunchService>();
            var session = Assert.Single(launchService.GetRunningSessions());
            Assert.Equal(desktop.Id, session.ProcessId);
            Assert.Equal(CodexLaunchRuntimeKind.Desktop, session.RuntimeKind);
            Assert.Contains(desktop.Id, registry.GetOwnedProcessTreeIds());
            Assert.False(registry.IsOwnedProcess(unrelated.Id));

            registry.RegisterOwnedProcess(owned);
            registry.RegisterOwnedProcess(desktop.Id);
            await registry.TerminateAllOwnedProcessesAsync(TimeSpan.FromSeconds(2));


            Assert.True(owned.HasExited);
            Assert.False(desktop.HasExited);
            Assert.False(unrelated.HasExited);
            Assert.Equal([desktop.Id], registry.GetOwnedProcessIds());
            Assert.True(File.Exists(desktopManifest));
            Assert.True(File.Exists(mismatchedManifest));
            Assert.False(File.Exists(reusedPidManifest));
        }
        finally
        {
            foreach (var process in new[] { owned, desktop, unrelated })
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchService_DoesNotStopRecoveredProcessOrTreatRecoveredDesktopAsReady(bool mainDesktop)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex-home"), temp.Combine("legacy"));
        using var services = new ServiceCollection().AddSwitchboardServices(paths).BuildServiceProvider();
        using var process = StartLongRunningLocalProcess();

        try
        {
            var manifest = SaveDesktopManifest(paths, process.Id, process.StartTime.ToUniversalTime(),
                desktop: mainDesktop, primary: mainDesktop);
            var launches = services.GetRequiredService<ICodexLaunchService>();
            var registry = services.GetRequiredService<ISwitchboardCodexProcessRegistry>();
            Assert.Equal(process.Id, Assert.Single(launches.GetRunningSessions()).ProcessId);

            if (mainDesktop)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => launches.OpenMainDesktopAsync());
                Assert.Contains("previous main Codex session", error.Message);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await launches.StopAllAsync(timeout.Token);
            await registry.TerminateAllOwnedProcessesAsync(TimeSpan.FromSeconds(2), timeout.Token);
            Assert.False(process.HasExited);
            Assert.True(File.Exists(manifest));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task LaunchService_ChangingConnectionCannotBypassPendingRecoveryInNonemptyHome()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex-home"), temp.Combine("legacy"));
        var profile = new CodexLaunchProfile
        {
            Name = "Persistent fixture",
            RuntimeKind = CodexLaunchRuntimeKind.Cli,
            TargetKind = CodexLaunchTargetKind.ApiProvider,
            CredentialProfileId = Guid.NewGuid(),
            WorkingDirectory = temp.Root,
        };
        var home = Path.Combine(paths.LaunchHomesDir, $"{profile.Id:N}-2-{profile.CredentialProfileId:N}");
        var sessions = Directory.CreateDirectory(Path.Combine(home, "sessions"));
        var chat = Path.Combine(sessions.FullName, "fixture.jsonl");
        File.WriteAllText(chat, "synthetic chat");
        var marker = Path.Combine(home, CodexLaunchService.ManifestFileName);
        var record = new CodexManagedLaunchRecord
        {
            SessionId = Guid.NewGuid(),
            RuntimeKind = CodexLaunchRuntimeKind.Cli,
            ProcessStartMayHaveBeenIssued = true,
        }.Serialize();
        File.WriteAllText(marker, record);
        profile.CredentialProfileId = Guid.NewGuid();

        using var services = new ServiceCollection().AddSwitchboardServices(paths)
            .AddSingleton<ICodexRuntimeResolver, LocalFixtureRuntimeResolver>().BuildServiceProvider();
        var launches = services.GetRequiredService<ICodexLaunchService>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => launches.LaunchAsync(profile));

        Assert.Contains("prior session", error.Message);
        Assert.Equal("synthetic chat", File.ReadAllText(chat));
        Assert.Equal(record, File.ReadAllText(marker));
        Assert.Equal(home, Assert.Single(Directory.EnumerateDirectories(paths.LaunchHomesDir)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistentHome_StaysWithProfileIdAcrossRuntimeAndConnectionChanges(bool legacy)
    {
        using var temp = new TempDir();
        var profile = new CodexLaunchProfile
        {
            RuntimeKind = CodexLaunchRuntimeKind.Desktop,
            TargetKind = CodexLaunchTargetKind.ApiProvider,
            CredentialProfileId = Guid.NewGuid(),
        };
        var home = temp.Combine(legacy ? $"{profile.Id:N}-2-{profile.CredentialProfileId:N}-desktop" : $"{profile.Id:N}");
        Assert.Equal(legacy ? temp.Combine($"{profile.Id:N}") : home,
            CodexLaunchService.GetHomePath(temp.Root, profile));

        Directory.CreateDirectory(Path.Combine(home, "user-data"));
        var projects = Path.Combine(home, "user-data", "project-sentinel.json");
        File.WriteAllText(projects, "synthetic project metadata");
        Directory.CreateDirectory(temp.Combine($"{Guid.NewGuid():N}"));

        profile.TargetKind = CodexLaunchTargetKind.ChatGptAccount;
        profile.RuntimeKind = CodexLaunchRuntimeKind.Cli;
        profile.CredentialProfileId = Guid.NewGuid();

        Assert.Equal(home, CodexLaunchService.GetHomePath(temp.Root, profile));
        Assert.Equal("synthetic project metadata", File.ReadAllText(projects));
    }

    [Fact]
    public void PersistentHome_RefusesToChooseBetweenTwoExistingHistories()
    {
        using var temp = new TempDir();
        var profile = new CodexLaunchProfile { CredentialProfileId = Guid.NewGuid() };
        var canonical = Directory.CreateDirectory(temp.Combine($"{profile.Id:N}"));
        var legacy = Directory.CreateDirectory(temp.Combine($"{profile.Id:N}-2-{profile.CredentialProfileId:N}"));
        var canonicalChat = Path.Combine(canonical.FullName, "fixture.jsonl");
        var legacyChat = Path.Combine(legacy.FullName, "fixture.jsonl");
        File.WriteAllText(canonicalChat, "canonical chat");
        File.WriteAllText(legacyChat, "legacy chat");

        var error = Assert.Throws<InvalidOperationException>(() => CodexLaunchService.GetHomePath(temp.Root, profile));

        Assert.Contains("More than one saved home", error.Message);
        Assert.Equal("canonical chat", File.ReadAllText(canonicalChat));
        Assert.Equal("legacy chat", File.ReadAllText(legacyChat));
    }

    [Fact]
    public async Task PersistentHome_SurvivesStopConnectionChangeAndLaunchServiceRestart()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex-home"), temp.Combine("legacy"));
        var profile = new CodexLaunchProfile
        {
            Name = "Persistent fixture",
            RuntimeKind = CodexLaunchRuntimeKind.Cli,
            TargetKind = CodexLaunchTargetKind.ApiProvider,
            CredentialProfileId = Guid.NewGuid(),
            WorkingDirectory = temp.Root,
            Arguments = "/d /c \"ping -n 3 127.0.0.1 > nul\"",
        };
        var secondProviderId = Guid.NewGuid();
        var home = Path.Combine(paths.LaunchHomesDir, $"{profile.Id:N}-2-{profile.CredentialProfileId:N}");
        var chat = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName, "fixture.jsonl");
        File.WriteAllText(chat, "synthetic chat");
        var manifest = Path.Combine(home, CodexLaunchService.ManifestFileName);
        var published = new List<CodexManagedLaunchRecord>();
        var fs = new FaultInjectingFileSystem(new PhysicalFileSystem())
        {
            OnTextWrittenAtomically = (path, content) =>
            {
                if (path == manifest)
                    published.Add(CodexManagedLaunchRecord.Deserialize<CodexManagedLaunchRecord>(content)!);
            },
        };

        ServiceProvider CreateServices() => new ServiceCollection().AddSwitchboardServices(paths)
            .AddSingleton<IFileSystem>(fs)
            .AddSingleton<ICodexRuntimeResolver, LocalFixtureRuntimeResolver>()
            .AddSingleton<IKeyBrokerInstaller, LocalFixtureBrokerInstaller>()
            .AddSingleton<ICodexRuntimeModelCatalogVerifier, LocalFixtureModelVerifier>()
            .AddSingleton<ICodexModelCatalogService>(sp => new CodexModelCatalogService(sp.GetRequiredService<IFileSystem>(), paths))
            .BuildServiceProvider();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task LaunchAndStopAsync(ICodexLaunchService launches, long? context, long? compact, string? explicitEffort = null)
        {
            published.Clear();
            var session = await launches.LaunchAsync(profile, timeout.Token);
            try
            {
                Assert.Equal(home, session.CodexHomePath);
                Assert.Equal(profile.CredentialProfileId, session.CredentialProfileId);
                Assert.Equal("synthetic chat", File.ReadAllText(chat));
                var effective = CodexProfileConfiguration.ReadModelSettings(File.ReadAllText(Path.Combine(home, "config.toml")));
                Assert.Equal(explicitEffort, effective.ReasoningEffort);
                Assert.Equal(context, effective.ContextWindow);
                Assert.Equal(compact, effective.AutoCompactTokenLimit);
                var profileFiles = paths.GetCodexProfileFiles(profile.CredentialProfileId, api: true);
                using var catalog = JsonDocument.Parse(File.ReadAllText(profileFiles.CatalogPath!));
                Assert.Equal("medium", catalog.RootElement.GetProperty("models")[0].GetProperty("default_reasoning_level").GetString());
                Assert.Contains(published, record => record.ProcessId == 0 && record.ProcessStartMayHaveBeenIssued == true);
                var identityRecords = published.Where(record => record.ProcessId > 0).ToArray();
                Assert.NotEmpty(identityRecords);
                Assert.All(identityRecords, record =>
                {
                    Assert.Equal(session.ProcessId, record.ProcessId);
                    Assert.Equal(session.StartedAt, record.ProcessStartedAt);
                });
            }
            finally
            {
                await launches.StopSessionAsync(session.Id, timeout.Token);
            }
            Assert.Empty(launches.GetRunningSessions());
            Assert.False(File.Exists(manifest));
        }

        using (var services = CreateServices())
        {
            foreach (var id in new[] { profile.CredentialProfileId, secondProviderId })
            {
                services.GetRequiredService<IApiKeySecretStore>().SaveApiKey(id, "synthetic-inference-key");
                services.GetRequiredService<IApiProviderStore>().Save(new ApiProviderProfile
                {
                    Id = id,
                    Nickname = "Fixture provider",
                    BaseUrl = "https://example.invalid/v1",
                    StableCodexProviderId = ApiProviderProfile.GenerateStableCodexProviderId(id),
                    SelectedModel = "deepseek-v4.1-flash",
                    ModelOverrides = new CodexModelOverrides { ContextWindowTokens = 300000, AutoCompactTokenLimit = 244800 },
                    ModelInventory = new ApiProviderModelInventory
                    {
                        Models = [new ApiProviderModelItem
                        {
                            Slug = "deepseek-v4.1-flash",
                            UserReasoning = new ModelReasoningCapabilities(["low", "medium"], "medium",
                                new ModelCapabilityEvidence(ModelCapabilityEvidenceState.Declared, "test-override", DateTimeOffset.UnixEpoch)),
                        }],
                    },
                });
            }

            var launches = services.GetRequiredService<ICodexLaunchService>();
            var firstFiles = paths.GetCodexProfileFiles(profile.CredentialProfileId, api: true);
            firstFiles.EnsureConfiguration();
            File.AppendAllText(firstFiles.ConfigurationPath, "\nmodel_context_window = 272000 # keep manual override\n");
            await LaunchAndStopAsync(launches, context: 272000, compact: 244800);
            profile.CredentialProfileId = secondProviderId;
            await LaunchAndStopAsync(launches, context: 300000, compact: 244800);
            Assert.Contains("272000 # keep manual override", File.ReadAllText(firstFiles.ConfigurationPath));
        }

        var userConfig = paths.GetCodexProfileFiles(secondProviderId, api: true).ConfigurationPath;
        var replacement = userConfig + ".editor";
        var catalogReference = File.ReadLines(userConfig).Single(line => line.StartsWith("model_catalog_json = ", StringComparison.Ordinal));
        File.WriteAllText(replacement, $"{catalogReference}\nmodel_context_window = 260000\nmodel_reasoning_effort = \"low\"\n");
        File.Move(replacement, userConfig, overwrite: true);
        using var restarted = CreateServices();
        await LaunchAndStopAsync(restarted.GetRequiredService<ICodexLaunchService>(), context: 260000, compact: null, explicitEffort: "low");
        Assert.Equal(home, Assert.Single(Directory.EnumerateDirectories(paths.LaunchHomesDir)));
    }

    [Fact]
    public async Task Recovery_UsesRecordedCliRuntimeEvenInLegacyDesktopHome()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex-home"), temp.Combine("legacy"));
        using var process = StartLongRunningLocalProcess();
        try
        {
            SaveDesktopManifest(paths, process.Id, process.StartTime.ToUniversalTime(), runtimeKindRecorded: true);
            using var services = new ServiceCollection().AddSwitchboardServices(paths).BuildServiceProvider();
            var launches = services.GetRequiredService<ICodexLaunchService>();

            Assert.Equal(CodexLaunchRuntimeKind.Cli, Assert.Single(launches.GetRunningSessions()).RuntimeKind);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public void CodexProcessManager_FiltersOutOwnedProcessFromFoundList()
    {
        var registry = new SwitchboardCodexProcessRegistry();
        var currentPid = Environment.ProcessId;

        // Register current process as owned
        registry.RegisterOwnedProcess(currentPid);

        var managerWithRegistry = new CodexProcessManager(registry);
        Assert.True(registry.IsOwnedProcess(currentPid));
    }

    [Fact]
    public async Task CloseGracefullyThenKillAsync_RechecksOwnershipBeforeClosingCapturedTarget()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var process = StartLongRunningLocalProcess();
        var registry = new SwitchboardCodexProcessRegistry();
        registry.RegisterOwnedProcess(process);
        var manager = new CodexProcessManager(registry);
        var staleCandidate = new CodexProcessInfo(
            process.Id,
            process.ProcessName,
            process.StartInfo.FileName,
            null,
            CodexProcessKind.Cli);

        try
        {
            var closed = await manager.CloseGracefullyThenKillAsync(
                [staleCandidate],
                TimeSpan.Zero);

            Assert.Empty(closed);
            Assert.False(process.HasExited);
        }
        finally
        {
            registry.UnregisterOwnedProcess(process.Id);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static string SaveDesktopManifest(AppPaths paths, int processId, DateTime processStartedAt,
        bool desktop = true, bool primary = false, bool runtimeKindRecorded = false)
    {
        var launchProfileId = Guid.NewGuid();
        var credentialProfileId = Guid.NewGuid();
        var runtimeSuffix = desktop ? "desktop" : "cli";
        var home = Path.Combine(paths.LaunchHomesDir, $"{launchProfileId:N}-2-{credentialProfileId:N}-{runtimeSuffix}");
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, ".switchboard-launch.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            sessionId = Guid.NewGuid(),
            launchProfileId,
            targetKind = CodexLaunchTargetKind.ApiProvider,
            runtimeKind = CodexLaunchRuntimeKind.Cli, // Legacy records relied on the Desktop home suffix.
            runtimeKindRecorded,
            credentialProfileId,
            processId,
            processStartedAt,
            processStartMayHaveBeenIssued = true,
            useManagedWorkspace = primary,
            useMultipleProviders = primary,
            desktopUserDataDirectory = primary ? paths.Root : null,
        }));
        return path;
    }

    private static Process StartLongRunningLocalProcess()
    {
        var commandProcessor = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = commandProcessor,
            Arguments = "/d /c ping -n 30 127.0.0.1 > nul",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        return process ?? throw new InvalidOperationException("Could not start the local process used by this test.");
    }

    private sealed class LocalFixtureRuntimeResolver : ICodexRuntimeResolver
    {
        public CodexRuntimeInfo ResolveCurrentRuntime(string? overridePath = null) =>
            new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), null, null, CodexRuntimeCapabilities.Default);

        public IReadOnlyList<CodexRuntimeCandidate> EnumerateCandidates() => [];

        public bool ValidateExecutable(string path, out string? version, out string? errorMessage) =>
            throw new NotSupportedException();
    }

    private sealed class LocalFixtureBrokerInstaller : IKeyBrokerInstaller
    {
        public string BrokerExecutablePath => Path.Combine(Environment.SystemDirectory, "cmd.exe");
        public bool IsInstalledAndValid() => true;
        public string EnsureInstalled(string? explicitSourcePath = null) => BrokerExecutablePath;
    }

    private sealed class LocalFixtureModelVerifier : ICodexRuntimeModelCatalogVerifier
    {
        public Task<CodexRuntimeModelCatalogVerification> VerifyAsync(string expectedProvider, string expectedSelectedModel,
            IReadOnlyCollection<string> expectedEnabledModels, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexRuntimeModelCatalogVerification> VerifyAtHomeAsync(string codexHome, string expectedProvider,
            string expectedSelectedModel, IReadOnlyCollection<string> expectedEnabledModels,
            CancellationToken cancellationToken = default) => Task.FromResult(
                new CodexRuntimeModelCatalogVerification(true, expectedEnabledModels));
    }
}
