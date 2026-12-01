using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Environment;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Common.Logging;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Common.Time;
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Routing.Services;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Security.Totp;
using CodexSwitcher.Core.Security.Verification;
using CodexSwitcher.Core.Settings.Contracts;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Core.Threads.Contracts;
using CodexSwitcher.Core.Threads.Models;
using CodexSwitcher.Core.Transfer.Contracts;
using CodexSwitcher.Core.Transfer.Models;
using CodexSwitcher.Core.Transfer.Services;
using CodexSwitcher.Core.Usage.Contracts;
using CodexSwitcher.Core.Usage.Formatting;
using CodexSwitcher.Core.Usage.Models;
using CodexSwitcher.Core.Usage.Services;
using CodexSwitcher.Core.Providers.Models;

namespace CodexSwitcher.Core.Providers.Contracts;

/// <summary>
/// Persistent store for user-configured API provider profile metadata.
/// Guaranteed not to store or expose plaintext secrets.
/// </summary>
public interface IApiProviderStore
{
    IReadOnlyList<ApiProviderProfile> GetAll();
    ApiProviderProfile? GetById(Guid id);
    ApiProviderProfile? GetByStableCodexProviderId(string stableId);
    void Save(ApiProviderProfile profile);
    /// <summary>Updates only billing observations when the profile identity still matches the captured profile.</summary>
    bool TryUpdateBillingSnapshot(ApiProviderProfile expectedProfile, ProviderBillingSnapshot snapshot);
    bool TryUpdateModelInventory(ApiProviderProfile expected, ApiProviderProfile updated)
    {
        if (GetById(expected.Id) is not { } current || current.Status != expected.Status ||
            current.GetModelObservationScope(null) != expected.GetModelObservationScope(null) ||
            current.ModelInventory?.ComputeInventoryHash() != expected.ModelInventory?.ComputeInventoryHash() ||
            !string.Equals(current.GetEffectiveSelectedModel(), expected.GetEffectiveSelectedModel(), StringComparison.Ordinal))
        {
            return false;
        }

        Save(updated);
        return true;
    }
    void SaveAll(IEnumerable<ApiProviderProfile> profiles, ApiProviderSaveIntent intent = ApiProviderSaveIntent.NormalUpdate);
    bool Delete(Guid id);
    bool SetStatus(Guid id, ApiProviderProfileStatus status);
    bool SetMultiplexerEnabled(Guid id, bool enabled)
    {
        if (GetById(id) is not { } profile) return false;
        profile.MultiplexerEnabled = enabled;
        Save(profile);
        return true;
    }
}

public interface IApiProviderProfileChanges
{
    event Action? ProfilesChanged;
}
