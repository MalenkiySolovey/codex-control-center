using Codex.RuntimeKit.Configuration;

namespace CodexSwitcher.Core.Providers.Models;

public static class ApiProviderLegacyModelDefaults
{
    private static readonly CodexModelOverrides DefaultSettings = new();

    public static bool IsInventoryProjection(ApiProviderProfile profile, ApiProviderModelItem item) =>
        item.UserOverrides is { } value && Equivalent(value, profile.ModelOverrides);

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
