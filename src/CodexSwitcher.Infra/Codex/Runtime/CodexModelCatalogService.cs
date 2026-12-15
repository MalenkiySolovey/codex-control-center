using Codex.RuntimeKit.Configuration;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Infra.Common.Paths;
using CodexSwitcher.Infra.Common.Storage;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>
/// Generates version-compatible, runtime-adaptive Codex model catalogs for external models
/// requiring explicit context windows or capability overrides. Unknown context facts are omitted.
/// Emits a merged effective catalog (bundled runtime models + Switchboard custom models)
/// so unrelated runtime models are never hidden.
/// Keys catalog cache by runtime path + version + SHA256, invalidating upon Codex updates.
/// Validates generated catalog schema against the active production runtime before persistence.
/// </summary>
public sealed class CodexModelCatalogService : ICodexModelCatalogService
{
    public const long FallbackContextCeiling = 272_000;

    private readonly IFileSystem _fs;
    private readonly AppPaths _paths;
    private readonly ICodexRuntimeResolver? _runtimeResolver;
    private readonly ICodexModelMetadataResolver _metadataResolver;
    private readonly IEffectiveModelDescriptorResolver _descriptorResolver;
    private readonly IApiKeySecretStore? _secrets;
    private readonly Action<string, string>? _customValidator;
    private readonly object _sync = new();

    private string? _cachedRuntimeKey;
    private readonly Dictionary<string, (long? Context, string Path, string ContentHash)> _catalogCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public CodexModelCatalogService(IFileSystem fs, AppPaths paths)
        : this(fs, paths, null, null, null, null)
    {
    }

    public CodexModelCatalogService(
        IFileSystem fs,
        AppPaths paths,
        ICodexRuntimeResolver? runtimeResolver,
        ICodexModelMetadataResolver? metadataResolver,
        Action<string, string>? customValidator)
        : this(fs, paths, runtimeResolver, metadataResolver, customValidator, null)
    {
    }

    public CodexModelCatalogService(
        IFileSystem fs,
        AppPaths paths,
        ICodexRuntimeResolver? runtimeResolver = null,
        ICodexModelMetadataResolver? metadataResolver = null,
        Action<string, string>? customValidator = null,
        IEffectiveModelDescriptorResolver? descriptorResolver = null,
        IApiKeySecretStore? secrets = null)
    {
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _runtimeResolver = runtimeResolver;
        _metadataResolver = metadataResolver ?? new CodexModelMetadataResolver();
        _customValidator = customValidator;
        _descriptorResolver = descriptorResolver ?? new EffectiveModelDescriptorResolver(_metadataResolver);
        _secrets = secrets;
    }

    public string? EnsureModelCatalog(string modelSlug, long? contextWindowTokens) =>
        EnsureModelCatalog(modelSlug, contextWindowTokens, null, null);

    public string? EnsureModelCatalog(string modelSlug, long? contextWindowTokens, CodexModelOverrides? modelOverrides) =>
        EnsureModelCatalog(modelSlug, contextWindowTokens, modelOverrides, null);

