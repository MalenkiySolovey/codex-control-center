using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Infra.Common.Paths;

namespace CodexSwitcher.Infra.Codex.Routing;

/// <summary>Configures RuntimeKit with the product's existing state paths and ownership rules.</summary>
public static class ControlCenterRoutingConfig
{
    public static CodexRoutingConfigStore Create(IFileSystem files, AppPaths paths) =>
        new(files, new CodexRoutingConfigOptions(paths.RoutingStatePath, paths.BackupsDir,
            static id => id.StartsWith("switchboard_", StringComparison.OrdinalIgnoreCase))
        {
            IsManagedCatalog = static path => IsLegacyProductCatalog(path) ||
                path.Contains("catalogs", StringComparison.OrdinalIgnoreCase),
            IsLegacyBaselineCatalog = IsLegacyBaselineCatalog,
            IsLegacyBaselineModel = IsLegacyBaselineModel,
        });

    public static bool IsLegacyBaselineCatalog(string path) => IsLegacyProductCatalog(path) ||
        path.Contains("catalog-grok", StringComparison.OrdinalIgnoreCase);

    public static bool IsLegacyBaselineModel(string model) =>
        model.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase) ||
        model.StartsWith("grok-", StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyProductCatalog(string path) =>
        path.Contains("CodexSwitchboard", StringComparison.OrdinalIgnoreCase);
}
