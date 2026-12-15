using Codex.RuntimeKit.Configuration;
using CodexSwitcher.App.Dialogs.Providers;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using Llm.ProviderKit.Models;
using ModelAvailability = CodexSwitcher.Core.Providers.Models.ModelAvailability;
using ModelDiscoverySource = CodexSwitcher.Core.Providers.Models.ModelDiscoverySource;

namespace CodexSwitcher.Core.Tests;

public sealed class ProviderDialogInventoryRebaseTests
{
    private const string Slug = "fixture-model";
    private static readonly ModelCapabilityEvidence ProviderEvidence =
        new(ModelCapabilityEvidenceState.Declared, "provider-models", DateTimeOffset.UnixEpoch);
    private static readonly ModelCapabilityEvidence UserEvidence =
        new(ModelCapabilityEvidenceState.Declared, "user", DateTimeOffset.UnixEpoch);

    [Fact]
    public void RebaseKeepsManualReasoningAndUltraWhenDiscoveryAddsTheSameSlug()
    {
        var observed = new ModelReasoningCapabilities(["low", "max"], "low", ProviderEvidence);
        var user = new ModelReasoningCapabilities(["max", "ultra"], "max", UserEvidence);
        var ultra = new CodexUltraReasoning("v2", "max");
        var local = Inventory("scope", new ApiProviderModelItem
        {
            Slug = Slug, DiscoverySource = ModelDiscoverySource.Manual,
            UserReasoning = user, NativeUltraReasoning = ultra, UserVision = false,
        });
        var latest = Inventory("scope", new ApiProviderModelItem
        {
            Slug = Slug, DiscoverySource = ModelDiscoverySource.Discovered,
            ObservedReasoning = observed, ObservedVision = ProviderEvidence,
        });

        var result = ProviderDialogService.RebaseInventoryEdits(Inventory("scope"), local, latest);
        var item = Assert.Single(result.Models);

        Assert.Equal(ModelDiscoverySource.Mixed, item.DiscoverySource);
        Assert.Equal(user, item.UserReasoning);
        Assert.Equal(ultra, item.NativeUltraReasoning);
        Assert.Equal(observed, item.ObservedReasoning);
        Assert.Equal(ProviderEvidence, item.ObservedVision);
        Assert.False(item.UserVision);
        var resolver = new EffectiveModelDescriptorResolver();
        var entry = resolver.BuildCatalogEntry(resolver.ResolveDescriptor(item,
            new ApiProviderProfile { ModelInventory = result }, currentObservationScope: "scope"));
        Assert.Collection(Assert.IsType<Dictionary<string, string>[]>(entry["supported_reasoning_levels"]),
            value => Assert.Equal("max", value["effort"]), value => Assert.Equal("ultra", value["effort"]));
        Assert.Equal("max", entry["multi_agent_reasoning_effort"]);
        Assert.Single(Assert.IsType<string[]>(entry["input_modalities"]), "text");
    }

    [Fact]
    public void RebaseDoesNotPromoteAbsentRowsOldObservationsIntoTheCurrentScope()
    {
        var user = new ModelReasoningCapabilities(["low"], "low", UserEvidence);
        ApiProviderModelItem OldModel() => new()
        {
            Slug = Slug, DiscoverySource = ModelDiscoverySource.Manual,
            Availability = ModelAvailability.Reported, LastSeenAt = DateTimeOffset.UnixEpoch,
            ObservedReasoning = new(["low", "max"], "max", ProviderEvidence),
            ObservedVision = ProviderEvidence, ContextWindow = 100_000, ContextEvidence = ProviderEvidence.Source,
            UserReasoning = user,
        };
        var result = ProviderDialogService.RebaseInventoryEdits(
            Inventory("old-scope", OldModel()), Inventory("old-scope", OldModel()), Inventory("current-scope"));
        var item = Assert.Single(result.Models);
        var descriptor = new EffectiveModelDescriptorResolver().ResolveDescriptor(item,
            new ApiProviderProfile { ModelInventory = result }, currentObservationScope: "current-scope");

        Assert.Equal("current-scope", result.ObservationScope);
        Assert.Null(item.ObservedReasoning);
        Assert.Null(item.ObservedVision);
        Assert.Null(item.ContextEvidence);
        Assert.Null(descriptor.KnownImageSupport);
        Assert.Null(descriptor.ContextWindow);
        Assert.Equal(user, item.UserReasoning);
        Assert.Equal(ModelAvailability.Unknown, item.Availability);
        Assert.Null(item.LastSeenAt);
    }

    [Fact]
    public void RebaseAppliesResetToAutoOverFreshProviderMetadata()
    {
        var previous = new ModelReasoningCapabilities(["medium"], "medium", ProviderEvidence);
        var latest = new ModelReasoningCapabilities(["low", "max"], "max", ProviderEvidence);
        var baseline = Inventory("scope", new ApiProviderModelItem
        {
            Slug = Slug, ObservedReasoning = previous, UserReasoning = new(["medium"], "medium", UserEvidence),
            UserVision = false,
        });
        var local = Inventory("scope", new ApiProviderModelItem { Slug = Slug, ObservedReasoning = previous });
        var persisted = Inventory("scope", new ApiProviderModelItem
        {
            Slug = Slug, ObservedReasoning = latest, ObservedVision = ProviderEvidence,
            UserReasoning = baseline.Models[0].UserReasoning, UserVision = false,
        });

        var result = ProviderDialogService.RebaseInventoryEdits(baseline, local, persisted);
        var item = Assert.Single(result.Models);
        var resolver = new EffectiveModelDescriptorResolver();
        var descriptor = resolver.ResolveDescriptor(item, new ApiProviderProfile { ModelInventory = result },
            currentObservationScope: "scope");
        var entry = resolver.BuildCatalogEntry(descriptor);

        Assert.True(descriptor.KnownImageSupport);
        Assert.Collection(Assert.IsType<string[]>(entry["input_modalities"]),
            value => Assert.Equal("text", value), value => Assert.Equal("image", value));
        Assert.Equal(latest.SupportedEfforts, descriptor.SupportedReasoningEfforts);
        Assert.Equal("max", entry["default_reasoning_level"]);
        Assert.Equal("provider-metadata", descriptor.ReasoningMetadataSource);
    }

    private static ApiProviderModelInventory Inventory(string scope, params ApiProviderModelItem[] models) =>
        new() { ObservationScope = scope, Models = [..models] };
}
