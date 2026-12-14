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
        bool isSelectedModel = false,
        string? currentObservationScope = null)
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
        var currentObservation = currentObservationScope is null ||
            string.Equals(profile.ModelInventory?.ObservationScope, currentObservationScope, StringComparison.Ordinal);
        var observedWindow = !currentObservation || string.IsNullOrWhiteSpace(modelItem.ContextEvidence)
            ? null : modelItem.ContextWindow;
        var knownWindow = observedWindow ?? documentedWindow;
        // Native connection defaults are owned by config.toml. Only a model's
        // explicit inventory override belongs in the generated models.json.
        var modelOverrides = ApiProviderLegacyModelDefaults.IsInventoryProjection(profile, modelItem)
            ? null : modelItem.UserOverrides;
        var requestedWindow = modelOverrides?.ContextWindowTokens
            ?? (string.IsNullOrWhiteSpace(modelItem.ContextEvidence) ? modelItem.ContextWindow : null) ?? knownWindow;
        var targetWindow = requestedWindow is { } requested && knownWindow is { } limit
            ? Math.Min(requested, limit)
            : requestedWindow;

        var userEffort = modelOverrides?.ReasoningEffort ?? CodexReasoningEffort.Default;
        var explicitEffort = userEffort.ToNativeName();
        var observation = currentObservation ? modelItem.ObservedReasoning : null;
        var choice = modelItem.UserReasoning;
        var supported = choice?.SupportedEfforts ?? observation?.SupportedEfforts
            ?? (explicitEffort is null ? [] : new[] { explicitEffort });
        if (choice is not null && observation is not null &&
            choice.SupportedEfforts.Any(value => value != "ultra" && !observation.SupportedEfforts.Contains(value, StringComparer.Ordinal)))
        {
            throw new InvalidDataException("The user-defined reasoning choices conflict with the provider's advertised model capabilities.");
        }

        if (choice is null && observation is not null && explicitEffort is not null &&
            !observation.SupportedEfforts.Contains(explicitEffort, StringComparer.Ordinal))
        {
            throw new InvalidDataException("The selected model does not support the requested reasoning effort.");
        }

        var verbosity = modelOverrides?.Verbosity ?? CodexVerbosity.Default;
        var policy = toolPolicy ?? EffectiveToolPolicy.Resolve(profile);
        var imageSupport = modelItem.UserVision ?? (currentObservation ? modelItem.ObservedVision?.Supported : null) ?? (modelItem.Capabilities?.Vision.State switch
        {
            CapabilityEvidenceState.Documented or CapabilityEvidenceState.ProbePassed => true,
            _ => (bool?)null,
        });
        return new EffectiveModelDescriptor(
            slug, displayName, targetWindow, knownWindow, userEffort, verbosity,
            policy.AllowCustomFreeformApplyPatch, policy.AllowToolSearch, policy.AllowHostedWebSearch,
            imageSupport == true,
            SupportsStreaming: true, Priority: isSelectedModel ? 10 : 1)
        {
            KnownImageSupport = imageSupport,
            SupportedReasoningEfforts = supported,
            DefaultReasoningEffort = choice is null ? explicitEffort ?? observation?.DefaultEffort : choice.DefaultEffort,
            ReasoningMetadataSource = choice is not null ? "user-override" :
                explicitEffort is not null ? "model-override" :
                observation is not null ? "provider-metadata" : "unknown",
            NativeUltraReasoning = modelItem.NativeUltraReasoning,
            Enabled = modelItem.Enabled && (modelItem.Availability != ModelAvailability.NotReported ||
                modelItem.DiscoverySource is ModelDiscoverySource.Manual or ModelDiscoverySource.Mixed),
        };
    }

    public Dictionary<string, object?> BuildCatalogEntry(EffectiveModelDescriptor descriptor, bool isLegacyRuntime = false)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var selected = descriptor.SupportedReasoningEfforts is null
            ? descriptor.DefaultReasoningEffort ?? descriptor.ReasoningEffort.ToNativeName()
            : descriptor.DefaultReasoningEffort;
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