    public string? EnsureModelCatalog(
        string modelSlug,
        long? contextWindowTokens = null,
        CodexModelOverrides? modelOverrides = null,
        EffectiveToolPolicy? toolPolicy = null)
    {
        if (string.IsNullOrWhiteSpace(modelSlug))
        {
            return null;
        }

        var effectiveContext = modelOverrides?.ContextWindowTokens ?? contextWindowTokens;
        var needsCatalog = (effectiveContext.HasValue && effectiveContext.Value > FallbackContextCeiling) ||
                           (modelOverrides != null && (modelOverrides.ReasoningEffort != CodexReasoningEffort.Default || modelOverrides.Verbosity != CodexVerbosity.Default)) ||
                           (toolPolicy != null && (!toolPolicy.AllowCustomFreeformApplyPatch || !toolPolicy.AllowToolSearch));

        if (!needsCatalog)
        {
            return null;
        }

        lock (_sync)
        {
            // Preserve unknown context as unknown. Only cap an explicit
            // requested value when there is a documented model limit.
            var fact = _metadataResolver.ResolveLimitFact(modelSlug);
            var documentedContext = fact.IsKnown ? fact.DocumentedMaxContext : null;
            var maxContext = documentedContext ?? effectiveContext;
            var targetContext = effectiveContext.HasValue && documentedContext.HasValue
                ? Math.Min(effectiveContext.Value, documentedContext.Value)
                : effectiveContext ?? documentedContext;

            // Detect runtime identity, version, and SHA256 (Blocker A / Invalidation Requirement 6)
            var runtimeInfo = _runtimeResolver?.ResolveCurrentRuntime();
            var runtimeSha256 = ComputeRuntimeSha256(runtimeInfo?.ExecutablePath);
            var runtimeKey = $"{runtimeInfo?.ExecutablePath}|{runtimeInfo?.Version}|{runtimeSha256}";

            if (!string.Equals(_cachedRuntimeKey, runtimeKey, StringComparison.OrdinalIgnoreCase))
            {
                _catalogCache.Clear();
                _cachedRuntimeKey = runtimeKey;
            }

            var cacheKey = $"{modelSlug}|{targetContext}|patch:{toolPolicy?.AllowCustomFreeformApplyPatch}|search:{toolPolicy?.AllowToolSearch}";

            if (_catalogCache.TryGetValue(cacheKey, out var cached) &&
                cached.Context == targetContext &&
                _fs.FileExists(cached.Path))
            {
                return cached.Path;
            }

            var dir = _paths.CatalogsDir;
            if (!_fs.DirectoryExists(dir))
            {
                _fs.CreateDirectory(dir);
            }

            var safeSlug = string.Join("_", modelSlug.Split(Path.GetInvalidFileNameChars()));
            var catalogPath = Path.Combine(dir, $"catalog-{safeSlug}.json");

            var isLegacy = IsLegacyRuntime(runtimeInfo?.Version);

            string catalogJson;
            if (isLegacy)
            {
                var legacyEntry = CreateLegacyModelEntry(modelSlug, modelSlug, targetContext, maxContext);
                catalogJson = JsonSerializer.Serialize(new[] { legacyEntry }, JsonOptions);
            }
            else
            {
                var modernEntry = CreateModernModelEntry(modelSlug, modelSlug, targetContext, maxContext, modelOverrides, toolPolicy);
                var payload = new Dictionary<string, object> { ["models"] = new[] { modernEntry } };
                catalogJson = JsonSerializer.Serialize(payload, JsonOptions);
            }

            // Write candidate catalog (atomic UTF-8 without BOM)
            _fs.WriteAllTextAtomic(catalogPath, catalogJson);

            // Fail-safe validation against production runtime BEFORE considering active
            try
            {
                ValidateCatalog(runtimeInfo?.ExecutablePath, catalogPath);
            }
            catch
            {
                try { _fs.Delete(catalogPath); } catch { }
                throw;
            }

            var contentHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(catalogJson)));
            _catalogCache[modelSlug] = (targetContext, catalogPath, contentHash);
            return catalogPath;
        }
    }

    public string? EnsureProfileModelCatalog(
        ApiProviderProfile profile,
        string? modelSlug = null,
        long? contextWindowTokens = null,
        CodexModelOverrides? modelOverrides = null,
        EffectiveToolPolicy? toolPolicy = null,
        CodexCatalogRuntime? runtime = null) =>
        ResolveProfileModelCatalog(profile, modelSlug, contextWindowTokens, modelOverrides, toolPolicy, publish: true, runtime);

    public string? FindPublishedProfileModelCatalog(ApiProviderProfile profile, EffectiveToolPolicy? toolPolicy = null,
        CodexCatalogRuntime? runtime = null) =>
        ResolveProfileModelCatalog(profile, null, null, null, toolPolicy, publish: false, runtime);

    private string? ResolveProfileModelCatalog(ApiProviderProfile profile, string? modelSlug, long? contextWindowTokens,
        CodexModelOverrides? modelOverrides, EffectiveToolPolicy? toolPolicy, bool publish, CodexCatalogRuntime? runtime)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var selectedModel = profile.GetEffectiveSelectedModel();
        var slug = !string.IsNullOrWhiteSpace(modelSlug)
            ? modelSlug
            : (!string.IsNullOrWhiteSpace(selectedModel)
                ? selectedModel
                : profile.ModelInventory?.GetEnabledModels().FirstOrDefault()?.Slug);

        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var effectiveContext = modelOverrides?.ContextWindowTokens ?? contextWindowTokens;

        lock (_sync)
        {
            var runtimeInfo = runtime is null ? _runtimeResolver?.ResolveCurrentRuntime() : null;
            var runtimeExecutable = runtime?.ExecutablePath ?? runtimeInfo?.ExecutablePath;
            var runtimeVersion = runtime?.Version ?? runtimeInfo?.Version;
            var runtimeSha256 = runtime?.Sha256 ?? ComputeRuntimeSha256(runtimeExecutable);
            var runtimeFingerprint = !string.IsNullOrWhiteSpace(runtimeSha256)
                ? runtimeSha256[..Math.Min(12, runtimeSha256.Length)].ToLowerInvariant()
                : "default";
            var runtimeKey = $"{runtimeExecutable}|{runtimeVersion}|{runtimeSha256}";

            if (!string.Equals(_cachedRuntimeKey, runtimeKey, StringComparison.OrdinalIgnoreCase))
            {
                _catalogCache.Clear();
                _cachedRuntimeKey = runtimeKey;
            }

            profile.ModelInventory ??= new ApiProviderModelInventory();
            // A profile's display name identifies the endpoint, not every
            // model in its picker. The inventory uses API-reported display
            // names when available or a cosmetic slug humanization instead.
            profile.ModelInventory.EnsureSelectedModelMigrated(slug, contextWindow: effectiveContext);

            var format = CodexModelCatalog.FormatForRuntime(runtimeVersion);
            var isLegacy = format == CodexModelCatalogFormat.LegacyArray;
            if (!profile.ModelInventory.Models.Any(model => model.Enabled))
            {
                return null;
            }

            var effectiveToolPolicy = toolPolicy ?? EffectiveToolPolicy.Resolve(profile);
            var entries = new List<Dictionary<string, object?>>();
            var credentialOwner = profile.EndpointId ?? profile.Id;
            var credentialRevision = _secrets?.GetApiKeyRevision(credentialOwner);
            var observationScope = profile.GetModelObservationScope(credentialRevision);

            foreach (var m in profile.ModelInventory.Models.OrderBy(item => item.Slug, StringComparer.Ordinal))
            {
                var isSelected = string.Equals(m.Slug, slug, StringComparison.Ordinal);
                var descriptor = _descriptorResolver.ResolveDescriptor(
                    m,
                    profile,
                    catalogDescriptor: null,
                    toolPolicy: effectiveToolPolicy,
                    isLegacyRuntime: isLegacy,
                    isSelectedModel: isSelected,
                    currentObservationScope: observationScope);

                entries.Add(_descriptorResolver.BuildCatalogEntry(descriptor with { CatalogFormat = format }, isLegacyRuntime: isLegacy));
            }

            var catalogJson = CodexModelCatalog.Serialize(entries, format);
            var fullContentHash = ComputeCatalogFullHash(catalogJson);
            var authorizationScope = ComputeCatalogFullHash(JsonSerializer.Serialize(new
            {
                credentialOwner,
                credentialRevision,
                profile.BaseUrl,
                profile.SelectedRouteId,
                profile.CatalogProviderId,
                profile.WireApi,
            }));
            var profileDir = Path.Combine(_paths.CatalogsDir, profile.Id.ToString("D"), runtimeFingerprint, authorizationScope[..16], fullContentHash);
            var catalogPath = Path.Combine(profileDir, "models.json");
            CodexProfileFiles.ValidateLocalPath(catalogPath);

            if (!publish)
            {
                var canonical = _paths.GetCodexProfileFiles(profile.Id, api: true).CatalogPath!;
                CodexProfileFiles.ValidateLocalPath(canonical);
                if (!MatchesCatalogHash(canonical, fullContentHash)) return null;
                if (_fs.FileExists(catalogPath))
                    return MatchesCatalogHash(catalogPath, fullContentHash) ? catalogPath : null;
                if (runtime is null || (_customValidator is null && !File.Exists(runtimeExecutable))) return null;

                // Refresh can publish through a different CLI. Reuse only the exact
                // published content, validating the copy for the requested Store CLI.
                try
                {
                    WriteValidatedCatalog(profileDir, catalogPath, catalogJson, fullContentHash, runtimeExecutable);
                }
                catch (InvalidOperationException ex)
                {
                    // Source rejection must not terminate the profile revision watcher.
                    throw new InvalidDataException("The published model catalog could not be verified by the running Codex CLI.", ex);
                }
                return catalogPath;
            }

            if (_fs.FileExists(catalogPath))
            {
                var existingBytes = _fs.ReadAllBytes(catalogPath);
                var existingHash = Convert.ToHexString(SHA256.HashData(existingBytes)).ToLowerInvariant();
                if (!string.Equals(existingHash, fullContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Catalog content collision or corruption detected at '{catalogPath}'. Existing content hash does not match computed catalog hash.");
                }

                PublishCanonicalCatalog(profile.Id, catalogJson, fullContentHash);
                return catalogPath;
            }

            WriteValidatedCatalog(profileDir, catalogPath, catalogJson, fullContentHash, runtimeExecutable);
            PublishCanonicalCatalog(profile.Id, catalogJson, fullContentHash);
            return catalogPath;
        }
    }

    private bool MatchesCatalogHash(string path, string hash) =>
        _fs.FileExists(path) && CodexProfileRevisionStore.Hash(_fs.ReadAllBytes(path)) == hash;

    private void WriteValidatedCatalog(string directory, string path, string json, string hash, string? runtimeExecutable)
    {
        if (!_fs.DirectoryExists(directory)) _fs.CreateDirectory(directory);
        var staged = Path.Combine(directory, $"models.pending.{Guid.NewGuid():N}.json");
        CodexProfileFiles.ValidateLocalPath(staged);
        try
        {
            _fs.WriteAllTextAtomic(staged, json);
            ValidateCatalog(runtimeExecutable, staged);
            if (!MatchesCatalogHash(staged, hash))
                throw new InvalidDataException("The staged model catalog changed during validation.");

            try { _fs.Move(staged, path, overwrite: false); }
            catch (IOException) when (MatchesCatalogHash(path, hash)) { /* A matching immutable copy already exists. */ }
        }
        finally
        {
            try { _fs.Delete(staged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void PublishCanonicalCatalog(Guid profileId, string catalogJson, string contentHash)
    {
        var profile = _paths.GetCodexProfileFiles(profileId, api: true);
        profile.EnsureConfiguration();
        var path = profile.CatalogPath!;
        CodexProfileFiles.ValidateLocalPath(path);
        if (!_fs.FileExists(path) || !string.Equals(
                Convert.ToHexStringLower(SHA256.HashData(_fs.ReadAllBytes(path))), contentHash, StringComparison.Ordinal))
        {
            _fs.WriteAllTextAtomic(path, catalogJson);
        }
    }

    /// <summary>
    /// Computes the 16-character lowercase hex SHA-256 fingerprint of the serialized catalog JSON.
    /// </summary>
    public static string ComputeCatalogContentHash(string catalogJson)
    {
        ArgumentNullException.ThrowIfNull(catalogJson);
        var bytes = System.Text.Encoding.UTF8.GetBytes(catalogJson);
        var full = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return full[..16];
    }

    /// <summary>
    /// Computes the full 64-character lowercase hex SHA-256 hash of the serialized catalog JSON.
    /// </summary>
    public static string ComputeCatalogFullHash(string catalogJson)
    {
        ArgumentNullException.ThrowIfNull(catalogJson);
        var bytes = System.Text.Encoding.UTF8.GetBytes(catalogJson);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private Dictionary<string, object?> CreateLegacyModelEntry(
        string slug,
        string? displayName,
        long? targetContext,
        long? maxContext)
    {
        var desc = new EffectiveModelDescriptor(
            Slug: slug,
            DisplayName: displayName ?? slug,
            ContextWindow: targetContext,
            MaxContextWindow: maxContext,
            ReasoningEffort: CodexReasoningEffort.Default,
            Verbosity: CodexVerbosity.Default,
            AllowFreeformApplyPatch: true,
            AllowToolSearch: true,
            AllowHostedWebSearch: true,
            SupportsImages: true,
            SupportsStreaming: true,
            Priority: 1);
        return _descriptorResolver.BuildCatalogEntry(desc, isLegacyRuntime: true);
    }

    private Dictionary<string, object?> CreateModernModelEntry(
        string slug,
        string? displayName,
        long? targetContext,
        long? maxContext,
        CodexModelOverrides? modelOverrides,
        EffectiveToolPolicy? toolPolicy)
    {
        var desc = new EffectiveModelDescriptor(
            Slug: slug,
            DisplayName: displayName ?? slug,
            ContextWindow: targetContext,
            MaxContextWindow: maxContext,
            ReasoningEffort: modelOverrides?.ReasoningEffort ?? CodexReasoningEffort.Default,
            Verbosity: modelOverrides?.Verbosity ?? CodexVerbosity.Default,
            AllowFreeformApplyPatch: toolPolicy == null || toolPolicy.AllowCustomFreeformApplyPatch,
            AllowToolSearch: toolPolicy == null || toolPolicy.AllowToolSearch,
            AllowHostedWebSearch: toolPolicy == null || toolPolicy.AllowHostedWebSearch,
            SupportsImages: true,
            SupportsStreaming: true,
            Priority: 1);
        return _descriptorResolver.BuildCatalogEntry(desc, isLegacyRuntime: false);
    }

    public sealed record ProcessRunResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

    public static ProcessRunResult RunProcessDeadlockSafe(
        string fileName,
        string arguments,
        int timeoutMs = 10000,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (environment != null)
        {
            foreach (var kvp in environment)
            {
                if (kvp.Value is null)
                {
                    psi.EnvironmentVariables.Remove(kvp.Key);
                }
                else
                {
                    psi.EnvironmentVariables[kvp.Key] = kvp.Value;
                }
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process: '{fileName}' with arguments '{arguments}'.");
        }

        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

        // 1. Start stdout ReadToEndAsync and stderr ReadToEndAsync concurrently
        var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            // 2. Wait for process completion with the bounded timeout
            if (!process.WaitForExit(timeoutMs) || cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(1000); } catch { }
                return new ProcessRunResult(-1, string.Empty, string.Empty, TimedOut: true);
            }

            // 3. Await both read tasks concurrently
            Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();

            return new ProcessRunResult(process.ExitCode, stdoutTask.Result, stderrTask.Result, TimedOut: false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { process.WaitForExit(1000); } catch { }
            return new ProcessRunResult(-1, string.Empty, string.Empty, TimedOut: true);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    private void ValidateCatalog(string? runtimeExe, string catalogPath)
    {
        if (_customValidator != null)
        {
            _customValidator(runtimeExe ?? string.Empty, catalogPath);
            return;
        }

        if (string.IsNullOrWhiteSpace(runtimeExe) || !File.Exists(runtimeExe))
        {
            return;
        }

        var tempValidationHome = Path.Combine(Path.GetTempPath(), "codex-catalog-val-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempValidationHome);
            var env = new Dictionary<string, string?>
            {
                ["CODEX_HOME"] = tempValidationHome,
                ["CODEX_SQLITE_HOME"] = null,
                ["OPENAI_API_KEY"] = null,
                ["CODEX_API_KEY"] = null,
            };
            var arguments = $"-c model_catalog_json=\"{catalogPath.Replace('\\', '/')}\" debug models";
            var result = RunProcessDeadlockSafe(runtimeExe, arguments, timeoutMs: 10000, environment: env);

            if (result.TimedOut)
            {
                throw new InvalidOperationException($"Codex runtime validation timed out for catalog: {catalogPath}");
            }

            if (result.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
                throw new InvalidOperationException($"Codex runtime rejected model catalog '{catalogPath}': {err.Trim()}");
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"Failed to execute Codex runtime validation: {ex.Message}", ex);
        }
        finally
        {
            TempCleanup.TryForceDelete(tempValidationHome);
        }
    }

    private static string ComputeRuntimeSha256(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return "none";

        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return "error";
        }
    }

    private static bool IsLegacyRuntime(string? versionStr)
    {
        if (string.IsNullOrWhiteSpace(versionStr) || versionStr == "unknown" || versionStr == "not_found")
            return false;

        var clean = versionStr.TrimStart('v');
        var dash = clean.IndexOf('-');
        if (dash > 0)
            clean = clean[..dash];

        if (Version.TryParse(clean, out var ver))
        {
            return ver < new Version(0, 150, 0);
        }

        return false;
    }
}
