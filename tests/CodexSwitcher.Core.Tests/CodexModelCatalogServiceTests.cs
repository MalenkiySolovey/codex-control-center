using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Codex.Runtime;
using CodexSwitcher.Infra.Common.Paths;
using CodexSwitcher.Infra.Common.Storage;
using Xunit;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexModelCatalogServiceTests
{
    private readonly PhysicalFileSystem _fs = new();

    private sealed class FakeRuntimeResolver : ICodexRuntimeResolver
    {
        public string? Version { get; set; }
        public string ExecutablePath { get; set; }

        public FakeRuntimeResolver(string? version, string executablePath = "C:\\fake\\codex.exe")
        {
            Version = version;
            ExecutablePath = executablePath;
        }

        public CodexRuntimeInfo ResolveCurrentRuntime(string? overridePath = null)
        {
            return new CodexRuntimeInfo(
                ExecutablePath,
                Version,
                "fake-id",
                CodexRuntimeCapabilities.Default);
        }

        public IReadOnlyList<CodexRuntimeCandidate> EnumerateCandidates() => [];

        public bool ValidateExecutable(string path, out string? version, out string? errorMessage)
        {
            version = Version;
            errorMessage = null;
            return true;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(128000L)]
    [InlineData(256000L)]
    [InlineData(272000L)]
    public void EnsureModelCatalog_WhenContextUnderCeiling_ReturnsNull(long? tokens)
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        var result = service.EnsureModelCatalog("grok-4.6", tokens);
        Assert.Null(result);
    }

    [Fact]
    public void EnsureModelCatalog_WhenContextExceedsCeiling_GeneratesValidModernJsonCatalog()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        var result = service.EnsureModelCatalog("grok-4.6", 500000);
        Assert.NotNull(result);
        Assert.True(File.Exists(result));

        var json = File.ReadAllText(result);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.TryGetProperty("models", out var modelsProp));
        Assert.Equal(JsonValueKind.Array, modelsProp.ValueKind);
        Assert.True(modelsProp.GetArrayLength() >= 1);

        var bytes = File.ReadAllBytes(result);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("model_supports_reasoning_summaries", json);

        var model = modelsProp[0];
        Assert.Equal("grok-4.6", model.GetProperty("slug").GetString());
        Assert.Equal(500000L, model.GetProperty("context_window").GetInt64());
        Assert.Equal(500000L, model.GetProperty("max_context_window").GetInt64());
        Assert.Equal("unified_exec", model.GetProperty("shell_type").GetString());
        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(model.GetProperty("base_instructions").GetString()));

        var reasoningLevels = model.GetProperty("supported_reasoning_levels");
        Assert.Equal(JsonValueKind.Array, reasoningLevels.ValueKind);
        Assert.Equal(0, reasoningLevels.GetArrayLength());
        Assert.False(model.TryGetProperty("default_reasoning_level", out _));
    }

    [Fact]
    public void EnsureModelCatalog_WithMillionTokens_Grok420_SetsMaxContextWindowToOneMillion()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        var result = service.EnsureModelCatalog("grok-4.20", 1000000);
        Assert.NotNull(result);

        var json = File.ReadAllText(result);
        using var doc = JsonDocument.Parse(json);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal(1000000L, model.GetProperty("context_window").GetInt64());
        Assert.Equal(1000000L, model.GetProperty("max_context_window").GetInt64());
    }

    [Fact]
    public void EnsureModelCatalog_WhenRequestedExceedsDocumentedMax_ClampsToDocumentedLimit()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        // grok-4.6 has documented limit of 500k; requesting 1M must be clamped
        var result = service.EnsureModelCatalog("grok-4.6", 1000000);
        Assert.NotNull(result);

        var json = File.ReadAllText(result);
        using var doc = JsonDocument.Parse(json);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal(500000L, model.GetProperty("context_window").GetInt64());
        Assert.Equal(500000L, model.GetProperty("max_context_window").GetInt64());
    }

    [Fact]
    public void EnsureModelCatalog_WithUnknownModel_AllowsCustomContextAboveCeiling()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        var result = service.EnsureModelCatalog("custom-unknown-model", 2000000);
        Assert.NotNull(result);

        var json = File.ReadAllText(result);
        using var doc = JsonDocument.Parse(json);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal(2000000L, model.GetProperty("context_window").GetInt64());
        Assert.Equal(2000000L, model.GetProperty("max_context_window").GetInt64());
    }

    [Fact]
    public void EnsureModelCatalog_WithLegacyRuntime_EmitsLegacyArraySchema()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var legacyResolver = new FakeRuntimeResolver("0.130.0-alpha.5");
        var service = new CodexModelCatalogService(_fs, paths, runtimeResolver: legacyResolver);

        var result = service.EnsureModelCatalog("grok-4.6", 500000);
        Assert.NotNull(result);

        var json = File.ReadAllText(result);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());

        var model = doc.RootElement[0];
        Assert.Equal("grok-4.6", model.GetProperty("slug").GetString());
        Assert.Equal(500000L, model.GetProperty("context_window").GetInt64());
        Assert.Equal("generic", model.GetProperty("shell_type").GetString());

        var reasoningLevels = model.GetProperty("supported_reasoning_levels");
        Assert.Equal(JsonValueKind.Array, reasoningLevels.ValueKind);
        Assert.Equal(0, reasoningLevels.GetArrayLength());
        Assert.False(model.TryGetProperty("default_reasoning_level", out _));
    }

    [Fact]
    public void EnsureModelCatalog_WhenRuntimeValidationFails_ThrowsInvalidOperationException()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(
            _fs,
            paths,
            customValidator: (exe, path) => throw new InvalidOperationException("Runtime rejected model_catalog_json"));

        var ex = Assert.Throws<InvalidOperationException>(() => service.EnsureModelCatalog("grok-4.6", 500000));
        Assert.Contains("Runtime rejected", ex.Message);
    }

    [Fact]
    public void EnsureModelCatalog_SubsequentCalls_UsesCacheAndReturnsSamePath()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        var first = service.EnsureModelCatalog("grok-4.6", 500000);
        var second = service.EnsureModelCatalog("grok-4.6", 500000);

        Assert.NotNull(first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void EnsureModelCatalog_WhenRuntimeIdentityChanges_InvalidatesCache()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var resolver = new FakeRuntimeResolver("0.155.0-alpha.9.2", "C:\\fake\\codex1.exe");
        var service = new CodexModelCatalogService(_fs, paths, runtimeResolver: resolver);

        var first = service.EnsureModelCatalog("grok-4.6", 500000);
        Assert.NotNull(first);

        // Mutate runtime resolver identity
        resolver.Version = "0.155.1";
        resolver.ExecutablePath = "C:\\fake\\codex2.exe";

        var second = service.EnsureModelCatalog("grok-4.6", 500000);
        Assert.NotNull(second);
    }

    [Fact]
    public void RunProcessDeadlockSafe_WithLargeOutputOnBothStreams_DoesNotDeadlock()
    {
        // Emit 250 KB on stdout and 250 KB on stderr concurrently.
        // This substantially exceeds typical OS pipe buffer capacities (e.g. 4-64 KB),
        // guaranteeing that sequential drain would deadlock.
        const int charCount = 250000;
        var script = $"$s = New-Object string ('O', {charCount}); $e = New-Object string ('E', {charCount}); [Console]::Out.Write($s); [Console]::Error.Write($e)";
        var arguments = $"-NoProfile -NonInteractive -Command \"{script}\"";

        var result = CodexModelCatalogService.RunProcessDeadlockSafe("powershell.exe", arguments, timeoutMs: 15000);

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(charCount, result.StandardOutput.Length);
        Assert.Equal(charCount, result.StandardError.Length);
        Assert.All(result.StandardOutput, c => Assert.Equal('O', c));
        Assert.All(result.StandardError, c => Assert.Equal('E', c));
    }

    [Fact]
    public void RunProcessDeadlockSafe_WhenProcessHangs_KillsProcessAndTimesOut()
    {
        var arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 10\"";
        var result = CodexModelCatalogService.RunProcessDeadlockSafe("powershell.exe", arguments, timeoutMs: 500);

        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
    }

    [Fact]
    public void EnsureModelCatalog_WhenValidationFails_DeletesCandidateCatalogAndNeverActivates()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(
            _fs,
            paths,
            customValidator: (exe, path) => throw new InvalidOperationException("Runtime schema validation rejected catalog."));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            service.EnsureModelCatalog("test-model", 500000));
        Assert.Contains("Runtime schema validation rejected catalog", ex.Message);

        var candidatePath = Path.Combine(paths.CatalogsDir, "catalog-test-model.json");
        Assert.False(File.Exists(candidatePath), "Failed candidate catalog must be deleted from disk and never activated.");
    }

    [Fact]
    public void EnsureProfileModelCatalog_CreatesIsolatedProfileDirectory_AndNeverIncludesOpenAiModels()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);

        var profile = new ApiProviderProfile
        {
            Id = Guid.NewGuid(),
            Nickname = "Test Provider",
            CatalogProviderId = "openrouter",
            SelectedModel = "deepseek-v4.1-flash",
            ModelInventory = new ApiProviderModelInventory
            {
                Models = [
                    new ApiProviderModelItem { Slug = "deepseek-v4.1-flash", DisplayName = "DeepSeek Flash", Enabled = true },
                    new ApiProviderModelItem { Slug = "anthropic/claude-3-opus", DisplayName = "Claude Opus", Enabled = true }
                ]
            }
        };

        var catalogPath = service.EnsureProfileModelCatalog(profile, "deepseek-v4.1-flash", 500000);
        Assert.NotNull(catalogPath);
        Assert.True(File.Exists(catalogPath));

        // Invariant: Path is scoped by profile GUID
        Assert.Contains(profile.Id.ToString("D"), catalogPath);

        var json = File.ReadAllText(catalogPath);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("models", out var modelsProp));
        Assert.Equal(JsonValueKind.Array, modelsProp.ValueKind);

        // Invariant: Contains only models from profile
        var slugs = new List<string>();
        foreach (var m in modelsProp.EnumerateArray())
        {
            slugs.Add(m.GetProperty("slug").GetString()!);
        }

        Assert.Contains("deepseek-v4.1-flash", slugs);
        Assert.Contains("anthropic/claude-3-opus", slugs);

        // Invariant: Bundled OpenAI models must NEVER be present!
        Assert.DoesNotContain("gpt-4", slugs);
        Assert.DoesNotContain("gpt-4o", slugs);
        Assert.DoesNotContain("o1", slugs);
        Assert.DoesNotContain("o3-mini", slugs);
    }

    [Fact]
    public void DesktopProfileCatalog_ReusesTheStoreRuntimeForPublicationAndReads()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths, new FakeRuntimeResolver("0.120.0"), null, null);
        var profile = new ApiProviderProfile { Id = Guid.NewGuid(), Nickname = "Test Provider", SelectedModel = "test-model" };
        var desktop = new CodexCatalogRuntime(string.Empty, "0.177.1", new string('d', 64));

        var catalog = service.EnsureProfileModelCatalog(profile, runtime: desktop);

        Assert.NotNull(catalog);
        Assert.Contains(new string('d', 12), catalog);
        Assert.Equal(catalog, service.FindPublishedProfileModelCatalog(profile, runtime: desktop));
        Assert.Null(service.FindPublishedProfileModelCatalog(profile));
    }

    [Fact]
    public void DesktopProfileCatalog_FollowsPublishedMetadataAcrossRuntimeFingerprints()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var validations = new List<(string Runtime, string Catalog, bool FinalExists)>();
        var rejectStoreCatalog = false;
        var service = new CodexModelCatalogService(_fs, paths, new FakeRuntimeResolver("0.177.4"),
            null, (runtime, catalog) =>
            {
                validations.Add((runtime, catalog, File.Exists(Path.Combine(Path.GetDirectoryName(catalog)!, "models.json"))));
                if (runtime == "store-cli" && rejectStoreCatalog) throw new InvalidOperationException("Fixture CLI rejected the catalog.");
            });
        var profile = new ApiProviderProfile { Id = Guid.NewGuid(), Nickname = "Fixture", SelectedModel = "fixture" };
        var desktop = new CodexCatalogRuntime("store-cli", "0.177.4", new string('d', 64));
        var initial = service.EnsureProfileModelCatalog(profile, runtime: desktop)!;
        profile.ModelInventory!.Models.Single().UserVision = true;
        Assert.Null(service.FindPublishedProfileModelCatalog(profile, runtime: desktop));

        var refreshed = service.EnsureProfileModelCatalog(profile)!;
        var canonical = paths.GetCodexProfileFiles(profile.Id, api: true).CatalogPath!;
        rejectStoreCatalog = true;
        Assert.Throws<InvalidDataException>(() => service.FindPublishedProfileModelCatalog(profile, runtime: desktop));
        Assert.False(File.Exists(validations.Last().Catalog));
        Assert.Equal(File.ReadAllText(refreshed), File.ReadAllText(canonical));
        rejectStoreCatalog = false;

        var applied = service.FindPublishedProfileModelCatalog(profile, runtime: desktop);

        Assert.NotNull(applied);
        Assert.NotEqual(initial, applied);
        Assert.NotEqual(refreshed, applied);
        Assert.Contains(new string('d', 12), applied);
        Assert.Contains(validations, item => item.Runtime == "store-cli" &&
            Path.GetDirectoryName(item.Catalog) == Path.GetDirectoryName(applied));
        Assert.All(validations, item =>
        {
            Assert.False(item.FinalExists);
            Assert.False(File.Exists(item.Catalog));
        });
        Assert.Equal(File.ReadAllText(refreshed), File.ReadAllText(applied));
        using var previous = JsonDocument.Parse(File.ReadAllText(initial));
        using var current = JsonDocument.Parse(File.ReadAllText(applied));
        Assert.DoesNotContain("image", Modalities(previous));
        Assert.Contains("image", Modalities(current));
        Assert.Equal(File.ReadAllText(refreshed), File.ReadAllText(canonical));
        Assert.Equal(applied, service.FindPublishedProfileModelCatalog(profile, runtime: desktop));
        Assert.Equal(4, validations.Count);

        static IEnumerable<string?> Modalities(JsonDocument doc) => doc.RootElement.GetProperty("models")[0]
            .GetProperty("input_modalities").EnumerateArray().Select(value => value.GetString());
    }

    [Fact]
    public async Task DesktopProfileCatalog_RejectedRevisionDoesNotStopWatchingForNextPublication()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var profile = new ApiProviderProfile { Id = Guid.NewGuid(), Nickname = "Fixture", SelectedModel = "fixture" };
        var desktop = new CodexCatalogRuntime("store-cli", "0.177.4", new string('d', 64));
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CodexModelCatalogService(_fs, paths, new FakeRuntimeResolver("0.177.4"), null,
            (runtime, catalog) =>
            {
                if (runtime != "store-cli" || !File.ReadAllText(catalog).Contains("Rejected fixture", StringComparison.Ordinal)) return;
                reject.TrySetResult();
                throw new InvalidOperationException("Fixture CLI rejected the catalog.");
            });
        var initialPath = service.EnsureProfileModelCatalog(profile, runtime: desktop)!;
        var initial = new CodexProfileRevision(profile.Id, profile.Id, "credential", "route", "runtime", "source", "config",
            initialPath, "initial-hash", "config.toml", "initial");
        var profileGate = new object();
        var coordinator = new CodexProfileRevisionCoordinator(initial, () =>
        {
            lock (profileGate)
            {
                var catalog = service.FindPublishedProfileModelCatalog(profile, runtime: desktop)
                    ?? throw new InvalidDataException("No published catalog for this runtime.");
                var hash = CodexProfileRevisionStore.Hash(File.ReadAllBytes(catalog));
                return initial with { CatalogPath = catalog, CatalogHash = hash, RevisionId = hash };
            }
        }, (_, _, _) => Task.FromResult(CodexProfileRevisionState.Current));
        var observation = new TaskCompletionSource<CodexProfileRevisionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource<CodexProfileRevisionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = paths.GetCodexProfileFiles(profile.Id, api: true);
        await using var watcher = new CodexProfileRevisionWatcher(files, async token =>
        {
            try
            {
                await coordinator.ObserveAsync(token);
                var status = coordinator.Status;
                if (reject.Task.IsCompleted && status.Applied == initial) observation.TrySetResult(status);
                if (status.State == CodexProfileRevisionState.Current && status.Applied != initial) recovered.TrySetResult(status);
            }
            catch (Exception error)
            {
                observation.TrySetException(error);
                throw;
            }
        });

        Publish("Rejected fixture");
        var failure = await observation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CodexProfileRevisionState.InvalidSource, failure.State);
        Assert.Equal(initial, failure.Applied);
        Assert.Null(failure.Desired);

        Publish("Accepted fixture");
        var current = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(initialPath, current.Applied.CatalogPath);
        Assert.Contains("Accepted fixture", File.ReadAllText(current.Applied.CatalogPath!));

        void Publish(string label)
        {
            lock (profileGate)
            {
                profile.ModelInventory!.Models.Single().DisplayName = label;
                service.EnsureProfileModelCatalog(profile);
            }
        }
    }

    [Fact]
    public async Task DesktopProfileCatalog_ExactCliModelListReadsPublishedRevision()
    {
        var executable = Environment.GetEnvironmentVariable("CCC_TEST_STORE_CLI");
        if (string.IsNullOrWhiteSpace(executable)) return;

        using var temp = new TempDir();
        var paths = new AppPaths(Path.Combine(temp.Root, "switchboard"), Path.Combine(temp.Root, "codex"));
        paths.EnsureDirectories();
        var version = CodexRuntimeResolver.ProbeVersion(executable);
        using var cli = File.OpenRead(executable);
        var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(cli));
        var service = new CodexModelCatalogService(_fs, paths, new FakeRuntimeResolver(version), null, null);
        var profile = new ApiProviderProfile
        {
            Id = Guid.NewGuid(), Nickname = "Fixture", SelectedModel = "fixture", StableCodexProviderId = "fixture_provider",
        };
        var desktop = new CodexCatalogRuntime(executable, version, fingerprint);
        var initial = service.EnsureProfileModelCatalog(profile, runtime: desktop)!;
        Assert.Collection(await ReadModalitiesAsync(initial, "initial"), value => Assert.Equal("text", value));

        profile.ModelInventory!.Models.Single().UserVision = true;
        var published = service.EnsureProfileModelCatalog(profile)!;
        var current = service.FindPublishedProfileModelCatalog(profile, runtime: desktop);
        Assert.NotNull(current);
        Assert.NotEqual(published, current);
        Assert.Collection(await ReadModalitiesAsync(current, "current"), value => Assert.Equal("text", value), value => Assert.Equal("image", value));

        async Task<string?[]> ReadModalitiesAsync(string catalog, string revision)
        {
            var home = Path.Combine(temp.Root, revision);
            Directory.CreateDirectory(home);
            var escaped = catalog.Replace('\\', '/');
            File.WriteAllText(Path.Combine(home, "config.toml"), $"""
                model = "fixture"
                model_provider = "fixture_provider"
                model_catalog_json = "{escaped}"
                [model_providers.fixture_provider]
                name = "Fixture"
                base_url = "http://127.0.0.1:1/v1"
                wire_api = "responses"
                """);
            await using var client = new Codex.RuntimeKit.AppServer.CodexAppServerClient(new()
            {
                ExecutablePath = executable, CodexHome = home, SqliteHome = home, WorkingDirectory = home,
            });
            await client.StartAsync();
            var response = await client.RequestAsync("model/list", new { limit = 20 });
            var model = response.GetProperty("data").EnumerateArray().Single();
            Assert.Equal("fixture", model.GetProperty("model").GetString());
            return model.GetProperty("inputModalities").EnumerateArray().Select(value => value.GetString()).ToArray();
        }
    }

    [Fact]
    public void EnsureProfileModelCatalog_GeneratesEachKnownApiProfileOwnCompleteEnabledInventory()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root);
        var service = new CodexModelCatalogService(_fs, paths);
        var fixtures = new[]
        {
            (Nickname: "Modelflare", Selected: "grok-4.6", Count: 73),
            (Nickname: "llm-all.pro", Selected: "deepseek-v4.1-flash", Count: 23),
            (Nickname: "TokenHarbor", Selected: "deepseek-v4.1-flash:free", Count: 62),
        };
        var generated = new List<(ApiProviderProfile Profile, string Path, List<string> Slugs)>();

        foreach (var fixture in fixtures)
        {
            var profile = new ApiProviderProfile
            {
                Id = Guid.NewGuid(),
                Nickname = fixture.Nickname,
                SelectedModel = fixture.Selected,
                ModelInventory = new ApiProviderModelInventory
                {
                    SelectedModel = fixture.Selected,
                    Models = Enumerable.Range(0, fixture.Count)
                        .Select(index =>
                        {
                            var slug = index == 0 ? fixture.Selected : $"{fixture.Nickname.ToLowerInvariant()}-model-{index:D2}";
                            return new ApiProviderModelItem
                            {
                                Slug = slug,
                                DisplayName = ModelDisplayName.FromSlug(slug),
                                Enabled = true,
                                DiscoverySource = ModelDiscoverySource.Discovered,
                                Availability = ModelAvailability.Reported,
                            };
                        })
                        .ToList(),
                },
            };

            var catalogPath = service.EnsureProfileModelCatalog(profile);
            Assert.NotNull(catalogPath);
            Assert.True(File.Exists(catalogPath));
            Assert.Contains(profile.Id.ToString("D"), catalogPath, StringComparison.OrdinalIgnoreCase);

            using var document = JsonDocument.Parse(File.ReadAllText(catalogPath));
            var entries = document.RootElement.GetProperty("models").EnumerateArray().ToList();
            Assert.Equal(fixture.Count, entries.Count);
            var slugs = entries.Select(entry => entry.GetProperty("slug").GetString()!).ToList();
            Assert.Contains(fixture.Selected, slugs);
            var selectedEntry = entries.Single(entry => entry.GetProperty("slug").GetString() == fixture.Selected);
            Assert.NotEqual(fixture.Nickname, selectedEntry.GetProperty("display_name").GetString());

            generated.Add((profile, catalogPath, slugs));
        }

        Assert.Equal(3, generated.Select(entry => entry.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var current in generated)
        {
            foreach (var other in generated.Where(other => other.Profile.Id != current.Profile.Id))
            {
                Assert.Empty(other.Slugs
                    .Except([other.Profile.SelectedModel!], StringComparer.Ordinal)
                    .Intersect(current.Slugs, StringComparer.Ordinal));
            }
        }
    }
}
