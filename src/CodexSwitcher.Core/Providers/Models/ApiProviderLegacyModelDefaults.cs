using Codex.RuntimeKit.Configuration;

namespace CodexSwitcher.Core.Providers.Models;

public static class ApiProviderLegacyModelDefaults
{
    private static readonly CodexModelOverrides DefaultSettings = new();

    /// <summary>Only connection-wide defaults and the old inventory projections can be imported without changing scope.</summary>
    public static bool CanImport(ApiProviderProfile profile) => profile.ModelInventory?.Models.All(item =>
        item.UserOverrides is null || Equivalent(item.UserOverrides, profile.ModelOverrides)) != false;

    private static bool Equivalent(CodexModelOverrides first, CodexModelOverrides? second) =>
        second is not null && first.ContextWindowTokens == second.ContextWindowTokens &&
        first.ReasoningEffort == second.ReasoningEffort && first.Verbosity == second.Verbosity &&
        (MatchesRemaining(first, second) || MatchesRemaining(first, DefaultSettings));

    // EnsureSelectedModelMigrated copied only context, effort, and verbosity.
    private static bool MatchesRemaining(CodexModelOverrides first, CodexModelOverrides second) =>
        first.AutoCompactTokenLimit == second.AutoCompactTokenLimit &&
        first.AutoCompactTokenLimitScope == second.AutoCompactTokenLimitScope &&
        first.ReasoningSummary == second.ReasoningSummary && first.ToolOutputTokenLimit == second.ToolOutputTokenLimit;
}
