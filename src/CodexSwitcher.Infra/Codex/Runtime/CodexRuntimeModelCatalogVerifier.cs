using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Infra.Codex.Routing;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Infra.Codex.Threads;
using CodexSwitcher.Infra.Common.Paths;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>
/// Starts a short-lived Switchboard-owned production app-server after routing
/// has been applied and proves that model/list exposes the expected profile
/// inventory. It never mutates Codex state beyond the normal app-server
/// lifecycle and never launches an unversioned fallback binary.
/// </summary>
public sealed class CodexRuntimeModelCatalogVerifier : ICodexRuntimeModelCatalogVerifier
{
    private readonly ICodexRuntimeResolver _runtimeResolver;
    private readonly AppSettings _settings;
    private readonly AppPaths _paths;
    private readonly ISwitchboardCodexProcessRegistry _registry;
    private readonly ICodexRoutingConfigStore _routing;

    public CodexRuntimeModelCatalogVerifier(
        ICodexRuntimeResolver runtimeResolver,
        AppSettings settings,
        AppPaths paths,
        ISwitchboardCodexProcessRegistry registry,
        ICodexRoutingConfigStore routing)
    {
        _runtimeResolver = runtimeResolver ?? throw new ArgumentNullException(nameof(runtimeResolver));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _routing = routing ?? throw new ArgumentNullException(nameof(routing));
    }

    public async Task<CodexRuntimeModelCatalogVerification> VerifyAsync(
        string expectedProvider,
        string expectedSelectedModel,
        IReadOnlyCollection<string> expectedEnabledModels,
        CancellationToken cancellationToken = default)
        => await VerifyAtHomeAsync(
            _paths.Codex.CodexHome,
            expectedProvider,
            expectedSelectedModel,
            expectedEnabledModels,
            cancellationToken).ConfigureAwait(false);

    public async Task<CodexRuntimeModelCatalogVerification> VerifyAtHomeAsync(
        string codexHome,
        string expectedProvider,
        string expectedSelectedModel,
        IReadOnlyCollection<string> expectedEnabledModels,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codexHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSelectedModel);
        ArgumentNullException.ThrowIfNull(expectedEnabledModels);

        var runtime = _runtimeResolver.ResolveCurrentRuntime(_settings.CodexExecutablePathOverride);
        if (string.IsNullOrWhiteSpace(runtime.ExecutablePath) || !File.Exists(runtime.ExecutablePath))
        {
            return new CodexRuntimeModelCatalogVerification(false, [], "Current production Codex runtime could not be resolved.");
        }

        var configPath = Path.Combine(codexHome, "config.toml");
        var activeRouting = _routing.ReadRoutingState(configPath);
        if (!string.Equals(activeRouting.ModelProvider, expectedProvider, StringComparison.Ordinal) ||
            !string.Equals(activeRouting.Model, expectedSelectedModel, StringComparison.Ordinal))
        {
            return new CodexRuntimeModelCatalogVerification(
                false,
                [],
                $"The isolated config at '{configPath}' does not contain the expected provider and selected model for runtime verification.");
        }

        if (string.IsNullOrWhiteSpace(activeRouting.ModelCatalogJson) || !File.Exists(activeRouting.ModelCatalogJson))
        {
            return new CodexRuntimeModelCatalogVerification(false, [], "The active profile catalog is missing from config.toml or disk.");
        }

        await using var client = ControlCenterAppServer.Create(runtime.ExecutablePath, codexHome, _registry);
        try
        {
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
            var models = await CodexNativeModelView.ReadAsync(client, providerId: null, includeHidden: false,
                cancellationToken).ConfigureAwait(false);
            var observed = models.Where(model => !model.Hidden).Select(model => model.Model).ToHashSet(StringComparer.Ordinal);
            var missing = expectedEnabledModels
                .Where(expected => !observed.Contains(expected, StringComparer.Ordinal))
                .ToList();
            if (missing.Count > 0)
            {
                return new CodexRuntimeModelCatalogVerification(
                    false,
                    observed,
                    $"model/list did not expose expected enabled model(s): {string.Join(", ", missing)}.");
            }

            if (!observed.Contains(expectedSelectedModel, StringComparer.Ordinal))
            {
                return new CodexRuntimeModelCatalogVerification(
                    false,
                    observed,
                    $"model/list did not expose selected model '{expectedSelectedModel}'.");
            }

            return new CodexRuntimeModelCatalogVerification(true, observed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CodexRuntimeModelCatalogVerification(false, [], Sanitize(ex.Message));
        }
    }

    private static string Sanitize(string message) =>
        message.Contains("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? "Runtime model/list verification failed (credentials redacted)."
            : message;
}
