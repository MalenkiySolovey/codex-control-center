using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Providers.Models;

namespace CodexSwitcher.Core.Routing.Contracts;

public interface IApiProfileRoutingProjection
{
    (string Model, CodexModelOverrides Overrides, CodexProviderBlock Provider) Prepare(
        ApiProviderProfile profile, string fallbackModel, string catalogPath, CodexProviderBlock trustedProvider);
}
