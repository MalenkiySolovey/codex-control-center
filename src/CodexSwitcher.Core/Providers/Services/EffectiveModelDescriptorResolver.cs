using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Models;

namespace CodexSwitcher.Core.Providers.Services;

/// <summary>Resolves provider facts and Control Center user choices before native catalog serialization.</summary>
public sealed class EffectiveModelDescriptorResolver : IEffectiveModelDescriptorResolver
{
    private readonly ICodexModelMetadataResolver _metadataResolver;

    public EffectiveModelDescriptorResolver(ICodexModelMetadataResolver? metadataResolver = null)
    {
        _metadataResolver = metadataResolver ?? new CodexModelMetadataResolver();
    }

    public EffectiveModelDescriptor ResolveDescriptor(
        ApiProviderModelItem modelItem,
        ApiProviderProfile profile,
        ProviderDescriptor? catalogDescriptor = null,
        EffectiveToolPolicy? toolPolicy = null,
        bool isLegacyRuntime = false,
        bool isSelectedModel = false)
    {
        ArgumentNullException.ThrowIfNull(modelItem);
        ArgumentNullException.ThrowIfNull(profile);
        var slug = !string.IsNullOrWhiteSpace(modelItem.Slug)
            ? modelItem.Slug
            : profile.GetEffectiveSelectedModel() ?? throw new InvalidDataException("The model has no provider ID.");
        var displayName = !string.IsNullOrWhiteSpace(modelItem.DisplayName)
            ? modelItem.DisplayName
            : ModelDisplayName.FromSlug(slug);

        var documentedWindow = Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var endpoint) &&
            endpoint.Scheme == Uri.UriSchemeHttps && endpoint.IdnHost == "api.openai.com"
            ? _metadataResolver.ResolveLimitFact(slug).DocumentedMaxContext
            : null;
        var observedWindow = string.IsNullOrWhiteSpace(modelItem.ContextEvidence) ? null : modelItem.ContextWindow;
        var knownWindow = observedWindow ?? documentedWindow;
        var requestedWindow = modelItem.UserOverrides?.ContextWindowTokens
            ?? (isSelectedModel ? profile.ModelOverrides?.ContextWindowTokens : null)
            ?? modelItem.ContextWindow ?? knownWindow;
        var targetWindow = requestedWindow is { } requested && knownWindow is { } limit
            ? Math.Min(requested, limit)
            : requestedWindow;

        var reasoningEffort = modelItem.UserOverrides?.ReasoningEffort
            ?? (isSelectedModel ? profile.ModelOverrides?.ReasoningEffort : null)
            ?? CodexReasoningEffort.Default;
        var explicitEffort = reasoningEffort.ToNativeName();
        var observation = modelItem.ObservedReasoning;
        var choice = modelItem.UserReasoning;
        var supported = choice?.SupportedEfforts ?? observation?.SupportedEfforts
            ?? (explicitEffort is null ? [] : new[] { explicitEffort });
        if (choice is not null && observation is not null &&
            choice.SupportedEfforts.Any(value => value != "ultra" && !observation.SupportedEfforts.Contains(value, StringComparer.Ordinal)))
        {
            throw new InvalidDataException("The user-defined reasoning choices conflict with the provider's advertised model capabilities.");
        }

        var verbosity = modelItem.UserOverrides?.Verbosity
            ?? (isSelectedModel ? profile.ModelOverrides?.Verbosity : null)
            ?? CodexVerbosity.Default;
        var policy = toolPolicy ?? EffectiveToolPolicy.Resolve(profile);
        return new EffectiveModelDescriptor(
            slug, displayName, targetWindow, knownWindow, reasoningEffort, verbosity,
            policy.AllowCustomFreeformApplyPatch, policy.AllowToolSearch, policy.AllowHostedWebSearch,
            modelItem.Capabilities?.Vision.State is CapabilityEvidenceState.Documented or CapabilityEvidenceState.ProbePassed,
            SupportsStreaming: true, Priority: isSelectedModel ? 10 : 1)
        {
            SupportedReasoningEfforts = supported,
            DefaultReasoningEffort = choice?.DefaultEffort ?? explicitEffort ?? observation?.DefaultEffort,
            NativeUltraReasoning = modelItem.NativeUltraReasoning,
            Enabled = modelItem.Enabled && (modelItem.Availability != ModelAvailability.NotReported ||
                modelItem.DiscoverySource is ModelDiscoverySource.Manual or ModelDiscoverySource.Mixed),
        };
    }

    public Dictionary<string, object?> BuildCatalogEntry(EffectiveModelDescriptor descriptor, bool isLegacyRuntime = false)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var selected = descriptor.DefaultReasoningEffort ?? descriptor.ReasoningEffort.ToNativeName();
        var supported = descriptor.SupportedReasoningEfforts ?? (selected is null ? [] : new[] { selected });
        return CodexModelCatalog.BuildEntry(new CodexCatalogModel(
            descriptor.Slug, descriptor.DisplayName, supported, selected,
            descriptor.ContextWindow, descriptor.MaxContextWindow, descriptor.Verbosity,
            descriptor.Enabled, descriptor.AllowFreeformApplyPatch, descriptor.AllowToolSearch,
            descriptor.AllowHostedWebSearch, descriptor.SupportsImages, descriptor.SupportsStreaming,
            descriptor.SupportsReasoningSummaries, descriptor.Priority, descriptor.NativeUltraReasoning),
            isLegacyRuntime ? CodexModelCatalogFormat.LegacyArray : descriptor.CatalogFormat);
    }
}
